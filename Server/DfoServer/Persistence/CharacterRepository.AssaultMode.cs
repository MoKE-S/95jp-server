using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static AssaultDailyCounts ReadAssaultDaily(DbConnection db, DbTransaction? tx, ushort id, string account, int day)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT day,clear_count,hidden_count FROM character_assault_daily WHERE character_id=@id AND account=@account";
        GuildBind(query, "@id", id);
        GuildBind(query, "@account", account);
        using var reader = query.ExecuteReader();
        // 跨日即视为重置；旧日行在下一次通关时覆盖。
        return reader.Read() && reader.GetInt64(0) == day ? new(reader.GetInt32(1), reader.GetInt32(2)) : default;
    }

    public AssaultDailyCounts LoadAssaultDaily(AccountOwners.Lease owner, ushort characterId, int day) => owner.Execute(() =>
    {
        using var db = database.Open();

        var participantResult = LoadAssaultDailyInTransaction(db, null, owner, characterId, day);
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AssaultDailyCounts LoadAssaultDailyInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner, ushort characterId, int day)
    {
        return ReadAssaultDaily(db, tx, characterId, owner.Account, day);
    }

    public AssaultDailyCommit CommitAssaultClear(AccountOwners.Lease owner, Character expected, int day, bool hidden, InventoryPlan? reward) =>
        owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitAssaultClear");
        using var tx = write.Transaction;

        var participantResult = CommitAssaultClearInTransaction(db, tx, out bool commit, owner, expected, day, hidden, reward);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AssaultDailyCommit CommitAssaultClearInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, int day, bool hidden, InventoryPlan? reward)
    {
        commit = false;
        var counts = AssaultModeEntryPolicy.AfterClear(ReadAssaultDaily(db, tx, expected.Id, owner.Account, day), hidden);
        var character = reward is null ? expected : CommitInventoryInTransaction(db, tx, owner, expected, reward);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_assault_daily(character_id,account,day,clear_count,hidden_count)
            VALUES(@id,@account,@day,@clear,@hidden)
            ON CONFLICT(character_id) DO UPDATE SET account=excluded.account,day=excluded.day,
              clear_count=excluded.clear_count,hidden_count=excluded.hidden_count;
            """ : "UPDATE character_assault_daily SET account=@account,day=@day, clear_count=@clear,hidden_count=@hidden WHERE character_id=@id; INSERT INTO character_assault_daily(character_id,account,day,clear_count,hidden_count) SELECT @id,@account,@day,@clear,@hidden WHERE NOT EXISTS(SELECT 1 FROM character_assault_daily WHERE character_id=@id)");
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@day", day);
        GuildBind(command, "@clear", counts.Clears);
        GuildBind(command, "@hidden", counts.Hidden);
        command.ExecuteNonQuery();
        commit = true;
        return new AssaultDailyCommit(character, counts);
    }
}
