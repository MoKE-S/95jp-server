using System.Data.Common;

using DfoServer.Game.BattlePass;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    void ApplyBattlePassExperienceGain(DbConnection db, DbTransaction tx, string account,
        string domain, string identity, ulong gainedExperience, DateTimeOffset? sampledAt = null,
        MariaGrowthBatchState? batchState = null)
    {
        if (battlePassMissionPolicy is not { } policy || gainedExperience == 0) return;
        var at = sampledAt ?? battlePassClock.GetUtcNow();
        var active = batchState?.ActiveBattlePassMissions(policy, at) ?? ActiveBattlePassMissions(db, tx, policy, at);
        if (active.IsEmpty) return;
        string source = BattlePassExperienceGainSource.SourceKey(domain, identity);
        if (batchState is not null)
        {
            batchState.EnsureBattlePassSeason();
            var before = batchState.ReadBattlePassMissionState(policy, at)!;
            var eligible = before.Slots
                .Where(row => BattlePassExperienceGainSource.Matches(row.Instance.Key.Category, row.Instance.Definition))
                .ToArray();
            if (eligible.Length == 0) return;
            batchState.RecordBattlePassSource("character_experience_gain", source, at);
            foreach (var slot in eligible.Where(row => !row.Completed && row.Count < row.Instance.Definition.RequiredCount))
            {
                ulong capped = Math.Min((ulong)slot.Instance.Definition.RequiredCount, (ulong)slot.Count + gainedExperience);
                batchState.AddBattlePassProgress(slot, checked((int)capped));
            }
            return;
        }
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@season", policy.SeasonKey);
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_battle_pass_seasons(account,season_key) VALUES(@account,@season) ON CONFLICT(account,season_key) DO NOTHING" : "INSERT INTO account_battle_pass_seasons(account,season_key) SELECT @account,@season WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season)");
        command.ExecuteNonQuery();
        var beforeState = ReadBattlePassMissionState(db, tx, account, policy, at);
        var eligibleState = beforeState.Slots
            .Where(row => BattlePassExperienceGainSource.Matches(row.Instance.Key.Category, row.Instance.Definition))
            .ToArray();
        if (eligibleState.Length == 0) return;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at)
            VALUES(@account,'character_experience_gain',@source,@season,@at)
            ON CONFLICT(account,source_kind,source_id) DO NOTHING
            """ : "INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at) SELECT @account,'character_experience_gain',@source,@season,@at WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind='character_experience_gain' AND source_id=@source)");
        DirectoryBind(command, "@source", source);
        DirectoryBind(command, "@at", at.ToUnixTimeSeconds());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("角色经验战令来源已提交，不能重复累计");
        int changed = 0;
        foreach (var slot in eligibleState.Where(row => !row.Completed && row.Count < row.Instance.Definition.RequiredCount))
        {
            ulong capped = Math.Min((ulong)slot.Instance.Definition.RequiredCount, (ulong)slot.Count + gainedExperience);
            using var update = db.CreateCommand();
            update.Transaction = tx;
            update.CommandText = (db is SqliteConnection ? """
                INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count)
                VALUES(@account,@season,@category,@period,@mission,@next)
                ON CONFLICT(account,season_key,category,period_key,mission_id)
                DO UPDATE SET current_count=@next WHERE current_count=@before
                """ : "UPDATE account_battle_pass_mission_progress SET current_count=@next WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission AND (current_count=@before); INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count) SELECT @account,@season,@category,@period,@mission,@next WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_mission_progress WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission)");
            DirectoryBind(update, "@account", DirectoryText(db, account));
            DirectoryBind(update, "@season", policy.SeasonKey);
            DirectoryBind(update, "@category", slot.Instance.Key.Category);
            DirectoryBind(update, "@period", slot.Instance.Key.Period);
            DirectoryBind(update, "@mission", slot.Instance.Key.Id);
            DirectoryBind(update, "@before", slot.Count);
            DirectoryBind(update, "@next", checked((int)capped));
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("角色经验战令任务进度在同事务内变化");
            changed++;
        }
        if (changed == 0) return;
        command.CommandText = "UPDATE account_battle_pass_seasons SET revision=@next WHERE account=@account AND season_key=@season AND revision=@before";
        DirectoryBind(command, "@next", checked(beforeState.Season.Revision + 1));
        DirectoryBind(command, "@before", beforeState.Season.Revision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("角色经验战令赛季版本在同事务内变化");
    }
}
