using System.Data.Common;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Dungeons;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    void ApplyBattlePassDungeonDeath(DbConnection db, DbTransaction tx, string account,
        SinglePlayerDungeonRun run, PreparedDungeonDeath prepared, MariaGrowthBatchState? batchState = null)
    {
        if(prepared.BattlePassActivity is not {} fact || battlePassMissionPolicy is not {} policy ||
            policy.Active(fact.Clock.GetUtcNow()).IsEmpty) return;
        if(!fact.MatchesDeath(run,prepared)) throw new InvalidDataException("战令死亡来源与原权威准备不一致");
        ApplyBattlePassDungeonActivity(db,tx,account,fact,batchState);
    }

    void ApplyBattlePassDungeonActivity(DbConnection db, DbTransaction tx, string account,
        BattlePassDungeonActivity? fact, MariaGrowthBatchState? batchState = null)
    {
        if(battlePassMissionPolicy is not {} policy || fact is null) return;
        var at=fact.Clock.GetUtcNow();
        if((batchState?.ActiveBattlePassMissions(policy, at) ?? ActiveBattlePassMissions(db, tx, policy, at)).IsEmpty) return;
        if(at<fact.PlannedAt || fact.Amount<=0) throw new InvalidDataException("战令副本来源时刻或实际增量无效");
        if(batchState is not null)
        {
            batchState.EnsureBattlePassSeason();
            var batchBefore=batchState.ReadBattlePassMissionState(policy,at)!;
            var batchEligible=batchBefore.Slots.Where(row=>fact.MatchesMission(row.Instance.Key.Category,row.Instance.Definition)).ToArray();
            if(batchEligible.Length==0)return;
            batchState.RecordBattlePassSource(fact.SourceKind,fact.SourceId,at);
            foreach(var slot in batchEligible.Where(row=>!row.Completed && row.Count<row.Instance.Definition.RequiredCount))
                batchState.AddBattlePassProgress(slot,(int)Math.Min(slot.Instance.Definition.RequiredCount,(long)slot.Count+fact.Amount));
            return;
        }
        using var command=db.CreateCommand();command.Transaction=tx;
        DirectoryBind(command, "@account", DirectoryText(db, account));DirectoryBind(command, "@season",policy.SeasonKey);
        command.CommandText=(db is SqliteConnection ? "INSERT INTO account_battle_pass_seasons(account,season_key) VALUES(@account,@season) ON CONFLICT(account,season_key) DO NOTHING" : "INSERT INTO account_battle_pass_seasons(account,season_key) SELECT @account,@season WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season)");
        command.ExecuteNonQuery();
        var before=ReadBattlePassMissionState(db,tx,account,policy,at);
        var eligible=before.Slots.Where(row=>fact.MatchesMission(row.Instance.Key.Category,row.Instance.Definition)).ToArray();
        if(eligible.Length==0)return;
        command.CommandText=(db is SqliteConnection ? """
            INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at)
            VALUES(@account,@kind,@source,@season,@at) ON CONFLICT(account,source_kind,source_id) DO NOTHING
            """ : "INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at) SELECT @account,@kind,@source,@season,@at WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind=@kind AND source_id=@source)");
        DirectoryBind(command, "@kind",fact.SourceKind);DirectoryBind(command, "@source",fact.SourceId);
        DirectoryBind(command, "@at",at.ToUnixTimeSeconds());
        if(command.ExecuteNonQuery()!=1)throw new InvalidOperationException("原副本来源已提交，不能重复消费或死亡");
        int changed=0;
        foreach(var slot in eligible.Where(row=>!row.Completed && row.Count<row.Instance.Definition.RequiredCount))
        {
            using var update=db.CreateCommand();update.Transaction=tx;
            update.CommandText=(db is SqliteConnection ? """
                INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count)
                VALUES(@account,@season,@category,@period,@mission,@next)
                ON CONFLICT(account,season_key,category,period_key,mission_id)
                DO UPDATE SET current_count=@next WHERE current_count=@before
                """ : "UPDATE account_battle_pass_mission_progress SET current_count=@next WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission AND (current_count=@before); INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count) SELECT @account,@season,@category,@period,@mission,@next WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_mission_progress WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission)");
            DirectoryBind(update, "@account", DirectoryText(db, account));DirectoryBind(update, "@season",policy.SeasonKey);
            DirectoryBind(update, "@category",slot.Instance.Key.Category);DirectoryBind(update, "@period",slot.Instance.Key.Period);
            DirectoryBind(update, "@mission",slot.Instance.Key.Id);DirectoryBind(update, "@before",slot.Count);
            DirectoryBind(update, "@next",(int)Math.Min(slot.Instance.Definition.RequiredCount,(long)slot.Count+fact.Amount));
            if(update.ExecuteNonQuery()!=1)throw new InvalidOperationException("副本来源任务进度在同事务变化");
            changed++;
        }
        if(changed==0)return;
        command.CommandText="UPDATE account_battle_pass_seasons SET revision=@next WHERE account=@account AND season_key=@season AND revision=@before";
        DirectoryBind(command, "@next",checked(before.Season.Revision+1));DirectoryBind(command, "@before",before.Season.Revision);
        if(command.ExecuteNonQuery()!=1)throw new InvalidOperationException("副本来源赛季版本在同事务变化");
    }
}
