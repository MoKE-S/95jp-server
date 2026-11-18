using System.Collections.Immutable;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Auth;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Adventure;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using PvfLib;

namespace DfoServer;

internal static class AccountProgressionStorageTests
{
    sealed record Fixture(string Purpose, string PvfPath, string? ConnectionString, string? OpeningReceipt = null, bool VerifyOpeningOnly = false);
    sealed record OpeningReceipt(string Snapshot, DateTimeOffset At);
    sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);

    internal static Task RunAsync(string config)
    {
        int before = TestCheck.Count;
        var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Progression fixture required");
        if (fixture.Purpose != "isolated-r95-account-progression-tests") throw new InvalidDataException("Explicit progression fixture required");
        string root = Path.Combine(Path.GetTempPath(), "account-progression-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            using var pvf = PvfArchive.Open(fixture.PvfPath);
            var growth = SelfTestCatalogs.Growth(pvf);
            string control = Path.Combine(root, "control.db");
            AccountDatabase storage;
            if (fixture.ConnectionString is null) storage = new SqliteAccountDatabase(control);
            else
            {
                if (!new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal))
                    throw new InvalidDataException("Isolated progression schema required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            var adventure = AdventureCoreTests.SyntheticCatalog();
            var repository = new CharacterRepository(storage, adventureCatalog: adventure, growthCatalog: growth);
            if (!fixture.VerifyOpeningOnly)
                Contract(storage, repository, adventure, growth, new AdventureCatalog(pvf));
            if (fixture.OpeningReceipt is not null)
                PublicOpening(storage, new AdventureCatalog(pvf), growth, fixture.OpeningReceipt, fixture.VerifyOpeningOnly);
            if (fixture.ConnectionString is null && !fixture.VerifyOpeningOnly)
            {
                BattlePassRewardTests.RunCore(); BattlePassMissionTests.RunCore(); BattlePassCertificateTests.RunCore();
                AdventureGmTests.RunCore(); AdventureLedgerTests.Run(pvf);
            }
            else
            {
                TestCheck.That(!File.Exists(control), "显式Maria账号进度未创建SQLite对照库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "account_progression_passed", Provider = fixture.ConnectionString is null ? "SQLite" : "MariaDB",
            Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void PublicOpening(AccountDatabase storage, AdventureCatalog catalog, CharacterGrowthCatalog growth, string receiptPath, bool reopen)
    {
        string Snapshot()
        {
            using var db = storage.Open(); using var tx = AccountDatabase.ReadSnapshot(db); var rows = new List<string[]>();
            foreach (var (table, order) in new[] { ("account_adventures", "account"), ("character_adventure_credits", "character_id"), ("adventure_ledger_meta", "`key`") })
            {
                using var query = db.CreateCommand(); query.Transaction = tx; query.CommandText = "SELECT * FROM " + table + " ORDER BY " + order;
                using var reader = query.ExecuteReader();
                while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "null" : reader.GetValue(i) is byte[] bytes ? Convert.ToBase64String(bytes) : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!).ToArray());
            }
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows))));
        }
        var repository = new CharacterRepository(storage, adventureCatalog: catalog, growthCatalog: growth);
        if (reopen)
        {
            var expected = JsonSerializer.Deserialize<OpeningReceipt>(File.ReadAllText(receiptPath)) ?? throw new InvalidDataException("Opening receipt missing");
            TestCheck.That(Snapshot() == expected.Snapshot, "数据库冷重开后全部开启值、角色里程与标记逐值摘要保持");
            TestCheck.That(!repository.OpenAdventureLedger(expected.At).Ran && Snapshot() == expected.Snapshot,
                "公开启动入口冷重开不重复补发开启账本或改写版本");
            return;
        }
        using (var db = storage.Open()) using (var write = storage.BeginWrite(db, "Progression.PublicOpeningReset"))
        {
            using var command = db.CreateCommand(); command.Transaction = write.Transaction;
            command.CommandText = "DELETE FROM adventure_ledger_meta WHERE `key`='opening'"; command.ExecuteNonQuery(); write.Transaction.Commit();
        }
        var now = DateTimeOffset.UtcNow; var opened = repository.OpenAdventureLedger(now); string after = Snapshot();
        TestCheck.That(opened.Ran && opened.Accounts > 0 && opened.Characters > 0 && !repository.OpenAdventureLedger(now).Ran && Snapshot() == after,
            "公开开启入口真实COMMIT并在新连接精确防重");
        File.WriteAllText(receiptPath, JsonSerializer.Serialize(new OpeningReceipt(after, now)));
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository, AdventureCatalog adventure,
        CharacterGrowthCatalog growth, AdventureCatalog openingCatalog)
    {
        string prefix = "b" + Guid.NewGuid().ToString("N")[..7];
        var start = new DateTimeOffset(2026, 10, 29, 6, 0, 0, TimeSpan.FromHours(8)); var now = start.AddDays(21).AddHours(1);
        var policy = new BattlePassMissionPolicy(prefix + "-season", start,
            BattlePassMissionTests.Catalog(dailyLogin: true, completion: true, shopVisit: true, progressionStorage: true));
        var clock = new Clock(now);
        var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000); var owners = new AccountOwners();
        auth.Create(prefix + "a", "progression-password"); auth.Create(prefix + "b", "progression-password");
        using var owner = owners.Acquire(prefix + "a", () => { }); using var other = owners.Acquire(prefix + "b", () => { });
        T Write<T>(AccountOwners.Lease lease, Work<T> work) => lease.Execute(() =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "AccountProgression.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
        T Read<T>(Func<DbConnection, DbTransaction, T> read)
        { using var db = storage.Open(); using var tx = AccountDatabase.ReadSnapshot(db); return read(db, tx); }
        void Sql(string sql, params (string Name, object Value)[] parameters) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) =>
        { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; foreach (var (key, value) in parameters) AccountDatabase.Bind(command, key, value is string text ? storage.AccountValue(text) : value); command.ExecuteNonQuery(); commit = true; return true; });
        void Freeze(BattlePassMissionPolicy selected) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) =>
        { repository.FreezeBattlePassRulesInTransaction(db, tx, selected); commit = true; return true; });
        Freeze(policy); Freeze(policy); repository.UseCommittedBattlePassMissions(policy, clock);
        Reject<InvalidDataException>(() => Freeze(new(policy.SeasonKey, start, BattlePassMissionTests.Catalog())), "同季规则不可静默覆盖");
        var room = new Location(1, 0, 10, 10);
        Character Create(AccountOwners.Lease lease, NewCharacter role) => Write(lease, (DbConnection db, DbTransaction tx, out bool commit) =>
        { commit = true; return repository.CreateInTransaction(db, tx, lease, role); });
        var actor = Create(owner, new(prefix + "A", room, null) { Level = 95, GrowType = 33 });
        var capsuleActor = Create(owner, new(prefix + "C", room, null) { Level = 40, GrowType = 33, DungeonState = CharacterDungeonState.NewOrdinary,
            InitialLearning = new(growth.GetLevelStartExperience(40), [new(0, 10, 0, []), new(1, 20, 0, [])]) });
        var foreign = Create(other, new(prefix + "B", room, null));
        Character Load(Character role) => Read((db, tx) => CharacterRepository.ReadProgress(db,
            CharacterRepository.ListDirectory(db, tx, role.Id == foreign.Id ? other.Account : owner.Account).Single(row => row.Id == role.Id), tx));
        AdventureSnapshot Adventure(AccountOwners.Lease lease, DateTimeOffset at) => Read((db, tx) => repository.ReadAdventureInTransaction(db, tx, lease, adventure, at));
        BattlePassMissionState State(DateTimeOffset at) => Read((db, tx) => repository.ReadBattlePassMissionsInTransaction(db, tx, owner, at)) ?? throw new InvalidOperationException("Progression season missing");
        BattlePassMissionSlot Slot(BattlePassMissionState state, byte category, int id) => state.Slots.Single(row => row.Instance.Key.Category == category && row.Instance.Key.Id == id);
        void Login(DateTimeOffset at) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.InitializeAdventureInTransaction(db, tx, out commit, owner, adventure, at));
        Login(now); var one = State(now);
        TestCheck.That(Slot(one, 1, 43).Count == 1 && Slot(one, 2, 56).Count == 1 && one.Season.TotalExperience == 0, "真实登录同事务记录周/季来源，不自动发XP");
        Login(now); TestCheck.That(State(now).Season.Revision == one.Season.Revision, "同日重复登录不写新来源或版本");
        Fault(storage, "account_battle_pass_mission_progress", true, "UPDATE");
        try { RejectDb(() => Login(now.AddDays(1)), "登录进度末段SQL失败回滚冒险团日事实和来源"); }
        finally { Fault(storage, "account_battle_pass_mission_progress", false); }
        TestCheck.That(Adventure(owner, now).State.LoginStreakDays == 1 && State(now).Season.Revision == one.Season.Revision, "失败登录没有半份跨表进度");
        Login(now.AddDays(1)); Login(now.AddDays(2)); now = now.AddDays(2); clock = new Clock(now); repository.UseCommittedBattlePassMissions(policy, clock);
        var ready = State(now); TestCheck.That(Slot(ready, 1, 43).Ready && Slot(ready, 1, 43).Count == 3, "原三次登录达到周任务，失败后可重试");
        BattlePassMissionCommit Claim() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitBattlePassMissionInTransaction(db, tx, out commit, owner, actor, ready.Season.Revision, now, 1, 43, 1, 0, clock));
        Fault(storage, "account_battle_pass_mission_claims", true);
        try { RejectDb(() => Claim(), "任务唯一领取失败回滚已推进XP和季版本"); }
        finally { Fault(storage, "account_battle_pass_mission_claims", false); }
        TestCheck.That(State(now).Season == ready.Season, "任务晚失败不遗留XP或完成派生");
        var claimed = Claim(); TestCheck.That(claimed.Accepted && claimed.State!.Season.TotalExperience == 1000 && Slot(claimed.State!, 2, 55).Count == 1, "任务XP领取与周完成累计同笔提交");
        TestCheck.That(!Claim().Accepted, "旧任务领取版本不能重复发XP");
        var visitBefore = State(now);
        var visit = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitBattlePassMissionInTransaction(db, tx, out commit, owner, actor, visitBefore.Season.Revision, now, 0, 11, 1, 0, clock));
        TestCheck.That(visit.Accepted && Slot(visit.State!, 0, 11).Count == 1 && visit.State!.Season.TotalExperience == 1000, "商城访问action0参与原事务，不开第二writer或自动XP");

        var snapshot = Adventure(owner, now);
        var rep = new AdventureRepresentativeService(adventure).Prepare(snapshot, actor.Id, 0, 1, actor.Id)!;
        snapshot = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureRepresentativeInTransaction(db, tx, out commit, owner, rep, adventure, now));
        var expeditions = new AdventureExpeditionService(adventure, AdventureExpeditionTests.SyntheticCatalog());
        var depart = expeditions.Start(snapshot, 1, 21600, [(0, 0, 1)], now).Plan! with { ActorId = actor.Id };
        var departed = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureExpeditionInTransaction(db, tx, out commit, owner, depart, adventure, now));
        TestCheck.That(Slot(State(now), 0, 12).Count == 1 && Slot(State(now), 1, 38).Count == 1, "真实远征与日周来源共享事务");
        var finish = expeditions.Finish(departed, 1, true, now.AddHours(6)).Plan! with { ActorId = actor.Id };
        var finished = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureExpeditionInTransaction(db, tx, out commit, owner, finish, adventure, now.AddHours(6)));
        TestCheck.That(Slot(State(now.AddHours(6)), 1, 39).Count == finished.State.Points[1], "荣耀结晶只累计实际到期领取数量");

        AdventureState GmState() => Read((db, tx) => CharacterRepository.ReadAdventureState(db, tx, owner.Account, adventure, now)) ?? throw new InvalidOperationException("GM state missing");
        var gmBefore = GmState();
        AdventureState Gm() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.SetAdventureInTransaction(db, tx, out commit, owner, gmBefore, null, prefix + "GM", now));
        Fault(storage, "account_adventure_receipts", true);
        try { RejectDb(() => Gm(), "GM回执失败回滚名称和账号版本"); }
        finally { Fault(storage, "account_adventure_receipts", false); }
        TestCheck.That(JsonSerializer.Serialize(GmState()) == JsonSerializer.Serialize(gmBefore), "失败GM不覆盖原进度");
        var gm = Gm(); TestCheck.That(gm.Name == prefix + "GM" && gm.Points.SequenceEqual(gmBefore.Points), "GM真实事务保留余额并允许恢复后重试");
        Reject<InvalidOperationException>(() => Gm(), "旧GM完整快照拒绝覆盖新版本");
        var gmLevel = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.SetAdventureInTransaction(db, tx, out commit, owner, gm, 2, null, now));
        TestCheck.That(gmLevel.Level == 2 && gmLevel.Name == gm.Name && gmLevel.Points.SequenceEqual(gm.Points), "等级管理沿原排除账本改写，不修改名称或余额");

        byte[] points = new byte[20]; BitConverter.GetBytes(10u).CopyTo(points, 0);
        Sql("UPDATE account_adventures SET points=@points WHERE account=@account", ("@points", points), ("@account", owner.Account));
        snapshot = Adventure(owner, now); actor = Load(actor);
        var shopInventory = new InventoryResult(true, 0, new(actor.Inventory, actor.Inventory with
            { Items = actor.Inventory.Items.Add(new(0, new(InventoryListType.Main, 65), new(1000, ItemKind.Consumable, 1))) }, "adventure_shop_purchase"));
        var shop = new AdventureShopPlan(snapshot, snapshot.State with { Points = snapshot.State.Points.SetItem(0, 9), Purchases = snapshot.State.Purchases.Add(1000, 1) }, actor, shopInventory);
        AdventureShopCommit Buy() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureShopInTransaction(db, tx, out commit, owner, shop, adventure, now));
        Fault(storage, "account_adventure_receipts", true);
        try { RejectDb(() => Buy(), "冒险团购买晚失败回滚结晶、限购和实例"); }
        finally { Fault(storage, "account_adventure_receipts", false); }
        TestCheck.That(Load(actor).Inventory.Items.IsEmpty && Adventure(owner, now).State.Points[0] == 10, "购买失败不留下半份物品或费用");
        var bought = Buy(); actor = bought.Character;
        TestCheck.That(actor.Inventory.Items.Single().Uid > 0 && bought.Snapshot.State.Purchases[1000] == 1 && bought.Snapshot.State.Points[0] == 9, "商店完整实例、扣费和限购共同提交");
        Reject<InvalidOperationException>(() => Buy(), "旧商店计划不能再次消费");

        Sql("UPDATE account_adventures SET capsule_experience=@xp,capsule_week=@week WHERE account=@account",
            ("@xp", checked((long)adventure.Capsule.GaugeExperience)), ("@week", AdventurePeriod.CapsuleWeek(adventure, now)), ("@account", owner.Account));
        capsuleActor = Load(capsuleActor); snapshot = Adventure(owner, now);
        var capsule = new AdventureCapsuleService(adventure, growth).Claim(snapshot, capsuleActor).Plan ?? throw new InvalidOperationException("Valid capsule fixture missing");
        AdventureCapsuleCommit Take() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitAdventureCapsuleInTransaction(db, tx, out commit, owner, capsule, adventure, now));
        Fault(storage, "account_adventure_receipts", true);
        try { RejectDb(() => Take(), "胶囊末段失败回滚双树成长、里程和账号扣除"); }
        finally { Fault(storage, "account_adventure_receipts", false); }
        TestCheck.That(Load(capsuleActor).Learning.Experience == capsuleActor.Learning.Experience && Adventure(owner, now).State.CapsuleExperience == adventure.Capsule.GaugeExperience, "胶囊失败不留下XP或扣除");
        var taken = Take();
        TestCheck.That(taken.Character.Learning.Experience == capsuleActor.Learning.Experience + adventure.Capsule.GrantedExperience && taken.Snapshot.State.CapsuleExperience == 0 &&
            taken.Snapshot.State.ExcludedExperience == snapshot.State.ExcludedExperience + adventure.Capsule.GrantedExperience && taken.Snapshot.State.Experience == snapshot.State.Experience,
            "胶囊真实XP和排除额提交，不递归增加冒险团经验");
        Reject<InvalidOperationException>(() => Take(), "旧胶囊计划不重复发放");

        actor = Load(actor);
        actor = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return repository.CommitInventoryInTransaction(db, tx, owner, actor,
            new(actor.Inventory, CurrencyWallet.Set(actor.Inventory, CurrencyKind.Cera, 20000), "progression_fixture", new(actor))); });
        BattlePassCertificatePlan Certificate(CashShopProduct product, bool deluxe)
        {
            var season = State(now).Season; var after = CurrencyWallet.Set(actor.Inventory, CurrencyKind.Cera, CurrencyWallet.Get(actor.Inventory, CurrencyKind.Cera) - product.CeraPrice);
            var fact = CashShopPaymentFact.Capture(actor.Inventory, actor.Inventory, after, after, [new(product, true)], product.CeraPrice, 0, 0, now, clock);
            return new(season, new InventoryPlan(actor.Inventory, after, "cash_shop_buy", new(actor)) { CashShopPayment = fact }, new(0, [new(product.CommodityId, 0)]),
                new([product], new Dictionary<int, IReadOnlyList<CashShopBonus>>()), Guid.NewGuid(), now, clock, deluxe ? product : null);
        }
        var certificate = Certificate(new(BattlePassCertificatePurchase.Commodity, BattlePassCertificatePurchase.Item, 1, BattlePassCertificatePurchase.Cera, "package"), false);
        BattlePassCertificateCommit Pay(BattlePassCertificatePlan plan) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitBattlePassCertificateInTransaction(db, tx, out commit, owner, actor, plan, now));
        Fault(storage, "account_battle_pass_certificate_orders", true);
        try { RejectDb(() => Pay(certificate), "普通资格订单末段失败回滚点券/消费XP/资格"); }
        finally { Fault(storage, "account_battle_pass_certificate_orders", false); }
        TestCheck.That(CurrencyWallet.Get(Load(actor).Inventory, CurrencyKind.Cera) == 20000 && State(now).Season.PassType == 0, "资格失败无半笔扣款或升级");
        var certified = Pay(certificate); actor = certified.Character;
        TestCheck.That(certified.State.Season.PassType == 1 && CurrencyWallet.Get(actor.Inventory, CurrencyKind.Cera) == 15100, "普通资格扣款、消费经验与订单共同提交");
        Reject<BattlePassCertificateChangedException>(() => Pay(certificate), "原资格订单不重复扣款");
        var deluxe = Certificate(new(BattlePassDeluxePurchase.Commodity, BattlePassDeluxePurchase.Item, 1, 5000, "package"), true);
        Fault(storage, "account_battle_pass_deluxe_orders", true);
        try { RejectDb(() => Pay(deluxe), "豪华订单末段失败回滚等级经验与点券"); }
        finally { Fault(storage, "account_battle_pass_deluxe_orders", false); }
        var upgraded = Pay(deluxe); actor = upgraded.Character;
        TestCheck.That(upgraded.State.Season.TotalExperience >= (long)policy.Catalog.TotalExperienceToReach(40) && CurrencyWallet.Get(actor.Inventory, CurrencyKind.Cera) == 10100, "豪华资格沿原40级底线与实际扣费提交");

        var rewardBefore = State(now).Season; ImmutableArray<BattlePassRewardKey> keys = [new(0, 1), new(0, 2)];
        var rewardInventory = actor.Inventory with { Items = actor.Inventory.Items.Add(new(0, new(InventoryListType.Main, 66), new(1001, ItemKind.Consumable, 1))).Add(new(0, new(InventoryListType.Main, 67), new(1002, ItemKind.Consumable, 3))) };
        var reward = new BattlePassRewardPlan(new(actor.Inventory, rewardInventory, "battle_pass_reward", new(actor)), rewardBefore,
            rewardBefore with { Claims = rewardBefore.Claims.Union(keys) }, keys[0]) { Rewards = keys };
        BattlePassRewardCommit Reward() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitBattlePassRewardInTransaction(db, tx, out commit, owner, actor, reward));
        Fault(storage, "account_battle_pass_claims", true);
        try { RejectDb(() => Reward(), "多档奖励末段领取失败回滚全部实例与双方版本"); }
        finally { Fault(storage, "account_battle_pass_claims", false); }
        TestCheck.That(Load(actor).Inventory.Items.Length == 1 && State(now).Season.Revision == rewardBefore.Revision, "多奖失败不留下部分实体或领取位");
        var rewarded = Reward();
        TestCheck.That(rewarded.Character.Inventory.Items.Length == 3 && rewarded.Character.Inventory.Items.All(item => item.Uid > 0) && keys.All(rewarded.State.Claims.Contains), "多档奖励完整数量、实际UID和全部领取位一次提交");
        Reject<BattlePassRewardChangedException>(() => Reward(), "旧奖励计划不重复发放");
        TestCheck.That(Load(foreign).Inventory.Items.IsEmpty, "所有账号进度事务不改外账号资产");

        Opening(storage, openingCatalog, growth, now, capsuleActor.Id);
    }

    static void Opening(AccountDatabase storage, AdventureCatalog catalog, CharacterGrowthCatalog growth, DateTimeOffset now, ushort character)
    {
        string Snapshot()
        {
            using var db = storage.Open(); using var tx = AccountDatabase.ReadSnapshot(db); var rows = new List<string[]>();
            foreach (var (table, order) in new[] { ("account_adventures", "account"), ("character_adventure_credits", "character_id"), ("adventure_ledger_meta", "`key`") })
            {
                using var query = db.CreateCommand(); query.Transaction = tx; query.CommandText = "SELECT * FROM " + table + " ORDER BY " + order;
                using var reader = query.ExecuteReader();
                while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "null" : reader.GetValue(i) is byte[] bytes ? Convert.ToBase64String(bytes) : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!).ToArray());
            }
            return JsonSerializer.Serialize(rows);
        }
        void Reset(DbConnection db, DbTransaction tx)
        {
            using var command = db.CreateCommand(); command.Transaction = tx;
            command.CommandText = "DELETE FROM adventure_ledger_meta WHERE `key`='opening'; DELETE FROM character_adventure_credits WHERE character_id=@id";
            AccountDatabase.Bind(command, "@id", character); command.ExecuteNonQuery();
        }
        string before = Snapshot();
        Fault(storage, "adventure_ledger_meta", true);
        try
        {
            RejectDb(() => { using var db = storage.Open(); using var write = storage.BeginWrite(db, "Progression.OpeningFault"); Reset(db, write.Transaction);
                CharacterRepository.OpenAdventureLedgerInTransaction(db, write.Transaction, out _, catalog, growth, now); }, "开启账本最后标记失败回滚全部账号与角色里程");
        }
        finally { Fault(storage, "adventure_ledger_meta", false); }
        TestCheck.That(Snapshot() == before, "开启晚失败完整保留原全账号存量");
        using (var db = storage.Open())
        using (var write = storage.BeginWrite(db, "Progression.OpeningRollback"))
        {
            Reset(db, write.Transaction);
            var opened = CharacterRepository.OpenAdventureLedgerInTransaction(db, write.Transaction, out bool commit, catalog, growth, now);
            var twice = CharacterRepository.OpenAdventureLedgerInTransaction(db, write.Transaction, out bool secondCommit, catalog, growth, now);
            TestCheck.That(opened.Ran && opened.Accounts >= 2 && opened.Characters >= 3 && commit && !twice.Ran && !secondCommit, "开启全账号真实SQL一次执行，原事务内标记防重");
            // Maria公共演练schema还用于精确冻结源对照；此处验证后显式回滚，不改其既有来源。
            write.Transaction.Rollback();
        }
        TestCheck.That(Snapshot() == before, "外层回滚同时恢复开启标记、全部账号和里程");
    }

    static void Fault(AccountDatabase storage, string table, bool create, string operation = "INSERT")
    {
        using var db = storage.Open(); using var command = db.CreateCommand(); string name = "r19_fault_" + table;
        command.CommandText = create ? db is SqliteConnection ? $"CREATE TRIGGER {name} BEFORE {operation} ON {table} BEGIN SELECT RAISE(ABORT,'fixture failure'); END" :
            $"CREATE TRIGGER {name} BEFORE {operation} ON {table} FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Fixture failure'" : "DROP TRIGGER " + name;
        command.ExecuteNonQuery();
    }
    static void RejectDb(Action action, string message)
    { try { action(); } catch (SqliteException e) when (e.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException e) when (e.Number == 1644) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
