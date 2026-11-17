using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DfoServer.Game.BattlePass;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // UTF8规范JSON三元组：版本、赛季、服务器日。固定128bit键沿用来源表32位大写hex合同。
    static string BattlePassDailyLoginSourceId(string season, int day)
    {
        byte[] naturalKey = JsonSerializer.SerializeToUtf8Bytes(new[]
            { "battle-pass-daily-login/v1", season, day.ToString(CultureInfo.InvariantCulture) });
        return Convert.ToHexString(SHA256.HashData(naturalKey).AsSpan(0, 16));
    }

    // 同日冒险团事实不能替代战令日账；只有本次真实登录且本季日账缺失才进入writer。
    bool BattlePassDailyLoginPending(DbConnection db, DbTransaction? tx, string account,
        int previousDay, int day, DateTimeOffset now)
    {
        if (day < previousDay || battlePassMissionPolicy is not { } policy ||
            !ActiveBattlePassMissions(db, tx, policy, now).Any(row => BattlePassMissionPolicy.IsDailyLogin(row.Definition))) return false;
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind='daily_login' AND source_id=@source";
        GuildBind(query, "@account", account);
        GuildBind(query, "@source", BattlePassDailyLoginSourceId(policy.SeasonKey, day));
        return query.ExecuteScalar() is null;
    }

    // 仅由真实登录初始化的原连接/事务调用，不回填历史天数，不自动授予任务经验。
    void ApplyBattlePassDailyLogin(DbConnection db, DbTransaction tx, string account, int day, DateTimeOffset now)
    {
        if (battlePassMissionPolicy is not { } policy ||
            !ActiveBattlePassMissions(db, tx, policy, now).Any(row => BattlePassMissionPolicy.IsDailyLogin(row.Definition))) return;
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@account", account); GuildBind(command, "@season", policy.SeasonKey);
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_battle_pass_seasons(account,season_key) VALUES(@account,@season) ON CONFLICT(account,season_key) DO NOTHING" : "INSERT INTO account_battle_pass_seasons(account,season_key) SELECT @account,@season WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season)");
        command.ExecuteNonQuery();
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at)
            VALUES(@account,'daily_login',@source,@season,@at)
            ON CONFLICT(account,source_kind,source_id) DO NOTHING
            """ : "INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at) SELECT @account,'daily_login',@source,@season,@at WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind='daily_login' AND source_id=@source)");
        GuildBind(command, "@source", BattlePassDailyLoginSourceId(policy.SeasonKey, day));
        GuildBind(command, "@at", now.ToUnixTimeSeconds());
        if (command.ExecuteNonQuery() != 1) return;
        var before = ReadBattlePassMissionState(db, tx, account, policy, now);
        int changed = 0;
        foreach (var slot in before.Slots.Where(row => BattlePassMissionPolicy.IsDailyLogin(row.Instance.Definition) &&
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
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("登录任务进度在同事务内变化");
            changed++;
        }
        if (changed == 0) return;
        command.CommandText = "UPDATE account_battle_pass_seasons SET revision=@next WHERE account=@account AND season_key=@season AND revision=@before";
        GuildBind(command, "@next", checked(before.Season.Revision + 1));
        GuildBind(command, "@before", before.Season.Revision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("登录任务赛季版本在同事务内变化");
    }
}
