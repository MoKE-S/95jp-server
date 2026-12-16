using Microsoft.Data.Sqlite;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IAdventureGmStore
{
    public AdventureState SetAdventure(AccountOwners.Lease owner, long revision, int? level, string? name, DateTimeOffset now) => owner.Execute(() =>
    {
        var catalog = adventureCatalog ?? throw new InvalidOperationException("冒险团资源未装配");
        using var db = database.Open();
        AdventureState before;
        using (var read = AccountDatabase.ReadSnapshot(db))
            before = ReadAdventureState(db, read, owner.Account, catalog, now) ?? throw new InvalidOperationException("请先登录一次以初始化冒险团");
        if (before.Revision != revision) throw new InvalidOperationException("冒险团状态已变化，请刷新后重试");
        var after = AdventureAdministration.Prepare(before, catalog, level, name);
        if (after == before) return before;
        using var write = database.BeginWrite(db, "CharacterRepository.SetAdventure");
        using var tx = write.Transaction;
        var result = SetAdventureInTransaction(db, tx, out bool commit, owner, before, level, name, now);
        if (commit)
        {
            tx.Commit();
            if (name is not null) owner.Display.NameCommitted();
            if (level is not null) owner.Display.GrowthCommitted();
        }
        return result;
    });

    internal AdventureState SetAdventureInTransaction(System.Data.Common.DbConnection db,
        System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner,
        AdventureState before, int? level, string? name, DateTimeOffset now)
    {
        commit = false;
        var catalog = adventureCatalog ?? throw new InvalidOperationException("冒险团资源未装配");
        long revision = before.Revision;
        var after = AdventureAdministration.Prepare(before, catalog, level, name);
        if (name is not null && after.Name != before.Name) LockAdventureName(db, tx);
        var current = ReadAdventureState(db, tx, owner.Account, catalog, now) ?? throw new InvalidOperationException("冒险团记录已移除");
        if (JsonSerializer.Serialize(current) != JsonSerializer.Serialize(before)) throw new InvalidOperationException("冒险团状态已变化，请刷新后重试");
        if (after == before) return before;
        if (name is not null && AdventureNameExists(db, tx, owner.Account, name)) throw new InvalidOperationException("冒险团名已被其他账号使用");
        WriteAdventureBalances(db, tx, owner.Account, before, after, catalog);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "UPDATE account_adventures SET name=@name,name_initialized=@initialized WHERE account=@account AND revision=@revision";
        GuildBind(command, "@name", after.Name);
        GuildBind(command, "@initialized", after.NameInitialized);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", revision + 1);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("冒险团版本失配");
        command.Parameters.Clear();
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_receipts VALUES(@account,@event,NULL,@action,0,@before,@revision)" : "INSERT INTO account_adventure_receipts(account,event_id,character_id,action,amount,before_revision,revision) VALUES(@account,@event,NULL,@action,0,@before,@revision)");
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@event", Guid.NewGuid().ToString("N"));
        GuildBind(command, "@action", level is not null ? "gm_level" : "gm_name");
        GuildBind(command, "@before", revision);
        GuildBind(command, "@revision", revision + 1);
        command.ExecuteNonQuery();
        commit = true;
        return after with { Revision = revision + 1 };
    }
}
