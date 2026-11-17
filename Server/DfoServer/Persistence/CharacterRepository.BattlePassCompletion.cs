using System.Data.Common;
using DfoServer.Game.BattlePass;
using DfoServer.GameWorld.BattlePass;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 本服口径：日/周任务首次XPclaim成功提交才算完成；与原claim共用事务和一次季revision。
    // 唯一claim写入之后才调用，无额外source表、不自动领经验，也不递归赛季任务。
    static void ApplyBattlePassMissionCompletion(DbConnection db, DbTransaction tx, string account,
        BattlePassMissionState current, byte completedCategory)
    {
        if (completedCategory > 1) return;
        foreach (var slot in current.Slots.Where(row => row.Instance.Key.Category == 2 &&
            IsBattlePassCompletion(row.Instance.Definition, completedCategory) &&
            !row.Completed && row.Count < row.Instance.Definition.RequiredCount))
        {
            using var update = db.CreateCommand(); update.Transaction = tx;
            update.CommandText = (db is SqliteConnection ? """
                INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count)
                VALUES(@account,@season,2,@period,@mission,@next)
                ON CONFLICT(account,season_key,category,period_key,mission_id)
                DO UPDATE SET current_count=@next WHERE current_count=@before
                """ : "UPDATE account_battle_pass_mission_progress SET current_count=@next WHERE account=@account AND season_key=@season AND category=2 AND period_key=@period AND mission_id=@mission AND (current_count=@before); INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count) SELECT @account,@season,2,@period,@mission,@next WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_mission_progress WHERE account=@account AND season_key=@season AND category=2 AND period_key=@period AND mission_id=@mission)");
            GuildBind(update, "@account", account);
            GuildBind(update, "@season", current.Season.SeasonKey);
            GuildBind(update, "@period", slot.Instance.Key.Period);
            GuildBind(update, "@mission", slot.Instance.Key.Id);
            GuildBind(update, "@before", slot.Count);
            GuildBind(update, "@next", checked(slot.Count + 1));
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("完成任务累计在同事务内变化");
        }
    }

    static bool IsBattlePassCompletion(BattlePassMission definition, byte category) =>
        definition.RawTypeCode == 36 && definition.RawParameter == category && definition.Experience == 1600 &&
        (category == 0 && definition.Id == 54 && definition.RequiredCount == 150 ||
         category == 1 && definition.Id == 55 && definition.RequiredCount == 30);
}
