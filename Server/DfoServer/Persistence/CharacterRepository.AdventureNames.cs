using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public string ReadAdventureName(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = ReadAdventureNameInTransaction(db, null, owner);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal string ReadAdventureNameInTransaction(DbConnection db, DbTransaction? tx, AccountOwners.Lease owner)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT CASE WHEN name_initialized=1 THEN name ELSE '' END FROM account_adventures WHERE account=@account";
        GuildBind(query, "@account", owner.Account);
        object? value = query.ExecuteScalar();
        return value is byte[] bytes ? new System.Text.UTF8Encoding(false, true).GetString(bytes) : value as string ?? "";
    }

    public bool AdventureNameExists(AccountOwners.Lease owner, string name) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = AdventureNameExistsInTransaction(db, null, owner, name);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool AdventureNameExistsInTransaction(DbConnection db, DbTransaction? tx, AccountOwners.Lease owner, string name)
    {
        return AdventureNameExists(db, tx, owner.Account, name);
    }

    static bool AdventureNameExists(DbConnection db, DbTransaction? tx, string account, string name)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = db is SqliteConnection ? "SELECT EXISTS(SELECT 1 FROM account_adventures WHERE name_initialized=1 AND name=@name COLLATE NOCASE AND account<>@account)" : "SELECT EXISTS(SELECT 1 FROM account_adventures WHERE name_initialized=1 AND __r95_name_key=" + CharacterDirectorySchema.NameKey("@name") + " AND account<>@account)";
        GuildBind(query, "@name", name);
        GuildBind(query, "@account", account);
        return Convert.ToInt64(query.ExecuteScalar()) != 0;
    }

    public AdventureNameCommit CommitAdventureName(AccountOwners.Lease owner, AdventureNamePlan plan, AdventureCatalog catalog,
        DateTimeOffset now) => owner.Execute<AdventureNameCommit>(() =>
    {
        var allowed = plan.Before.State with { Name = plan.After.Name, NameInitialized = true };
        if (!AdventureName.IsValid(plan.After.Name) || JsonSerializer.Serialize(allowed) != JsonSerializer.Serialize(plan.After) ||
            plan.Inventory is not null && plan.Expected is null)
            throw new InvalidDataException("冒险团名称计划越界");
        plan.After.Validate(catalog);
        bool changed = plan.After != plan.Before.State;
        using var db = database.Open();
        // 名称占用复验与写入共享同一writer；先查询再独立提交会允许两个账号抢到相同名称。
        using var write = database.BeginWrite(db, "CharacterRepository.CommitAdventureName", deferred: !changed);
        using var tx = write.Transaction;

        var result = CommitAdventureNameInTransaction(db, tx, out bool commit, owner, plan, catalog, now);
        if (commit)
        {
            tx.Commit();
            owner.Display.NameCommitted();
        }
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AdventureNameCommit CommitAdventureNameInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, AdventureNamePlan plan, AdventureCatalog catalog, DateTimeOffset now)
    {
        commit = false;
        var allowed = plan.Before.State with { Name = plan.After.Name, NameInitialized = true };
        if (!AdventureName.IsValid(plan.After.Name) || JsonSerializer.Serialize(allowed) != JsonSerializer.Serialize(plan.After) ||
            plan.Inventory is not null && plan.Expected is null)
            throw new InvalidDataException("冒险团名称计划越界");
        plan.After.Validate(catalog);
        bool changed = plan.After != plan.Before.State;
        if (changed) LockAdventureName(db, tx);
        var current = ReadAdventure(db, tx, owner.Account, catalog, now);
        if (JsonSerializer.Serialize(current.State) != JsonSerializer.Serialize(plan.Before.State)) return new(false, 19);
        if (!changed) return new(true, 0, current, plan.Expected);
        if (AdventureNameExists(db, tx, owner.Account, plan.After.Name)) return new(false, 20);
        var character = plan.Expected;
        if (plan.Inventory is { } inventory)
            character = CommitInventoryInTransaction(db, tx, owner, character!, inventory);
        WriteAdventureBalances(db, tx, owner.Account, current.State, plan.After, catalog);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@name", plan.After.Name);
        GuildBind(command, "@revision", current.State.Revision + 1);
        command.CommandText = "UPDATE account_adventures SET name=@name,name_initialized=1 WHERE account=@account AND revision=@revision";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("冒险团名称版本失配");
        command.Parameters.Clear();
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@event", Guid.NewGuid().ToString("N"));
        GuildBind(command, "@character", (object?)character?.Id ?? DBNull.Value);
        GuildBind(command, "@action", plan.Inventory is null ? "name_initialize" : "name_change");
        GuildBind(command, "@before", current.State.Revision);
        GuildBind(command, "@revision", current.State.Revision + 1);
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_receipts VALUES(@account,@event,@character,@action,0,@before,@revision)" : "INSERT INTO account_adventure_receipts(account,event_id,character_id,action,amount,before_revision,revision) VALUES(@account,@event,@character,@action,0,@before,@revision)");
        command.ExecuteNonQuery();
        var committed = ReadAdventure(db, tx, owner.Account, catalog, now);
        commit = true;
        return new(true, 0, committed, character);
    }
}
