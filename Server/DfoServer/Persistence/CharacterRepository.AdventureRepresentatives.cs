using Microsoft.Data.Sqlite;
using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public AdventureSnapshot CommitAdventureRepresentative(AccountOwners.Lease owner, AdventureRepresentativePlan plan,
        AdventureCatalog catalog, DateTimeOffset now) => owner.Execute(() =>
    {
        if (plan.ActorId == 0) throw new InvalidDataException("冒险团代表操作缺少真实角色上下文");
        using var db = database.Open(); using var write = database.BeginWrite(db, "CharacterRepository.CommitAdventureRepresentative", deferred: true);
        using var tx = write.Transaction;

        var result = CommitAdventureRepresentativeInTransaction(db, tx, out bool commit, owner, plan, catalog, now);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AdventureSnapshot CommitAdventureRepresentativeInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, AdventureRepresentativePlan plan, AdventureCatalog catalog, DateTimeOffset now)
    {
        commit = false;
        if (plan.ActorId == 0) throw new InvalidDataException("冒险团代表操作缺少真实角色上下文");
        var current = ReadAdventure(db, tx, owner.Account, catalog, now);
        if (!current.Members.Any(member => member.Id == plan.ActorId) || !current.Members.SequenceEqual(plan.Before.Members) ||
            JsonSerializer.Serialize(current.State) != JsonSerializer.Serialize(plan.Before.State))
            throw new InvalidOperationException("冒险团或角色名册在代表规划后已变化");
        var after = current.State with { Representatives = plan.After };
        after.Validate(catalog);
        if (!plan.Changed) { commit = true; return current; }
        WriteAdventureBalances(db, tx, owner.Account, current.State, after, catalog);
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        command.CommandText = "DELETE FROM account_adventure_representatives WHERE account=@account";
        command.ExecuteNonQuery();
        foreach (var row in plan.After)
        {
            if (row.CharacterId is { } id && !current.Members.Any(member => member.Id == id && member.Job == row.Job &&
                member.ProfessionGrow == row.Grow && catalog.Eligible(member.Job, member.Grow, member.Level)))
                throw new InvalidDataException("代表不属于当前账号或职业资格");
            GuildBind(command, "@job", row.Job); GuildBind(command, "@grow", row.Grow);
            GuildBind(command, "@id", (object?)row.CharacterId ?? DBNull.Value);
            command.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_representatives VALUES(@account,@job,@grow,@id)" : "INSERT INTO account_adventure_representatives(account,job,grow,character_id) VALUES(@account,@job,@grow,@id)");
            command.ExecuteNonQuery();
            command.Parameters.RemoveAt("@job"); command.Parameters.RemoveAt("@grow"); command.Parameters.RemoveAt("@id");
        }
        var committed = ReadAdventure(db, tx, owner.Account, catalog, now);
        commit = true; return committed;
    }
}
