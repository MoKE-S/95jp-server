using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.OnlineEvents;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IWeeklyAttendanceStore
{
    WeeklyAttendanceCatalog? weeklyAttendanceCatalog;
    TimeProvider weeklyAttendanceClock = TimeProvider.System;
    public WeeklyAttendanceSeason? ReadWeeklyAttendanceSeason()
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);

        var participantResult = ReadWeeklyAttendanceSeasonInTransaction(db, tx);
        return participantResult;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal WeeklyAttendanceSeason? ReadWeeklyAttendanceSeasonInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx)
    {
        return ReadWeeklyAttendanceSeason(db, tx);
    }
    internal void ConfigureWeeklyAttendance(WeeklyAttendanceCatalog catalog, TimeProvider? clock = null)
    {
        weeklyAttendanceCatalog = catalog;
        weeklyAttendanceClock = clock ?? TimeProvider.System;
    }
    public WeeklyAttendanceSeason ActivateWeeklyAttendance(AccountOwners.Lease owner, Character expected,
        DateTimeOffset now, WeeklyAttendanceCatalog catalog) => owner.Execute(() =>
    {
        using var db = database.Open();
        using (var read = AccountDatabase.ReadSnapshot(db))
        {
            RequireWeeklyAttendanceCharacter(db, read, owner, expected);
            if (ReadWeeklyAttendanceSeason(db, read) is { } existing)
            {
                if (existing.Weeks != catalog.Weeks) throw new InvalidDataException("周签到目录周期与已冻结赛季不符");
                return existing;
            }
            RequireWeeklyAttendanceEnabled(db, read, now);
        }
        using var write = database.BeginWrite(db, "WeeklyAttendance.Activate");
        using var tx = write.Transaction;
        var result = ActivateWeeklyAttendanceInTransaction(db, tx, out bool commit, owner, expected, now, catalog);
        if (commit) tx.Commit();
        return result;
    });

    internal WeeklyAttendanceSeason ActivateWeeklyAttendanceInTransaction(DbConnection db, DbTransaction tx,
        out bool commit, AccountOwners.Lease owner, Character expected, DateTimeOffset now, WeeklyAttendanceCatalog catalog)
    {
        RequireWeeklyAttendanceCharacter(db, tx, owner, expected);
        return EnsureWeeklyAttendanceSeason(db, tx, now, catalog, out commit);
    }

    static WeeklyAttendanceSeason EnsureWeeklyAttendanceSeason(DbConnection db, DbTransaction tx,
        DateTimeOffset now, WeeklyAttendanceCatalog catalog, out bool created)
    {
        created = false;
        if (ReadWeeklyAttendanceSeason(db, tx) is { } existing)
        {
            if (existing.Weeks != catalog.Weeks) throw new InvalidDataException("周签到目录周期与已冻结赛季不符");
            return existing;
        }
        RequireWeeklyAttendanceEnabled(db, tx, now);
        if (db is not SqliteConnection)
        {
            // 首次建全服singleton才取元数据身份锁；普通读取/领奖不取此锁。
            using var identity = db.CreateCommand(); identity.Transaction = tx;
            identity.CommandText = "SELECT id FROM __r95_account_schema WHERE id=1 FOR UPDATE";
            if (identity.ExecuteScalar() is null) throw new InvalidDataException("周签到冻结缺少已验证schema身份");
            if (ReadWeeklyAttendanceSeason(db, tx, locking: true) is { } frozen)
            {
                if (frozen.Weeks != catalog.Weeks) throw new InvalidDataException("周签到目录周期与已冻结赛季不符");
                return frozen;
            }
        }
        var season = WeeklyAttendanceSeason.Create(now, catalog.Weeks);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO weekly_attendance_season(id,starts_at,ends_at,activated_at,weeks) VALUES(1,@start,@end,@at,@weeks)";
        DirectoryBind(command, "@start", season.StartsAt); DirectoryBind(command, "@end", season.EndsAt);
        DirectoryBind(command, "@at", season.ActivatedAt); DirectoryBind(command, "@weeks", season.Weeks);
        command.ExecuteNonQuery(); created = true;
        return season;
    }

    public WeeklyAttendanceState ReadWeeklyAttendance(AccountOwners.Lease owner, WeeklyAttendanceSeason season,
        WeeklyAttendanceCatalog catalog) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);

        var participantResult = ReadWeeklyAttendanceInTransaction(db, tx, owner, season, catalog);
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal WeeklyAttendanceState ReadWeeklyAttendanceInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, WeeklyAttendanceSeason season, WeeklyAttendanceCatalog catalog)
    {
        return ReadWeeklyAttendanceState(db, tx, owner.Account, season, catalog);
    }

    public WeeklyAttendanceCommit CommitWeeklyAttendance(AccountOwners.Lease owner, Character expected,
        WeeklyAttendanceSeason season, DateTimeOffset now, WeeklyAttendanceCatalog catalog, bool claim, bool bonus,
        IReadOnlyList<ImmutableArray<InventoryItem>> attachments) => owner.Execute<WeeklyAttendanceCommit>(() =>
    {
        using var db = database.Open();
        using (var tx = AccountDatabase.ReadSnapshot(db))
        {
            RequireWeeklyAttendanceCharacter(db, tx, owner, expected);
            RequireWeeklyAttendanceEnabled(db, tx, now);
            if (ReadWeeklyAttendanceSeason(db, tx) != season) throw new InvalidOperationException("周签到赛季已变化");
            var state = ReadWeeklyAttendanceState(db, tx, owner.Account, season, catalog);
            bool signed = claim && state.Snapshot(catalog, season.Week(now)).CanSign;
            var rewards = state.Claim(catalog, season, now, claim, bonus);
            if (rewards.IsEmpty) return new(state.Snapshot(catalog, season.Week(now)), []);
            if (rewards.Length != attachments.Count) throw new WeeklyAttendanceRejectedException("周签到领奖计划已变化");
            for (int i = 0; i < rewards.Length; i++)
                if (attachments[i].IsDefaultOrEmpty || attachments[i].Length > 10 ||
                    attachments[i].Any(item => item.Uid != 0 || item.Core.ItemId != rewards[i].ItemId || item.Core.Count <= 0) ||
                    attachments[i].Sum(item => (long)item.Core.Count) != rewards[i].Count)
                    throw new InvalidDataException("周签到邮件附件与目录不符");
        }
        using var write = database.BeginWrite(db, "WeeklyAttendance.Claim");
        using var transaction = write.Transaction;
        var result = CommitWeeklyAttendanceInTransaction(db, transaction, out bool commit, owner, expected, season, now, catalog, claim, bonus, attachments);
        if (commit) transaction.Commit();
        return result;
    });

    internal WeeklyAttendanceCommit CommitWeeklyAttendanceInTransaction(DbConnection db, DbTransaction tx, out bool commit,
        AccountOwners.Lease owner, Character expected, WeeklyAttendanceSeason season, DateTimeOffset now, WeeklyAttendanceCatalog catalog,
        bool claim, bool bonus, IReadOnlyList<ImmutableArray<InventoryItem>> attachments)
    {
        commit = false;
            RequireWeeklyAttendanceCharacter(db, tx, owner, expected);
            RequireWeeklyAttendanceEnabled(db, tx, now);
            if (ReadWeeklyAttendanceSeason(db, tx) != season) throw new InvalidOperationException("周签到赛季已变化");
            var state = ReadWeeklyAttendanceState(db, tx, owner.Account, season, catalog);
            bool signed = claim && state.Snapshot(catalog, season.Week(now)).CanSign;
            var rewards = state.Claim(catalog, season, now, claim, bonus);
            if (rewards.IsEmpty) return new(state.Snapshot(catalog, season.Week(now)), []);
            if (rewards.Length != attachments.Count) throw new WeeklyAttendanceRejectedException("周签到领奖计划已变化");
            for (int i = 0; i < rewards.Length; i++)
                if (attachments[i].IsDefaultOrEmpty || attachments[i].Length > 10 ||
                    attachments[i].Any(item => item.Uid != 0 || item.Core.ItemId != rewards[i].ItemId || item.Core.Count <= 0) ||
                    attachments[i].Sum(item => (long)item.Core.Count) != rewards[i].Count)
                    throw new InvalidDataException("周签到邮件附件与目录不符");
            var mails = ImmutableArray.CreateBuilder<uint>();
            foreach (var (reward, index) in rewards.Select((reward, index) => (reward, index)))
            {
                string key = $"weekly2208:{season.StartsAt}:{expected.Id}:{(signed && index == 0 ? "sign" : "bonus")}:{reward.Threshold}";
                var delivery = new MailboxDelivery(key,
                    new(expected.Id, owner.Account, expected.Name, expected.Job, expected.GrowType, expected.Level),
                    "每周签到奖励", "推荐地下城签到奖励已发放，请查收附件。", 0, attachments[index], now.ToUnixTimeSeconds());
                var (error, mail) = DeliverMailInTransaction(db, tx, delivery);
                if (error != MailboxError.None) throw new InvalidOperationException("周签到邮件投递失败: " + error);
                mails.Add(mail);
            }
            SaveWeeklyAttendanceState(db, tx, owner.Account, season, state);
        commit = true;
            return new(state.Snapshot(catalog, season.Week(now)), mails.ToImmutable());
    }

    // 只在原通关回执事务的新提交分支调用；重放、经验和周账本共用原提交边界。
    void RecordWeeklyAttendanceClear(DbConnection db, DbTransaction tx, AccountOwners.Lease owner)
    {
        if (weeklyAttendanceCatalog is not { } catalog) return;
        var now = weeklyAttendanceClock.GetUtcNow();
        if (!ServerEventRepository.Read(db, tx, ServerEventService.WeeklyAttendanceId).IsActive(now)) return;
        var season = EnsureWeeklyAttendanceSeason(db, tx, now, catalog, out _);
        if (season.Weeks != catalog.Weeks) throw new InvalidDataException("周签到已冻结周期与目录不符");
        int week = season.Week(now);
        if (week < 0) return;
        var state = ReadWeeklyAttendanceState(db, tx, owner.Account, season, catalog);
        if (now.ToUnixTimeSeconds() < state.LastObserved || state.Clears[week] >= catalog.MaximumClears) return;
        state.Clears[week]++;
        state.LastObserved = now.ToUnixTimeSeconds();
        SaveWeeklyAttendanceState(db, tx, owner.Account, season, state);
    }

    static void RequireWeeklyAttendanceCharacter(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, Character expected)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = db is SqliteConnection ? "SELECT revision FROM characters WHERE id=@id AND account=@account AND name=@name" :
            "SELECT revision FROM characters WHERE id=@id AND account=@account AND __r95_name_key=" + CharacterDirectorySchema.NameKey("@name");
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@name", expected.Name);
        if (command.ExecuteScalar() is not long revision || revision != expected.Revision)
            throw new InvalidOperationException("周签到角色快照已失效");
    }
    static void RequireWeeklyAttendanceEnabled(DbConnection db, DbTransaction tx, DateTimeOffset now)
    {
        if (!ServerEventRepository.Read(db, tx, ServerEventService.WeeklyAttendanceId).IsActive(now))
            throw new WeeklyAttendanceRejectedException("周签到活动已关闭");
    }
    static WeeklyAttendanceSeason? ReadWeeklyAttendanceSeason(DbConnection db, DbTransaction tx, bool locking = false)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT starts_at,ends_at,activated_at,weeks FROM weekly_attendance_season WHERE id=1" + (locking && db is not SqliteConnection ? " FOR UPDATE" : "");
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3)) : null;
    }
    static WeeklyAttendanceState ReadWeeklyAttendanceState(DbConnection db, DbTransaction tx, string account,
        WeeklyAttendanceSeason season, WeeklyAttendanceCatalog catalog)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT state FROM account_weekly_attendance WHERE account=@account AND season_start=@start";
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@start", season.StartsAt);
        var state = WeeklyAttendanceState.Parse(DirectoryScalarText(command.ExecuteScalar()), catalog);
        if (state.LastObserved != 0 && (state.LastObserved < season.ActivatedAt || state.LastObserved >= season.EndsAt))
            throw new InvalidDataException("周签到账本时间超出赛季");
        return state;
    }
    static void SaveWeeklyAttendanceState(DbConnection db, DbTransaction tx, string account,
        WeeklyAttendanceSeason season, WeeklyAttendanceState state)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_weekly_attendance(account,season_start,state) VALUES(@account,@start,@state)
            ON CONFLICT(account,season_start) DO UPDATE SET state=excluded.state
            """ : "UPDATE account_weekly_attendance SET state=@state WHERE account=@account AND season_start=@start; INSERT INTO account_weekly_attendance(account,season_start,state) SELECT @account,@start,@state WHERE NOT EXISTS(SELECT 1 FROM account_weekly_attendance WHERE account=@account AND season_start=@start)");
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@start", season.StartsAt);
        DirectoryBind(command, "@state", state.Serialize());
        command.ExecuteNonQuery();
    }
}
