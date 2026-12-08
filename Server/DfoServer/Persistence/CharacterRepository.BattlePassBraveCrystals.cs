using System.Data.Common;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    void ApplyBattlePassBraveCrystalAcquisition(DbConnection db, DbTransaction tx, string account,
        AdventureCreditPlan plan, AdventureCreditSource source, AdventureCatalog catalog, MariaGrowthBatchState? batchState = null)
    {
        if (battlePassMissionPolicy is not { } policy) return;
        uint acquired = BattlePassBraveCrystalSource.Acquired(plan, source, catalog);
        if (acquired == 0) return;
        var now = BattlePassBraveCrystalSource.OccurredAt(plan);
        if (!(batchState?.ActiveBattlePassMissions(policy, now) ?? ActiveBattlePassMissions(db, tx, policy, now)).Any(row => BattlePassBraveCrystalSource.Matches(row.Key.Category, row.Definition))) return;
        if (batchState is not null)
        {
            var batchBefore = batchState.ReadBattlePassMissionState(policy, now)!;
            var eligible = batchBefore.Slots.Where(row => BattlePassBraveCrystalSource.Matches(row.Instance.Key.Category, row.Instance.Definition)).ToArray();
            if (eligible.Length == 0) return;
            batchState.RecordBattlePassSource(BattlePassBraveCrystalSource.SourceKind,
                BattlePassBraveCrystalSource.SourceId(plan.Before.Revision), now);
            foreach (var slot in eligible.Where(row => !row.Completed && row.Count < row.Instance.Definition.RequiredCount))
                batchState.AddBattlePassProgress(slot, BattlePassBraveCrystalSource.NextCount(slot.Instance.Definition, slot.Count, acquired));
            return;
        }
        using var command = db.CreateCommand(); command.Transaction = tx;
        DirectoryBind(command, "@account", DirectoryText(db, account)); DirectoryBind(command, "@season", policy.SeasonKey);
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_battle_pass_seasons(account,season_key) VALUES(@account,@season) ON CONFLICT(account,season_key) DO NOTHING" : "INSERT INTO account_battle_pass_seasons(account,season_key) SELECT @account,@season WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season)");
        command.ExecuteNonQuery();
        var before = ReadBattlePassMissionState(db, tx, account, policy, now);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at)
            VALUES(@account,@kind,@source,@season,@at)
            ON CONFLICT(account,source_kind,source_id) DO NOTHING
            """ : "INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at) SELECT @account,@kind,@source,@season,@at WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind=@kind AND source_id=@source)");
        DirectoryBind(command, "@kind", BattlePassBraveCrystalSource.SourceKind);
        DirectoryBind(command, "@source", BattlePassBraveCrystalSource.SourceId(plan.Before.Revision)); DirectoryBind(command, "@at", now.ToUnixTimeSeconds());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("骁勇结晶原经验取得已经提交");
        int changed = 0;
        foreach (var slot in before.Slots.Where(row => BattlePassBraveCrystalSource.Matches(row.Instance.Key.Category, row.Instance.Definition) &&
            !row.Completed && row.Count < row.Instance.Definition.RequiredCount))
        {
            using var update = db.CreateCommand(); update.Transaction = tx;
            update.CommandText = (db is SqliteConnection ? """
                INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count)
                VALUES(@account,@season,@category,@period,@mission,@next)
                ON CONFLICT(account,season_key,category,period_key,mission_id)
                DO UPDATE SET current_count=@next WHERE current_count=@before
                """ : "UPDATE account_battle_pass_mission_progress SET current_count=@next WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission AND (current_count=@before); INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count) SELECT @account,@season,@category,@period,@mission,@next WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_mission_progress WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission)");
            DirectoryBind(update, "@account", DirectoryText(db, account)); DirectoryBind(update, "@season", policy.SeasonKey);
            DirectoryBind(update, "@category", slot.Instance.Key.Category); DirectoryBind(update, "@period", slot.Instance.Key.Period);
            DirectoryBind(update, "@mission", slot.Instance.Key.Id); DirectoryBind(update, "@before", slot.Count);
            DirectoryBind(update, "@next", BattlePassBraveCrystalSource.NextCount(slot.Instance.Definition, slot.Count, acquired));
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("骁勇结晶原经验取得任务进度在同事务内变化");
            changed++;
        }
        if (changed == 0) return;
        command.CommandText = "UPDATE account_battle_pass_seasons SET revision=@next WHERE account=@account AND season_key=@season AND revision=@before";
        DirectoryBind(command, "@next", checked(before.Season.Revision + 1)); DirectoryBind(command, "@before", before.Season.Revision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("骁勇结晶原经验取得任务赛季版本在同事务内变化");
    }
}
