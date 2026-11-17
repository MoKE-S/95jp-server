using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Events;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using static DfoServer.SocialPvpStorageTests;

namespace DfoServer;

internal static class EntryActivityStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);
    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "entry-activity-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Entry fixture required");
                if (fixture.Purpose != "isolated-r95-entry-activity-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal))
                    throw new InvalidDataException("Explicit isolated entry fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            Contract(storage, new CharacterRepository(control));
            if (config is null)
            {
                DungeonEntryCostTests.RunCore(); DailyAttendanceTests.RunCore(); WeeklyAttendanceTests.RunCore();
                FatigueDailyResetTests.RunCore(); FatigueBatteryTests.RunCore(); FatigueAccelerationTests.RunCore();
                FatigueConsumableTests.RunCore(); ImperialArenaTests.Run();
            }
            else
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(query.ExecuteScalar()) == 0, "Maria入场/活动参与者没有暗写SQLite角色库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "entry_activity_storage_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository)
    {
        string prefix = "e" + Guid.NewGuid().ToString("N")[..7]; var now = DateTimeOffset.UtcNow;
        var owners = new AccountOwners(); var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000);
        auth.Create(prefix + "a", "entry-password"); auth.Create(prefix + "b", "entry-password");
        using var a = owners.Acquire(prefix + "a", () => { }); using var b = owners.Acquire(prefix + "b", () => { });
        T Write<T>(AccountOwners.Lease owner, Work<T> work) => owner.Execute(() =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "EntryActivity.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
        T Read<T>(Func<DbConnection, DbTransaction, T> read)
        { using var db = storage.Open(); using var tx = AccountDatabase.ReadSnapshot(db); return read(db, tx); }
        void Sql(string sql, params (string Name, object Value)[] values) => Write(a, (DbConnection db, DbTransaction tx, out bool commit) =>
        { using var query = db.CreateCommand(); query.Transaction = tx; query.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(query, name, value is string text ? storage.AccountValue(text) : value); query.ExecuteNonQuery(); commit = true; return true; });
        Character Create(AccountOwners.Lease owner, string name) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) =>
        { commit = true; return repository.CreateInTransaction(db, tx, owner, new(name, new(38, 1, 450, 234), null) { DungeonState = CharacterDungeonState.NewOrdinary,
            Inventory = new([new(0, new(InventoryListType.Main, 65), new(1002, ItemKind.Consumable, 1))]) { Gold = 1000 } }); });
        var first = Create(a, prefix + "A"); var second = Create(b, prefix + "B");
        Character Load(AccountOwners.Lease owner, ushort id) => Read((db, tx) => CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, tx, owner.Account).Single(row => row.Id == id), tx));
        var period = DungeonIncountPolicy.Period(now); var row = new DungeonIncountRow(0, [3], 1, false, 2); var instance = Guid.NewGuid();
        PartyDungeonReservation Reserve(AccountOwners.Lease owner, Character role) => new(owner, role, 20,
            new(new(role.Inventory, role.Inventory with { Gold = role.Inventory.Gold - 10 }, "entry_activity_payment"), 8,
                new(role.Id, 0, role.DungeonState!.LastAttempt + 1, instance, 1), 1) { DungeonId = 9001 },
            new(3, period, row, [new(3, period.Day, 1, true)], true));
        var reservations = new[] { Reserve(a, first), Reserve(b, second) };
        DungeonIncountUsage Usage(AccountOwners.Lease owner, ushort id) => Read((db, tx) => repository.LoadDungeonIncountInTransaction(db, tx, owner, id, 3, period));
        PartyDungeonEntryCommit[] Enter() => AccountOwners.Lease.ExecuteGroup(reservations.Select(r => (r.Owner, r.Expected.Id)).ToArray(), () =>
        {
            using var db = storage.Open(); using var write = storage.BeginWrite(db, "EntryActivity.Group");
            var result = repository.CommitPartyDungeonEntryInTransaction(db, write.Transaction, reservations, out var fatigue);
            TestCheck.That(fatigue.All(value => value is { Committed: false }), "SQL候选未提交时临时疲劳尚未发布");
            write.Transaction.Commit();
            for (int i = 0; i < reservations.Length; i++) CharacterRepository.InstallEntryFatigue(reservations[i].Owner, reservations[i].Charge, fatigue[i]);
            TestCheck.That(fatigue.All(value => value is { Committed: true }), "确认COMMIT后按原身份安装临时疲劳");
            return result;
        });
        Fault(storage, "character_dungeon_state", "UPDATE", true, b.Account);
        try { RejectDb(() => Enter(), "第二成员尝试号预留失败回滚全组费用/疲劳/次数"); }
        finally { Fault(storage, "character_dungeon_state", "UPDATE", false); }
        TestCheck.That(Load(a, first.Id).Inventory.Gold == 1000 && Load(b, second.Id).Fatigue!.Remaining == second.Fatigue!.Remaining && Usage(a, first.Id) == default,
            "成员晚失败不留第一人的扣费或次数");
        var entered = Enter();
        TestCheck.That(entered.All(value => value.Character.Inventory.Gold == 990 && value.Character.Fatigue!.Remaining == 148 && value.Character.DungeonState!.LastAttempt == 1) &&
            Usage(a, first.Id).DailyUsed == 1 && Usage(b, second.Id).DailyUsed == 1, "合法组队入场全员一次扣费并预留同一实例尝试");
        Reject<InvalidOperationException>(() => Enter(), "旧角色/尝试号不重复扣费");
        var exits = entered.Select((value, i) => new PartyDungeonExitReservation(i == 0 ? a : b, value.Character, value.Character.Position with { X = 500 }, null)).ToArray();
        Character[] Exit() => AccountOwners.Lease.ExecuteGroup(exits.Select(r => (r.Owner, r.Expected.Id)).ToArray(), () =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "EntryActivity.Exit"); var result = repository.CommitPartyDungeonExitInTransaction(db, write.Transaction, exits); write.Transaction.Commit(); return result; });
        Fault(storage, "characters", "UPDATE", true, b.Account);
        try { RejectDb(() => Exit(), "第二成员退场失败回滚第一成员位置和版本"); }
        finally { Fault(storage, "characters", "UPDATE", false); }
        TestCheck.That(Load(a, first.Id).Position.X == first.Position.X && Load(b, second.Id).Position.X == second.Position.X, "失败退场保留全组原位置");
        var returned = Exit(); first = returned[0]; second = returned[1];
        TestCheck.That(returned.All(value => value.Position.X == 500), "同组恢复后退场一次成功");
        Reject<InvalidOperationException>(() => Exit(), "旧退场角色版本不能覆盖新状态");

        var source = first.Inventory.Find(new(InventoryListType.Main, 65))!;
        var deleted = InventoryDeleteService.Plan(first.Inventory, source.Position, source.Core.ItemId, 1).Plan!;
        var ticket = new DungeonIncountTicketPlan(first, source, new(first.Inventory, deleted.After, "action_consumable_source", new(first)), row, period,
            DungeonIncountCatalog.DefaultWeeklyResetDay) { AccountQuotas = [new(3, period.Day, -1, 1)] };
        DungeonIncountCommit Ticket() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitDungeonIncountTicketInTransaction(db, tx, out commit, a, ticket, now));
        Fault(storage, "account_dungeon_incount_extra", "INSERT", true);
        try { RejectDb(() => Ticket(), "追加券账号额度失败回滚源券和角色额外次数"); }
        finally { Fault(storage, "account_dungeon_incount_extra", "INSERT", false); }
        TestCheck.That(Load(a, first.Id).Inventory.Find(source.Position) is not null && Usage(a, first.Id).DailyExtra == 0, "追加券失败保留原UID与额度");
        var used = Ticket(); first = used.Character;
        TestCheck.That(used.Usage is { DailyUsed: 1, WeeklyUsed: 1, DailyExtra: 1, WeeklyExtra: 1 } && first.Inventory.Find(source.Position) is null &&
            Read((db, tx) => repository.LoadAccountDungeonIncountExtraInTransaction(db, tx, a, 3, period.Day)) == 1, "扣一券同时增加角色日周与账号额外额度");
        Reject<InvalidOperationException>(() => Ticket(), "已消费追加券的旧计划不得再次加次");
        var charged = Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitDungeonIncountEntryInTransaction(db, tx, out commit, a, first, 3, period, row, null,
            [new(3, period.Day, 1, true)], true, true));
        TestCheck.That(charged?.Usage.DailyUsed == 2, "追加额度可由原入场次数事务实际消费");
        TestCheck.That(Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitDungeonIncountEntryInTransaction(db, tx, out commit, a, first, 3, period, row, null,
            [new(3, period.Day, 1, true)], true, true)) is null, "次数再次用尽走普通拒绝，不扣其它费用");
        Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ResetDungeonEntriesInTransaction(db, tx, out commit, a));
        TestCheck.That(Usage(a, first.Id) is { DailyUsed: 0, WeeklyUsed: 0, DailyExtra: 1, WeeklyExtra: 1 }, "账号入场刷新清已用但不没收购买额度");

        var events = new ServerEventRepository(storage); var weeklyBefore = events.Read(ServerEventService.WeeklyAttendanceId);
        if (!weeklyBefore.IsActive(now)) events.Save(weeklyBefore, weeklyBefore with { OverrideActive = true });
        var catalog = WeeklyAttendanceTests.Catalog();
        var season = Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ActivateWeeklyAttendanceInTransaction(db, tx, out commit, a, first, now, catalog));
        TestCheck.That(season == Write(b, (DbConnection db, DbTransaction tx, out bool commit) => repository.ActivateWeeklyAttendanceInTransaction(db, tx, out commit, b, second, now, catalog)), "不同账号激活读取同一冻结签到赛季");
        var at = season.Week(now) >= 0 ? now : DateTimeOffset.FromUnixTimeSeconds(season.ActivatedAt).AddSeconds(1);
        var weeklyState = WeeklyAttendanceState.Parse(null, catalog); weeklyState.Clears[season.Week(at)] = catalog.RequiredClears;
        Sql("INSERT INTO account_weekly_attendance(account,season_start,state) VALUES(@account,@start,@state)", ("@account", a.Account), ("@start", season.StartsAt), ("@state", weeklyState.Serialize()));
        ImmutableArray<InventoryItem> attachments = [new(0, new(InventoryListType.Main, 121), new(50001, ItemKind.Material, 1))];
        WeeklyAttendanceCommit Weekly() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitWeeklyAttendanceInTransaction(db, tx, out commit, a, first, season, at, catalog, true, false, [attachments]));
        Fault(storage, "account_weekly_attendance", "UPDATE", true);
        try { RejectDb(() => Weekly(), "签到邮件创建后账本失败整笔回滚"); }
        finally { Fault(storage, "account_weekly_attendance", "UPDATE", false); }
        TestCheck.That(Read((db, tx) => repository.ReadWeeklyAttendanceInTransaction(db, tx, a, season, catalog)).Signed == 0, "签到晚失败未留下领取位");
        var signed = Weekly();
        TestCheck.That(signed.MailIds.Length == 1 && signed.Snapshot.Total == 1 && Weekly().MailIds.IsEmpty, "完整签到邮件与领取一次提交，重放不重复投递");

        var dailyBefore = events.Read(ServerEventService.DailyAttendanceId);
        if (!dailyBefore.IsActive(now)) events.Save(dailyBefore, dailyBefore with { OverrideActive = true });
        var day = PcRoomTimePointDay.At(now);
        DailyAttendanceSnapshot DailyRead() => Read((db, tx) => repository.ReadDailyAttendanceInTransaction(db, tx, a, day));
        DailyAttendancePlan DailyPlan(bool reward)
        {
            var before = DailyRead(); var item = reward ? DailyAttendanceTests.Catalog.Daily[before.Total] : null;
            return new(before, DailyAttendanceTests.Catalog, events.Read(ServerEventService.DailyAttendanceId).Revision, now, item,
                item is null ? [] : [new(0, new(InventoryListType.Main, 121), new(item.ItemId, ItemKind.Material, item.Count))]);
        }
        var firstDailyPlan = DailyPlan(false);
        Write(a, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return CharacterRepository.ApplyDailyAttendance(db, tx, a.Account, first, firstDailyPlan, false); });
        var dailyPlan = DailyPlan(true);
        DailyAttendanceCommit Daily() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return CharacterRepository.ApplyDailyAttendance(db, tx, a.Account, first, dailyPlan, false); });
        Fault(storage, "account_daily_attendance_claims", "INSERT", true);
        try { RejectDb(() => Daily(), "日签到邮件末段领取失败回滚通关数/邮件/事实"); }
        finally { Fault(storage, "account_daily_attendance_claims", "INSERT", false); }
        TestCheck.That(DailyRead() is { Clears: 1, Total: 0 }, "日签到晚失败保留一次原通关");
        var daily = Daily();
        TestCheck.That(daily.MailId > 0 && DailyRead() is { Clears: 2, Total: 1 }, "第二次通关与完整日奖励邮件共同提交");
        Reject<InvalidOperationException>(() => Daily(), "旧日签到通关准备不得再次发奖");
        var noMore = DailyPlan(false);
        TestCheck.That(Write(a, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return CharacterRepository.ApplyDailyAttendance(db, tx, a.Account, first, noMore, false); }).MailId == 0,
            "当日完成后的新通关检查零变化，不重复发奖");

        // 公共演练schema还保留冻结源；首次创建分支在原事务回滚中验证，不覆写其全服season。
        using (var db = storage.Open())
        using (var write = storage.BeginWrite(db, "EntryActivity.WeeklyCreationRollback"))
        {
            using var clear = db.CreateCommand(); clear.Transaction = write.Transaction; clear.CommandText = "DELETE FROM weekly_attendance_season"; clear.ExecuteNonQuery();
            var created = repository.ActivateWeeklyAttendanceInTransaction(db, write.Transaction, out bool commit, a, first, now, catalog);
            var replay = repository.ActivateWeeklyAttendanceInTransaction(db, write.Transaction, out bool again, b, second, now, catalog);
            TestCheck.That(commit && !again && created == replay, "新签到singleton真实SQL创建后同事务防重");
            write.Transaction.Rollback();
        }
        TestCheck.That(Read((db, tx) => repository.ReadWeeklyAttendanceSeasonInTransaction(db, tx)) == season, "创建分支回滚恢复原冻结赛季");
    }
}
