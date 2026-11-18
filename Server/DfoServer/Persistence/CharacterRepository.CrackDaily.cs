using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static CrackDailyState ReadCrackDaily(DbConnection db, DbTransaction? tx, ushort id, string account, int day)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT day,clear_count,daily_reward FROM character_crack_daily WHERE character_id=@id AND account=@account";
        GuildBind(query, "@id", id);
        GuildBind(query, "@account", account);
        using var reader = query.ExecuteReader();
        return reader.Read() && reader.GetInt64(0) == day
            ? new(reader.GetInt32(1), reader.GetInt32(2) != 0)
            : default;
    }

    public CrackDailyState LoadCrackDaily(AccountOwners.Lease owner, ushort characterId, int day) => owner.Execute(() =>
    {
        using var db = database.Open();

        var participantResult = LoadCrackDailyInTransaction(db, null, owner, characterId, day);
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal CrackDailyState LoadCrackDailyInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner, ushort characterId, int day)
    {
        return ReadCrackDaily(db, tx, characterId, owner.Account, day);
    }

    public CrackDailyCommit CommitCrackClear(AccountOwners.Lease owner, Character expected, int day, CrackDailyState state, InventoryPlan? reward) =>
        owner.Execute(() =>
        {
            if (state.Clears < 0) throw new InvalidDataException("次元裂缝当日通关次数无效");
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.CommitCrackClear");
            using var tx = write.Transaction;

        var participantResult = CommitCrackClearInTransaction(db, tx, out bool commit, owner, expected, day, state, reward);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal CrackDailyCommit CommitCrackClearInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, int day, CrackDailyState state, InventoryPlan? reward)
    {
        commit = false;
            if (state.Clears < 0) throw new InvalidDataException("次元裂缝当日通关次数无效");
            var character = reward is null ? expected : CommitInventoryInTransaction(db, tx, owner, expected, reward);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = (db is SqliteConnection ? """
                INSERT INTO character_crack_daily(character_id,account,day,clear_count,daily_reward)
                VALUES(@id,@account,@day,@clear,@daily)
                ON CONFLICT(character_id) DO UPDATE SET account=excluded.account,day=excluded.day,
                  clear_count=excluded.clear_count,daily_reward=excluded.daily_reward;
                """ : "UPDATE character_crack_daily SET account=@account,day=@day, clear_count=@clear,daily_reward=@daily WHERE character_id=@id; INSERT INTO character_crack_daily(character_id,account,day,clear_count,daily_reward) SELECT @id,@account,@day,@clear,@daily WHERE NOT EXISTS(SELECT 1 FROM character_crack_daily WHERE character_id=@id)");
            GuildBind(command, "@id", expected.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@day", day);
            GuildBind(command, "@clear", state.Clears);
            GuildBind(command, "@daily", state.DailyGranted ? 1 : 0);
            command.ExecuteNonQuery();
            commit = true;
            return new CrackDailyCommit(character, state);
    }
}
