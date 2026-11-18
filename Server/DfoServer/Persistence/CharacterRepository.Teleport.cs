using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Town;
using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using System.Text.Json;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{

    static TeleportCooldowns ReadTeleportCooldowns(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT potion_until,aura_until,upgrade_aura_until,party_aura_until,privilege_until FROM character_teleport_cooldowns WHERE character_id=@id";
        DirectoryBind(query, "@id", id);
        using var reader = query.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)) : new();
    }

    public Character CommitTeleport(AccountOwners.Lease owner, TeleportPlan plan) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitTeleport");
        using var tx = write.Transaction;
        var committed = CommitTeleportInTransaction(db, tx, owner, plan);
        tx.Commit();
        return committed;
    });

    Character CommitTeleportInTransaction(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, TeleportPlan plan)
    {
        var expected = plan.Expected;
        // 提交器返回同一事务内实读角色；不在其前后重复加载完整资产。
        var current = CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory);
        if (current.Position != expected.Position || current.Return != expected.Return || current.TeleportCooldowns != expected.TeleportCooldowns ||
            !current.CompletedQuests.SequenceEqual(expected.CompletedQuests) || !current.AccountCompletedQuests.SequenceEqual(expected.AccountCompletedQuests))
            throw new InvalidOperationException("传送来源、权限或冷却已变化");
        // 同一事务复用完整背包提交器；任何位置/冷却写入失败都会回滚扣药和审计。
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            UPDATE characters SET revision=@nextRevision,town=@town,area=@area,x=@x,y=@y,direction=@direction,
              return_town=@rtown,return_area=@rarea,return_x=@rx,return_y=@ry,return_direction=@rdirection
            WHERE id=@id AND account=@account AND revision=@revision;
            """;
        GuildBind(command, "@id", current.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", current.Revision);
        GuildBind(command, "@nextRevision", expected.Revision + 1);
        Bind(command, "", plan.Position); Bind(command, "r", plan.Return);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("传送角色版本已变化");
        command.Parameters.Clear();
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_teleport_cooldowns(character_id,account,potion_until,aura_until,upgrade_aura_until,party_aura_until,privilege_until)
            VALUES(@id,@account,@potion,@aura,@upgrade,@party,@privilege)
            ON CONFLICT(character_id) DO UPDATE SET potion_until=excluded.potion_until,aura_until=excluded.aura_until,
                upgrade_aura_until=excluded.upgrade_aura_until,party_aura_until=excluded.party_aura_until,privilege_until=excluded.privilege_until;
            """ : "UPDATE character_teleport_cooldowns SET potion_until=@potion,aura_until=@aura, upgrade_aura_until=@upgrade,party_aura_until=@party,privilege_until=@privilege WHERE character_id=@id; INSERT INTO character_teleport_cooldowns(character_id,account,potion_until,aura_until,upgrade_aura_until,party_aura_until,privilege_until) SELECT @id,@account,@potion,@aura,@upgrade,@party,@privilege WHERE NOT EXISTS(SELECT 1 FROM character_teleport_cooldowns WHERE character_id=@id)");
        GuildBind(command, "@id", current.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@potion", plan.Cooldowns.PotionUntil);
        GuildBind(command, "@aura", plan.Cooldowns.AuraUntil);
        GuildBind(command, "@upgrade", plan.Cooldowns.UpgradeAuraUntil);
        GuildBind(command, "@party", plan.Cooldowns.PartyAuraUntil);
        GuildBind(command, "@privilege", plan.Cooldowns.PrivilegeUntil);
        command.ExecuteNonQuery();
        return current with { Revision = expected.Revision + 1, Position = plan.Position, Return = plan.Return, TeleportCooldowns = plan.Cooldowns };
    }
}
