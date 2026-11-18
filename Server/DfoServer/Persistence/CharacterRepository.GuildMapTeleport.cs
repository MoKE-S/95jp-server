using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Town;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public GuildMapTeleportCommit CommitGuildMapTeleport(AccountOwners.Lease owner, TeleportPlan plan, string requestId) =>
        owner.Execute(() =>
        {
            var expected = plan.Expected;
            if (expected.Guild is not { } guild || !Game.Guild.GuildEconomyService.ValidRequestId(requestId) ||
                plan.Inventory.Reason != "guild_map_teleport") return new GuildMapTeleportCommit("guild-teleport-unavailable");
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.CommitGuildMapTeleport");
            using var tx = write.Transaction;

        var result = CommitGuildMapTeleportInTransaction(db, tx, out bool commit, owner, plan, requestId);
        try
        {
            if (commit) tx.Commit();
            return result;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            return new("guild-teleport-commit-rejected");
        }
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal GuildMapTeleportCommit CommitGuildMapTeleportInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, TeleportPlan plan, string requestId)
    {
        commit = false;
            var expected = plan.Expected;
            if (expected.Guild is not { } guild || !Game.Guild.GuildEconomyService.ValidRequestId(requestId) ||
                plan.Inventory.Reason != "guild_map_teleport") return new GuildMapTeleportCommit("guild-teleport-unavailable");
            if (!GuildRequestAvailable(db, tx, requestId, 3, owner.Account, expected.Id))
                return new("guild-request-conflict");
            using var command = GuildCommand(db, tx, """
                SELECT joined_at_unix FROM guild_members WHERE guild_id=@guild AND character_id=@id
                """, ("@guild", guild.Id), ("@id", expected.Id), ("@key", requestId), ("@account", owner.Account));
            if (command.ExecuteScalar() is not long joined) return new("guild-membership-changed");
            // 单人地图入口与434共用请求归属表，但回执内容明确区分，不能相互重放兑现。
            string destination = JsonSerializer.Serialize(new { Kind = "guild-map", plan.Position });
            command.CommandText = """
                SELECT account,character_id,guild_id,joined_at_unix,destination
                FROM guild_teleport_receipts WHERE request_id=@key
                """;
            using (var reader = command.ExecuteReader())
            {
                if (reader.Read())
                    return DirectoryName(reader, 0) == owner.Account && reader.GetInt32(1) == expected.Id &&
                        reader.GetInt64(2) == guild.Id && reader.GetInt64(3) == joined && DirectoryName(reader, 4) == destination
                        ? new("replayed", Replayed: true) : new("guild-request-conflict");
            }
            if (!plan.Inventory.Changed) return new("guild-teleport-coins-insufficient");
            try
            {
                var committed = CommitTeleportInTransaction(db, tx, owner, plan);
                command.CommandText = """
                    INSERT INTO guild_teleport_receipts(request_id,account,character_id,guild_id,joined_at_unix,participants,destination)
                    VALUES(@key,@account,@id,@guild,@joined,@participants,@destination)
                    """;
                GuildBind(command, "@joined", joined);
                GuildBind(command, "@participants", JsonSerializer.Serialize(new[] { expected.Id }));
                GuildBind(command, "@destination", destination);
                command.ExecuteNonQuery();
                ClaimGuildRequest(db, tx, requestId, 3, owner.Account, expected.Id);
                commit = true;
                return new("committed", committed);
            }
            catch (DbException error) when (GuildConstraint(error))
            {
                return new("guild-teleport-commit-rejected");
            }
    }
}
