using System.Data.Common;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    void ApplyBattlePassGuildHallEntry(DbConnection db, DbTransaction tx, string account,
        DfoServer.Game.Characters.Character expected, DfoServer.GameWorld.Towns.Location target, uint guildId,
        GuildHallEntryFact? fact)
    {
        if (battlePassMissionPolicy is not { } policy || fact is null) return;
        var at = fact.Clock.GetUtcNow();
        if (ActiveBattlePassMissions(db, tx, policy, at).IsEmpty) return;
        if (at < fact.PlannedAt || !fact.Matches(expected, target, guildId))
            throw new InvalidDataException("公会大厅入场来源与实际位置事务不一致");
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@account", account); GuildBind(command, "@season", policy.SeasonKey);
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_battle_pass_seasons(account,season_key) VALUES(@account,@season) ON CONFLICT(account,season_key) DO NOTHING" : "INSERT INTO account_battle_pass_seasons(account,season_key) SELECT @account,@season WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season)");
        command.ExecuteNonQuery();
        var before = ReadBattlePassMissionState(db, tx, account, policy, at);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at)
            VALUES(@account,'guild_hall_entry',@source,@season,@at)
            ON CONFLICT(account,source_kind,source_id) DO NOTHING
            """ : "INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at) SELECT @account,'guild_hall_entry',@source,@season,@at WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind='guild_hall_entry' AND source_id=@source)");
        GuildBind(command, "@source", fact.Id.ToString("N")); GuildBind(command, "@at", at.ToUnixTimeSeconds());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("公会大厅入场来源已经提交");
        int changed = 0;
        foreach (var slot in before.Slots.Where(row => BattlePassGuildHallEntrySource.Matches(row.Instance.Definition, target.Town) &&
            !row.Completed && row.Count < row.Instance.Definition.RequiredCount))
        {
            using var update = db.CreateCommand(); update.Transaction = tx;
            update.CommandText = (db is SqliteConnection ? """
                INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count)
                VALUES(@account,@season,@category,@period,@mission,@next)
                ON CONFLICT(account,season_key,category,period_key,mission_id)
                DO UPDATE SET current_count=@next WHERE current_count=@before
                """ : "UPDATE account_battle_pass_mission_progress SET current_count=@next WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission AND (current_count=@before); INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count) SELECT @account,@season,@category,@period,@mission,@next WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_mission_progress WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period AND mission_id=@mission)");
            GuildBind(update, "@account", account); GuildBind(update, "@season", policy.SeasonKey);
            GuildBind(update, "@category", slot.Instance.Key.Category); GuildBind(update, "@period", slot.Instance.Key.Period);
            GuildBind(update, "@mission", slot.Instance.Key.Id); GuildBind(update, "@before", slot.Count);
            GuildBind(update, "@next", checked(slot.Count + 1));
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("公会大厅入场任务进度在同事务内变化");
            changed++;
        }
        if (changed == 0) return;
        command.CommandText = "UPDATE account_battle_pass_seasons SET revision=@next WHERE account=@account AND season_key=@season AND revision=@before";
        GuildBind(command, "@next", checked(before.Season.Revision + 1)); GuildBind(command, "@before", before.Season.Revision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("公会大厅入场任务赛季版本在同事务内变化");
    }
}
