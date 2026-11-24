using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Settings;
using DfoServer.GameWorld.Adventure;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class PeripheralStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);
    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count; string root = Path.Combine(Path.GetTempPath(), "peripheral-storage-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Peripheral fixture required");
                if (fixture.Purpose != "isolated-r95-peripheral-storage-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal)) throw new InvalidDataException("Explicit isolated peripheral fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            Contract(storage, new CharacterRepository(control, adventureCatalog: AdventureCoreTests.SyntheticCatalog()));
            if (config is null)
            {
                ClientSettingsStoreTests.Run(); ServerEventTests.RunCore(); AdventureCoreTests.RunCore(); AdventureNameTests.RunCore();
                AdventureWeeklyTests.RunCore(); AdventureRepresentativeTests.RunCore(); AdventureShopTests.RunCore(); AdventureExpeditionTests.RunCore(); AdventureGmTests.RunCore();
            }
            else
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var command = db.CreateCommand(); command.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(command.ExecuteScalar()) == 0, "显式Maria外围仓储与冒险团不暗写SQLite");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "peripheral_storage_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository)
    {
        string prefix = "p" + Guid.NewGuid().ToString("N")[..7]; var now = DateTimeOffset.UtcNow;
        var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000); var owners = new AccountOwners();
        auth.Create(prefix + "a", "peripheral-password"); auth.Create(prefix + "b", "peripheral-password");
        using var owner = owners.Acquire(prefix + "a", () => { }); using var other = owners.Acquire(prefix + "b", () => { });
        T Write<T>(AccountOwners.Lease lease, Work<T> work) => lease.Execute(() =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "PeripheralStorage.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
        T Query<T>(Func<DbConnection, DbTransaction, T> read)
        { using var db = storage.Open(); using var tx = AccountDatabase.ReadSnapshot(db); return read(db, tx); }
        var room = new Location(1, 0, 10, 20);
        var first = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return repository.CreateInTransaction(db, tx, owner, new(prefix + "A", room, room) { Level = 95, Job = 0, GrowType = 33 }); });
        var second = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return repository.CreateInTransaction(db, tx, owner, new(prefix + "B", room, room)); });
        var foreign = Write(other, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return repository.CreateInTransaction(db, tx, other, new(prefix + "C", room, room)); });
        var settings = new ClientSettingsRepository(storage);
        TestCheck.That(settings.Load(owner, first.Id).IsDefault && settings.Load(other, foreign.Id).IsDefault, "首次设置为原缺失值，不创建默认行");
        ImmutableArray<byte> game = [.. Enumerable.Repeat((byte)7, ClientSettingsService.GameOptionLength)], characterGame = [.. Enumerable.Repeat((byte)8, ClientSettingsService.GameOptionLength)];
        TestCheck.That(settings.SaveGameOptions(owner, game, first.Id, characterGame) && !settings.SaveGameOptions(owner, game, first.Id, characterGame), "账号/角色设置原子保存，重复为零变化");
        var saved = settings.Load(owner, first.Id);
        TestCheck.That(saved.GameOptions.SequenceEqual(game) && saved.CharacterGameOptions.SequenceEqual(characterGame) && settings.Load(owner, second.Id).GameOptions.SequenceEqual(game) && settings.Load(other, foreign.Id).IsDefault, "完整BLOB、角色独立层与账号隔离保持");
        Reject<InvalidDataException>(() => settings.SaveGameOptions(owner, game, foreign.Id), "跨账号设置写拒绝");
        var changed = game.SetItem(0, 9); var changedCharacter = characterGame.SetItem(0, 10);
        Fault(storage, "character_game_settings", "UPDATE", true);
        try { RejectDb(() => settings.SaveGameOptions(owner, changed, first.Id, changedCharacter), "角色设置末段失败回滚前面的账号设置"); } finally { Fault(storage, "character_game_settings", "UPDATE", false); }
        TestCheck.That(settings.Load(owner, first.Id).GameOptions.SequenceEqual(game) && settings.SaveGameOptions(owner, changed, first.Id, changedCharacter), "设置失败后保留原值且可再次提交");
        ImmutableArray<byte> character = [.. new byte[ClientSettingsService.CharacterOptionLength]], quick = [.. new byte[ClientSettingsService.QuickChatLength]], recent = [.. new byte[ClientSettingsService.RecentEmoticonLength]];
        TestCheck.That(settings.SaveCharacterOptions(owner, first.Id, character) && !settings.SaveCharacterOptions(owner, first.Id, character), "角色选项完整保存并复用零变化路径");
        TestCheck.That(settings.SaveHotkeys(owner, first.Id, 0, [73, 48, 49, 9, 55, 55, 10]) && settings.SaveQuickChat(owner, 1, quick) && settings.SaveRecentEmoticons(owner, recent), "键位、快捷聊天与最近表情真实写入");
        ImmutableArray<ChatEmoticonMacro> macros = [new(1, [104, 105])];
        TestCheck.That(settings.SaveChatEmoticons(owner, macros) && !settings.SaveChatEmoticons(owner, macros), "表情宏整批保存与二进制重复判定");
        Fault(storage, "account_chat_emoticons", "INSERT", true);
        try { RejectDb(() => settings.SaveChatEmoticons(owner, [new(1, [120]), new(2, [121])]), "宏末项失败回滚前面的更新"); } finally { Fault(storage, "account_chat_emoticons", "INSERT", false); }
        TestCheck.That(settings.Load(owner, first.Id).ChatEmoticons is [{ Id: 1, Text.Length: 2 }], "宏晚失败没有半批配置");
        TestCheck.That(settings.SaveSeenNotice(owner, 7) && !settings.SaveSeenNotice(owner, 7) && settings.Load(owner, second.Id).SeenNotices.SequenceEqual(new byte[] { 7 }), "已看通告保持账号防重");
        ImmutableArray<byte> notify = [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        TestCheck.That(settings.SaveQuestNotify(owner, first.Id, notify) && settings.SaveNpcBookmarks(owner, first.Id, [1, 0, 0, 0]) && settings.SaveEmotion(owner, first.Id, 3) && settings.SaveCloneTitle(owner, first.Id, 123) == true, "提示/收藏/心情/称号沿原角色资格提交");
        TestCheck.That(settings.SaveCloneTitle(owner, first.Id, 456, 1) is null && !settings.SaveEmotion(owner, first.Id, 3), "期限拒绝与零变化不制造永久失败");

        var events = new ServerEventRepository(storage); var eventBefore = events.Read(312);
        var desired = eventBefore with { StartsAt = now.ToUnixTimeSeconds(), EndsAt = now.AddHours(1).ToUnixTimeSeconds(), OverrideActive = false };
        var eventSaved = events.Save(eventBefore, desired);
        TestCheck.That(eventSaved.Revision == eventBefore.Revision + 1 && events.Save(eventSaved, eventSaved) == eventSaved, "活动CAS保存和零变化保留原语义");
        Reject<InvalidOperationException>(() => events.Save(eventBefore, desired with { OverrideActive = true }), "旧活动版本拒绝覆盖新配置");
        events.ResetDefaults([312]); TestCheck.That(events.Read(312) is { StartsAt: null, EndsAt: null, OverrideActive: true }, "独立活动后端可原子恢复默认活动");

        var catalog = AdventureCoreTests.SyntheticCatalog();
        Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.InitializeAdventureInTransaction(db, tx, out commit, owner, catalog, now));
        Write(other, (DbConnection db, DbTransaction tx, out bool commit) => repository.InitializeAdventureInTransaction(db, tx, out commit, other, catalog, now));
        AdventureSnapshot Adventure(AccountOwners.Lease lease, DateTimeOffset at) => Query((db, tx) => repository.ReadAdventureInTransaction(db, tx, lease, catalog, at));
        var initial = Adventure(owner, now); var otherInitial = Adventure(other, now);
        TestCheck.That(initial.State.LoginStreakDays == 1 && initial.Members.Length == 2, "冒险团初始化保存真实登录日与本账号名册");
        Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.InitializeAdventureInTransaction(db, tx, out commit, owner, catalog, now));
        TestCheck.That(Adventure(owner, now).State.Revision == initial.State.Revision && Query((db, tx) => repository.ReadAdventureWeeklyRosterInTransaction(db, tx, owner, 1)).Length == 2, "同日初始化零变化，周名册读取不加载外账号");
        var period = DfoServer.Game.Dungeons.DungeonIncountPolicy.Period(now, 4);
        void SeedIncount(AccountOwners.Lease lease, ushort id, bool extra) => Write(lease, (DbConnection db, DbTransaction tx, out bool commit) =>
        {
            using var command = db.CreateCommand(); command.Transaction = tx;
            command.CommandText = extra
                ? "INSERT INTO character_dungeon_incount_extra(character_id,account,dungeon,day,daily_extra,week,weekly_extra) VALUES(@id,@account,291100320,@day,1,@week,2)"
                : "INSERT INTO character_dungeon_incount(character_id,account,dungeon,day,daily_used,week,weekly_used) VALUES(@id,@account,291100320,@day,2,@week,4)";
            AccountDatabase.Bind(command, "@id", id);
            AccountDatabase.Bind(command, "@account", storage.AccountValue(lease.Account));
            AccountDatabase.Bind(command, "@day", period.Day);
            AccountDatabase.Bind(command, "@week", period.Week);
            commit = true;
            return command.ExecuteNonQuery();
        });
        SeedIncount(owner, first.Id, false);
        SeedIncount(owner, first.Id, true);
        SeedIncount(other, foreign.Id, false);
        var runtimeRoster = new CharacterRepository(storage).ReadAdventureWeeklyRoster(owner, now, null, null);
        TestCheck.That(runtimeRoster.Select(row => row.Id).SequenceEqual(new uint[] { first.Id, second.Id })
            && runtimeRoster[0].DailyUsedAt(3) == 1 && runtimeRoster[0].UsedAt(3) == 2
            && runtimeRoster[1].DailyUsedAt(3) == 0 && runtimeRoster[1].UsedAt(3) == 0,
            "正式周常名册按账号隔离并扣除对应日周加次数");
        Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.WriteAdventureWeeklyConfigInTransaction(db, tx, out commit, owner, [4, 3, 2, 1, 0]));
        TestCheck.That(Query((db, tx) => repository.ReadAdventureWeeklyConfigInTransaction(db, tx, owner)).SequenceEqual(new byte[] { 4, 3, 2, 1, 0 }), "冒险团5字节配置独立保存");
        var naming = new AdventureNameService(catalog, _ => null); string name = prefix + "Group";
        var namePlan = naming.Prepare(initial, null, name, true, 0, 0, now).Plan!;
        var named = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureNameInTransaction(db, tx, out commit, owner, namePlan, catalog, now));
        TestCheck.That(named.Accepted && Query((db, tx) => repository.ReadAdventureNameInTransaction(db, tx, owner)) == name && Query((db, tx) => repository.AdventureNameExistsInTransaction(db, tx, other, name.ToUpperInvariant())), "冒险团二进制名保存及完整ASCII NOCASE查重");
        var collision = naming.Prepare(otherInitial, null, name.ToUpperInvariant(), true, 0, 0, now).Plan!;
        TestCheck.That(Write(other, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureNameInTransaction(db, tx, out commit, other, collision, catalog, now)) is { Accepted: false, Error: 20 }, "跨账号名称冲突拒绝后仍可选择其它名称");
        var representatives = new AdventureRepresentativeService(catalog); var repPlan = representatives.Prepare(named.Snapshot!, first.Id, 0, 1, first.Id)!;
        AdventureSnapshot Representative() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureRepresentativeInTransaction(db, tx, out commit, owner, repPlan, catalog, now));
        Fault(storage, "account_adventure_representatives", "INSERT", true);
        try { RejectDb(() => Representative(), "代表绑定末段失败回滚账号版本"); } finally { Fault(storage, "account_adventure_representatives", "INSERT", false); }
        TestCheck.That(Adventure(owner, now).State.Revision == named.Snapshot!.State.Revision, "失败代表不留下半个版本");
        var represented = Representative(); TestCheck.That(represented.Representatives(catalog).Single().Id == first.Id, "代表资格与真实UID同事务绑定");
        var expeditionService = new AdventureExpeditionService(catalog, AdventureExpeditionTests.SyntheticCatalog());
        var start = expeditionService.Start(represented, 1, 21600, [(0, 0, 1)], now).Plan! with { ActorId = first.Id };
        var departed = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureExpeditionInTransaction(db, tx, out commit, owner, start, catalog, now));
        TestCheck.That(departed.State.Expeditions.Single().Members.Single() == first.Id, "远征冻结真实成员、属性和来源");
        var finish = expeditionService.Finish(departed, 1, true, now.AddHours(6)).Plan! with { ActorId = first.Id };
        Fault(storage, "account_adventure_receipts", "INSERT", true);
        try { RejectDb(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureExpeditionInTransaction(db, tx, out commit, owner, finish, catalog, now.AddHours(6))), "远征领取末段回执失败回滚释放与奖励"); } finally { Fault(storage, "account_adventure_receipts", "INSERT", false); }
        TestCheck.That(Adventure(owner, now).State.Expeditions.Length == 1, "失败领取仍保留原冻结远征");
        var claimed = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureExpeditionInTransaction(db, tx, out commit, owner, finish, catalog, now.AddHours(6)));
        TestCheck.That(claimed.State.Expeditions.IsEmpty && claimed.State.Points[1] > departed.State.Points[1], "远征完整奖励、来源和成员释放原子提交");
        Reject<InvalidOperationException>(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureExpeditionInTransaction(db, tx, out commit, owner, finish, catalog, now.AddHours(6))), "旧领取不能再次发奖励");

        if (storage is MariaDbAccountDatabase)
        {
            auth.Create(prefix + "c", "peripheral-password"); auth.Create(prefix + "d", "peripheral-password");
            using var racer1 = owners.Acquire(prefix + "c", () => { }); using var racer2 = owners.Acquire(prefix + "d", () => { });
            foreach (var racer in new[] { racer1, racer2 })
                Write(racer, (DbConnection db, DbTransaction tx, out bool commit) => repository.InitializeAdventureInTransaction(db, tx, out commit, racer, catalog, now));
            string raceName = prefix + "Race";
            var plan1 = naming.Prepare(Adventure(racer1, now), null, raceName, true, 0, 0, now).Plan!;
            var plan2 = naming.Prepare(Adventure(racer2, now), null, raceName.ToUpperInvariant(), true, 0, 0, now).Plan!;
            using var barrier = new Barrier(2);
            AdventureNameCommit Compete(AccountOwners.Lease racer, AdventureNamePlan plan)
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Name race fixture did not start");
                return Write(racer, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureNameInTransaction(db, tx, out commit, racer, plan, catalog, now));
            }
            var race1 = Task.Run(() => Compete(racer1, plan1)); var race2 = Task.Run(() => Compete(racer2, plan2));
            Task.WhenAll(race1, race2).GetAwaiter().GetResult();
            TestCheck.That(new[] { race1.Result, race2.Result }.Count(result => result.Accepted) == 1 &&
                new[] { race1.Result, race2.Result }.Count(result => !result.Accepted && result.Error == 20) == 1,
                "Maria两个账号并发抢同ASCII名称只提交一个");
            var loser = race1.Result.Accepted ? racer2 : racer1;
            var recovery = naming.Prepare(Adventure(loser, now), null, prefix + "Next", true, 0, 0, now).Plan!;
            TestCheck.That(Write(loser, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureNameInTransaction(db, tx, out commit, loser, recovery, catalog, now)).Accepted,
                "名称竞争普通拒绝后可重新命名，无永久失败状态");
        }
    }

    static void Fault(AccountDatabase storage, string table, string operation, bool create)
    {
        using var db = storage.Open(); using var command = db.CreateCommand(); string name = "r18_fault_" + table;
        command.CommandText = create ? db is SqliteConnection ? $"CREATE TRIGGER {name} BEFORE {operation} ON {table} BEGIN SELECT RAISE(ABORT,'fixture failure'); END" :
            $"CREATE TRIGGER {name} BEFORE {operation} ON {table} FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Fixture failure'" : "DROP TRIGGER " + name;
        command.ExecuteNonQuery();
    }
    static void RejectDb(Action action, string message)
    { try { action(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException error) when (error.Number == 1644) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
