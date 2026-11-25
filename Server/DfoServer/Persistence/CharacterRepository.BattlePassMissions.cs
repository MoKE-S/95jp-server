using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IBattlePassMissionStore
{
    BattlePassMissionPolicy? battlePassMissionPolicy;
    Func<DateTimeOffset, bool>? battlePassAvailable;
    bool battlePassDefaultEnabled;
    public bool IsBattlePassAvailable() => battlePassAvailable?.Invoke(battlePassClock.GetUtcNow()) ?? true;
    TimeProvider battlePassClock = TimeProvider.System;
    public void ConfigureBattlePassEvents(Func<DateTimeOffset, bool> available, bool defaultEnabled, TimeProvider? clock = null)
    {
        battlePassAvailable = available; battlePassDefaultEnabled = defaultEnabled; battlePassClock = clock ?? TimeProvider.System;
    }
    internal void ResetBattlePass()
    {
        battlePassMissionPolicy = null;
        battlePassAvailable = null;
        battlePassDefaultEnabled = false;
    }
    static ImmutableArray<BattlePassMissionInstance> ActiveBattlePassMissions(DbConnection db, DbTransaction? tx,
        BattlePassMissionPolicy policy, DateTimeOffset now)
    {
        if (policy.EventControlled && !DfoServer.Game.Events.ServerEventService.BattlePassScheduleActive(
            ServerEventRepository.Read(db, tx, DfoServer.Game.Events.ServerEventService.BattlePassId), now, policy.DefaultEnabled)) return [];
        return policy.Active(now);
    }

    // 仅在Runtime开始接受连接之前装配一次；同season规则一经写入不能静默更改。
    public void ConfigureBattlePassMissions(BattlePassMissionPolicy policy, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (battlePassMissionPolicy is { } previous)
        {
            if (previous.SeasonKey != policy.SeasonKey || previous.RulesJson != policy.RulesJson)
                throw new InvalidOperationException("运行中的战令任务不能更换赛季规则");
            return;
        }
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ConfigureBattlePassMissions");
        using var tx = write.Transaction;
        FreezeBattlePassRulesInTransaction(db, tx, policy);
        tx.Commit();
        UseCommittedBattlePassMissions(policy, clock);
    }

    internal void FreezeBattlePassRulesInTransaction(DbConnection db, DbTransaction tx,
        BattlePassMissionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? "INSERT INTO battle_pass_season_rules VALUES(@season,@start,@end,@rules) ON CONFLICT(season_key) DO NOTHING" : "INSERT INTO battle_pass_season_rules(season_key,start_utc,end_utc,rules_json) SELECT @season,@start,@end,@rules WHERE NOT EXISTS(SELECT 1 FROM battle_pass_season_rules WHERE season_key=@season)");
        GuildBind(command, "@season", policy.SeasonKey);
        GuildBind(command, "@start", policy.Start.ToUnixTimeSeconds());
        GuildBind(command, "@end", policy.End.ToUnixTimeSeconds());
        GuildBind(command, "@rules", policy.RulesJson);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT rules_json FROM battle_pass_season_rules WHERE season_key=@season AND start_utc=@start AND end_utc=@end";
        if (DirectoryScalarText(command.ExecuteScalar()) is not string actual || actual != policy.RulesJson)
            throw new InvalidDataException("已冻结的战令赛季规则与当前配置不同");
    }

    // 仅在冻结规则的事务已确认提交后装配；不能把未提交的规则发布给业务请求。
    internal void UseCommittedBattlePassMissions(BattlePassMissionPolicy policy, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (battlePassMissionPolicy is { } previous &&
            (previous.SeasonKey != policy.SeasonKey || previous.RulesJson != policy.RulesJson))
            throw new InvalidOperationException("运行中的战令任务不能更换赛季规则");
        battlePassClock = clock ?? TimeProvider.System;
        battlePassMissionPolicy = policy;
    }

    internal BattlePassMissionState? ReadBattlePassMissionsInTransaction(DbConnection db, DbTransaction tx,
        AccountOwners.Lease owner, DateTimeOffset now)
    {
        if (battlePassMissionPolicy is not { } policy) return null;
        using var exists = db.CreateCommand(); exists.Transaction = tx;
        exists.CommandText = "SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season";
        GuildBind(exists, "@account", owner.Account);
        GuildBind(exists, "@season", policy.SeasonKey);
        return exists.ExecuteScalar() is null ? null : ReadBattlePassMissionState(db, tx, owner.Account, policy, now);
    }

    public BattlePassMissionState? ReadBattlePassMissions(AccountOwners.Lease owner, DateTimeOffset now) => owner.Execute(() =>
    {
        if (battlePassMissionPolicy is not { } policy) return null;
        using var db = database.Open();
        using (var read = AccountDatabase.ReadSnapshot(db))
        {
            using var exists = db.CreateCommand(); exists.Transaction = read;
            exists.CommandText = "SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season";
            GuildBind(exists, "@account", owner.Account); GuildBind(exists, "@season", policy.SeasonKey);
            if (exists.ExecuteScalar() is not null)
                return ReadBattlePassMissionState(db, read, owner.Account, policy, now);
            if (ActiveBattlePassMissions(db, read, policy, now).IsEmpty) return null;
        }
        // 仅缺失账号季才幂等初始化；已有季的一次只读快照同时提供season与missions。
        using var write = database.BeginWrite(db, "CharacterRepository.ReadBattlePassMissions"); using var tx = write.Transaction;
        if (ActiveBattlePassMissions(db, tx, policy, now).IsEmpty) return null;
        EnsureBattlePassSeasonInTransaction(db, tx, owner, policy.SeasonKey);
        var initialized = ReadBattlePassMissionState(db, tx, owner.Account, policy, now);
        tx.Commit();
        return initialized;
    });

    public BattlePassMissionCommit CommitBattlePassMission(AccountOwners.Lease owner, Character expected, long seasonRevision,
        DateTimeOffset sampledAt, byte action, ushort key, uint category, uint viewRow, TimeProvider clock) => owner.Execute(() =>
    {
        if (action == 0)
            return CommitNativeShopVisit(owner, expected, seasonRevision, sampledAt, key, category, viewRow, clock);
        if (battlePassMissionPolicy is not { } policy || action != 1 || category > 2 || key == 0)
            return BattlePassMissionCommit.Reject();
        // RowIndex仅是客户端显示行提示，不能选择权威18槽或参与唯一claim键。
        _ = viewRow;
        using var db = database.Open(); using var write = database.BeginWrite(db, "CharacterRepository.CommitBattlePassMission");
        using var tx = write.Transaction;

        var result = CommitBattlePassMissionInTransaction(db, tx, out bool commit, owner, expected, seasonRevision, sampledAt, action, key, category, viewRow, clock);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal BattlePassMissionCommit CommitBattlePassMissionInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, long seasonRevision, DateTimeOffset sampledAt, byte action, ushort key, uint category, uint viewRow, TimeProvider clock)
    {
        commit = false;
        if (action == 0)
            return CommitNativeShopVisitInTransaction(db, tx, out commit, owner, expected, seasonRevision, sampledAt, key, category, viewRow, clock);
        if (battlePassMissionPolicy is not { } policy || action != 1 || category > 2 || key == 0)
            return BattlePassMissionCommit.Reject();
        // RowIndex仅是客户端显示行提示，不能选择权威18槽或参与唯一claim键。
        _ = viewRow;
        // 请求采样只确定原任务期段；等待writer后统一重采，旧期段不能挪到新日/周领取。
        var now = clock.GetUtcNow();
        if (now < sampledAt) return BattlePassMissionCommit.Reject();
        var requested = ActiveBattlePassMissions(db, tx, policy, sampledAt).SingleOrDefault(row => row.Key.Category == category && row.Key.Id == key);
        if (requested is null) return BattlePassMissionCommit.Reject();
        var character = Require(db, tx, owner.Account, expected.Name);
        if (character.Id != expected.Id || character.Slot != expected.Slot || character.Revision != expected.Revision)
            return BattlePassMissionCommit.Reject();
        var current = ReadBattlePassMissionState(db, tx, owner.Account, policy, now);
        if (current.Season.Revision != seasonRevision) return BattlePassMissionCommit.Reject();
        var slot = current.Slots.SingleOrDefault(row => row.Instance.Key.Category == category && row.Instance.Key.Id == key);
        if (slot is not { Ready: true } || slot.Instance.Key != requested.Key) return BattlePassMissionCommit.Reject();
        long experience, revision;
        try
        {
            experience = checked(current.Season.TotalExperience + slot.Instance.Experience);
            revision = checked(current.Season.Revision + 1);
        }
        catch (OverflowException) { return BattlePassMissionCommit.Reject(17); }
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "UPDATE account_battle_pass_seasons SET total_experience=@xp,revision=@next WHERE account=@account AND season_key=@season AND revision=@previous";
        GuildBind(command, "@account", owner.Account); GuildBind(command, "@season", policy.SeasonKey);
        GuildBind(command, "@xp", experience); GuildBind(command, "@next", revision);
        GuildBind(command, "@previous", current.Season.Revision);
        if (command.ExecuteNonQuery() != 1) return BattlePassMissionCommit.Reject();
        command.CommandText = """
            INSERT INTO account_battle_pass_mission_claims
              (account,season_key,category,period_key,mission_id,experience,claimed_at,resulting_season_revision)
            VALUES(@account,@season,@category,@period,@mission,@earned,@at,@next)
            """;
        GuildBind(command, "@category", slot.Instance.Key.Category);
        GuildBind(command, "@period", slot.Instance.Key.Period);
        GuildBind(command, "@mission", slot.Instance.Key.Id);
        GuildBind(command, "@earned", slot.Instance.Experience);
        GuildBind(command, "@at", now.ToUnixTimeSeconds());
        command.ExecuteNonQuery();
        ApplyBattlePassMissionCompletion(db, tx, owner.Account, current, slot.Instance.Key.Category);
        var committed = ReadBattlePassMissionState(db, tx, owner.Account, policy, now);
        commit = true;
        return new BattlePassMissionCommit(true, 0, committed);
    }

    BattlePassMissionState ReadBattlePassMissionState(DbConnection db, DbTransaction tx, string account,
        BattlePassMissionPolicy policy, DateTimeOffset now)
    {
        var season = ReadBattlePassState(db, tx, account, policy.SeasonKey);
        var active = ActiveBattlePassMissions(db, tx, policy, now);
        if (active.IsEmpty) return new(season, []);
        var counts = new Dictionary<BattlePassMissionKey, long>();
        var claims = new HashSet<BattlePassMissionKey>();
        using var command = db.CreateCommand(); command.Transaction = tx;
        DirectoryBind(command, "@account", DirectoryText(db, account)); DirectoryBind(command, "@season", policy.SeasonKey);
        DirectoryBind(command, "@daily", active[0].Key.Period); DirectoryBind(command, "@weekly", active[4].Key.Period);
        DirectoryBind(command, "@whole", active[8].Key.Period);
        const string where = " WHERE account=@account AND season_key=@season AND ((category=0 AND period_key=@daily) OR (category=1 AND period_key=@weekly) OR (category=2 AND period_key=@whole))";
        command.CommandText = "SELECT category,period_key,mission_id,current_count FROM account_battle_pass_mission_progress" + where;
        using (var reader = command.ExecuteReader())
            while (reader.Read()) counts.Add(new(checked((byte)reader.GetInt32(0)), reader.GetInt64(1), reader.GetInt32(2)), reader.GetInt64(3));
        command.CommandText = "SELECT category,period_key,mission_id FROM account_battle_pass_mission_claims" + where;
        using (var reader = command.ExecuteReader())
            while (reader.Read()) claims.Add(new(checked((byte)reader.GetInt32(0)), reader.GetInt64(1), reader.GetInt32(2)));
        bool terminal = policy.Catalog.LevelAtTotalExperience(checked((ulong)season.TotalExperience)) >= 80;
        return new(season, active.Select(instance =>
        {
            long count = counts.GetValueOrDefault(instance.Key);
            bool completed = claims.Contains(instance.Key);
            return new BattlePassMissionSlot(instance, count, completed,
                !terminal && !completed && count >= instance.Definition.RequiredCount && (!instance.Premium || season.PassType == 1));
        }).ToImmutableArray());
    }

    // 此helper仅由真实远征原事务调用，绝不开第二连接，不作为客户端自由source/经验接口。
    void ApplyBattlePassExpeditionStart(DbConnection db, DbTransaction tx, string account, Guid runId, long started)
    {
        if (battlePassMissionPolicy is not { } policy || runId == Guid.Empty || started < 0) return;
        var at = DateTimeOffset.FromUnixTimeSeconds(started);
        if (ActiveBattlePassMissions(db, tx, policy, at).IsEmpty) return;
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@account", account); GuildBind(command, "@season", policy.SeasonKey);
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_battle_pass_seasons(account,season_key) VALUES(@account,@season) ON CONFLICT(account,season_key) DO NOTHING" : "INSERT INTO account_battle_pass_seasons(account,season_key) SELECT @account,@season WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season)");
        command.ExecuteNonQuery();
        var before = ReadBattlePassMissionState(db, tx, account, policy, at);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at)
            VALUES(@account,'adventure_expedition_start',@source,@season,@at)
            ON CONFLICT(account,source_kind,source_id) DO NOTHING
            """ : "INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at) SELECT @account,'adventure_expedition_start',@source,@season,@at WHERE NOT EXISTS(SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind='adventure_expedition_start' AND source_id=@source)");
        GuildBind(command, "@source", runId.ToString("N")); GuildBind(command, "@at", started);
        if (command.ExecuteNonQuery() != 1) return;
        int changed = 0;
        foreach (var slot in before.Slots.Where(row => BattlePassMissionPolicy.IsExpeditionStart(row.Instance.Definition) &&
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
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("远征任务进度在同事务内变化");
            changed++;
        }
        if (changed == 0) return;
        long revision = checked(before.Season.Revision + 1);
        command.CommandText = "UPDATE account_battle_pass_seasons SET revision=@next WHERE account=@account AND season_key=@season AND revision=@before";
        GuildBind(command, "@next", revision); GuildBind(command, "@before", before.Season.Revision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("远征任务赛季版本在同事务内变化");
    }
}
