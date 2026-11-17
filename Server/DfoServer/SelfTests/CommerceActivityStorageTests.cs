using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.CashShopPromotions;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Dungeons;
using DfoServer.Game.ExpertJob;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Strongway2019;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using static DfoServer.SocialPvpStorageTests;

namespace DfoServer;

internal static class CommerceActivityStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);
    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count; string root = Path.Combine(Path.GetTempPath(), "commerce-activity-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Commerce fixture required");
                if (fixture.Purpose != "isolated-r95-commerce-activity-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal))
                    throw new InvalidDataException("Explicit isolated commerce fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            Contract(storage, control);
            if (config is null)
            {
                DfoServer.Testing.Inventory.CashShopPromotionPersistenceTests.RunCore(); ExpertJobTradeRepositoryTests.Run();
                Strongway2019RewardTests.RunCore(); Strongway2019StatisticsTests.RunCore();
                ReturningAdventurerTests.RunCore(); PermanentGrowthTests.RunCore(); GrowUpChangeTests.RunCore();
            }
            else
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(query.ExecuteScalar()) == 0, "Maria促销/副职业/活动未暗写SQLite角色库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "commerce_activity_storage_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, string control)
    {
        string prefix = "c" + Guid.NewGuid().ToString("N")[..7]; var now = DateTimeOffset.UtcNow; var clock = new Clock(now);
        var rules = new PromotionRules(new(prefix, "permanent", "v1", "realm", "package"), 2, 1, 3, 51002, 1, 5000,
            [new(1000, 51000, 1)], [new(2, 51001, 1)]);
        ItemTemplate Template(int id) => new(id, id >= 490012735 ? ItemKind.Material : ItemKind.Consumable, 0, 1, 0, 999, 0, 0, 0, "[free]", ushort.MaxValue, 0, "存储夹具");
        CashShopPromotionCatalog Catalog(bool enabled) => CashShopPromotionCatalog.Parse(JsonSerializer.Serialize(new[] { new PromotionConfiguration(rules) { Enabled = enabled } }),
            CashShopCatalog.Parse("[item]\n1000 51000 1 0 0 100 0 0 0\n"), Template, _ => null);
        var catalog = Catalog(true); var items = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
        items.PrefillTemplates(new[] { 51000, 51001, 51002, 51003, 490012735, 490012736, 490012737 }.ToDictionary(id => id, Template));
        var repository = new CharacterRepository(control, promotions: () => catalog, promotionClock: clock, rewardItems: items);
        var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000); var owners = new AccountOwners();
        auth.Create(prefix + "a", "commerce-password"); auth.Create(prefix + "b", "commerce-password");
        using var a = owners.Acquire(prefix + "a", () => { }); using var b = owners.Acquire(prefix + "b", () => { });
        T Write<T>(AccountOwners.Lease owner, Work<T> work) => owner.Execute(() =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "CommerceActivity.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
        T Read<T>(Func<DbConnection, DbTransaction, T> read)
        { using var db = storage.Open(); using var tx = AccountDatabase.ReadSnapshot(db); return read(db, tx); }
        Character Create(AccountOwners.Lease owner, string name) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) =>
        { commit = true; return repository.CreateInTransaction(db, tx, owner, new(name, new(38, 1, 450, 234), null) { Level = 95,
            DungeonState = new(256, 0, 0, 0, 0), Inventory = new([new(0, new(InventoryListType.Main, 121), new(10014751, ItemKind.Material, 10))]) { Gold = 1000 } }); });
        var customer = Create(a, prefix + "A"); var worker = Create(b, prefix + "B");
        Character Load(AccountOwners.Lease owner, ushort id) => Read((db, tx) => CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, tx, owner.Account).Single(row => row.Id == id), tx));
        customer = Write(a, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return repository.CommitInventoryInTransaction(db, tx, a, customer,
            new(customer.Inventory, CurrencyWallet.Set(customer.Inventory, CurrencyKind.Cera, 10000), "commerce_fund", new(customer))); });
        var zero = Read((db, tx) => repository.ReadInTransaction(db, tx, a, catalog.Activities[0]));
        TestCheck.That(zero is { Count: 0, Revision: 0 }, "未购促销只读，不创建进度或冻结规则");
        PromotionPurchasePlan Purchase(int units)
        {
            var progress = Read((db, tx) => repository.ReadInTransaction(db, tx, a, catalog.Activities[0]));
            var order = new PromotionOrder(Guid.NewGuid(), a.Account, customer.Id, rules.Scope, progress.Count, progress.Revision, units, now);
            var awards = CashShopPromotionRules.Settle(rules, progress.Count, units, catalog.Activities[0].Policy!);
            var recipient = new MailboxRecipient(customer.Id, a.Account, customer.Name, customer.Job, customer.GrowType, customer.Level);
            var mails = awards.Select((award, index) => new MailboxDelivery(PromotionMailKey.Create(order, award.PurchaseNumber, index), recipient,
                "累计赠礼", "真实存储赠礼", 0, [new(0, new(InventoryListType.Main, 65), new(award.ItemId, ItemKind.Consumable, award.Count))], now.ToUnixTimeSeconds())).ToImmutableArray();
            var after = CurrencyWallet.Set(customer.Inventory, CurrencyKind.Cera, CurrencyWallet.Get(customer.Inventory, CurrencyKind.Cera) - units * 100);
            after = after with { Items = after.Items.Add(new(0, new(InventoryListType.Main, 65), new(51000, ItemKind.Consumable, units))).Add(new(0, new(InventoryListType.Main, 66), new(51003, ItemKind.Consumable, units))) };
            return new(order, customer, new(customer.Inventory, after, "cash_shop_buy", new(customer)),
                new(Enumerable.Repeat(new CashShopProduct(1000, 51000, 1, 100, "item"), units).ToArray(), new Dictionary<int, IReadOnlyList<CashShopBonus>> { [1000] = [new(51003, 1)] }), awards, mails)
                { Rules = rules, Policy = catalog.Activities[0].Policy, CatalogRevision = catalog.Revision };
        }
        var purchase = Purchase(2);
        PromotionPurchaseCommit Buy() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitInTransaction(db, tx, out commit, a, purchase, now));
        Fault(storage, "cash_shop_promotion_awards", "INSERT", true);
        try { RejectDb(() => Buy(), "赠礼资格末段失败回滚扣款/库存/邮件/规则/计数/订单"); }
        finally { Fault(storage, "cash_shop_promotion_awards", "INSERT", false); }
        TestCheck.That(CurrencyWallet.Get(Load(a, customer.Id).Inventory, CurrencyKind.Cera) == 10000 && Read((db, tx) => repository.ReadInTransaction(db, tx, a, rules.Scope)).Count == 0 &&
            Read((db, tx) => repository.RestoreCommittedInTransaction(db, tx, a, purchase.Order.Id)) is null, "失败促销没有半份资产或订单");
        var purchased = Buy(); customer = purchased.Character;
        TestCheck.That(purchased.Progress is { Count: 2, Revision: 1 } && purchased.MailIds.Length == 1 && CurrencyWallet.Get(customer.Inventory, CurrencyKind.Cera) == 9800,
            "促销主货/附赠/真实邮件及累计一次提交");
        catalog = Catalog(false);
        var restored = Buy();
        TestCheck.That(restored.OrderId == purchased.OrderId && restored.MailIds.SequenceEqual(purchased.MailIds) && restored.Progress == purchased.Progress,
            "已提交订单在活动关闭后仍精确恢复，不再扣款发奖");
        Reject<InvalidOperationException>(() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitInTransaction(db, tx, out commit, a,
            purchase with { Order = purchase.Order with { Units = 3 } }, now)), "同订单不同业务快照拒绝恢复");

        worker = Write(b, (DbConnection db, DbTransaction tx, out bool commit) => repository.SetExpertJobInTransaction(db, tx, out commit, b, worker, 1, 51, null));
        worker = Load(b, worker.Id);
        TestCheck.That(worker.ExpertJobType == 1 && worker.ExpertJobExperience == 51 && worker.ExpertMachineEndurance == 300, "副职业资格与角色版本持久化");
        var material = customer.Inventory.Find(new(InventoryListType.Main, 121))!;
        var debit = customer.Inventory with { Gold = customer.Inventory.Gold - 10, Items = customer.Inventory.Items.Replace(material, material with { Core = material.Core with { Value = material.Core.Value - 1 } }) };
        var trade = new ExpertJobTradePlan(customer, worker, new(customer.Inventory, debit, "expert_trade_customer"),
            new(worker.Inventory, worker.Inventory with { Gold = worker.Inventory.Gold + 10 }, "expert_trade_owner"), 52, 299, 10, 0, 0);
        ExpertJobTradeCommit Trade() => AccountOwners.Lease.ExecuteTogether(a, b, () =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "CommerceActivity.ExpertTrade"); var result = repository.CommitExpertJobTradeInTransaction(db, write.Transaction, out bool commit, a, b, trade); if (commit) write.Transaction.Commit(); return result; });
        Fault(storage, "character_expert_meta", "INSERT", true);
        try { RejectDb(() => Trade(), "双角色交易末段耐久失败整笔回滚"); }
        finally { Fault(storage, "character_expert_meta", "INSERT", false); }
        TestCheck.That(Load(a, customer.Id).Inventory.Gold == 1000 && Load(b, worker.Id).Inventory.Gold == 1000 && Load(b, worker.Id).ExpertJobExperience == 51,
            "副职业失败交易保留双方资产/熟练度和耐久");
        var traded = Trade(); customer = traded.Customer; worker = traded.Owner;
        TestCheck.That(customer.Inventory.Gold == 990 && worker.Inventory.Gold == 1010 && worker.ExpertJobExperience == 52 && worker.ExpertMachineEndurance == 299 &&
            customer.Inventory.Find(material.Position)!.Uid == material.Uid && customer.Inventory.Find(material.Position)!.Core.Count == 9, "双方费用守恒、原UID材料、熟练度耐久同笔提交");
        Reject<InvalidOperationException>(() => Trade(), "旧双方计划不重复收费或消耗");
        Fault(storage, "characters", "UPDATE", true, b.Account);
        try { RejectDb(() => Write(b, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitExpertJobExperienceInTransaction(db, tx, out commit, b, worker, 90)), "熟练度后角色版本失败回滚资格行"); }
        finally { Fault(storage, "characters", "UPDATE", false); }
        TestCheck.That(Load(b, worker.Id).ExpertJobExperience == 52, "熟练度晚失败不留下半份资格");
        worker = Write(b, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitExpertJobExperienceInTransaction(db, tx, out commit, b, worker, 90));
        worker = Write(b, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitExpertJobClearInTransaction(db, tx, out commit, b, worker));
        TestCheck.That(Load(b, worker.Id).ExpertJobType == 0 && worker.ExpertJobExperience == 0, "副职业失败恢复后可更新/放弃，无永久失败位");
        var membership = Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.SetCardMembershipInTransaction(db, tx, out commit, a, customer.Name,
            CardMembershipKind.BlackDiamond, now.AddHours(1).ToUnixTimeSeconds()));
        TestCheck.That(membership.BlackDiamondExpires == now.AddHours(1).ToUnixTimeSeconds() && Read((db, tx) => repository.LoadCardMembershipInTransaction(db, tx, a, customer.Id, now)).BlackDiamondExpires == membership.BlackDiamondExpires,
            "会员契约和二进制服务用量JSON可真实重读");
        customer = Load(a, customer.Id);

        // 复用既有权威夹具生成真实Run终点，不手工伪造可领奖ClearFact。
        var map = new DungeonMap("boss", new(0, 0), 1, "map/strongway-reward-fixture.map");
        var maze = new DungeonMaze(0, 1, 1, "strongway-reward-fixture", [map.Position], [map.Position], [map], []);
        var entry = new DungeonEntryPlan(customer.Id, customer.Revision + 1, 5359, 0, byte.MaxValue, 0, maze, map, map)
            { DisableMonsterAndClearExperience = true, DisableFatigueConsumption = true, Strongway2019TimeLimitSeconds = 3600 };
        var monster = new DungeonRoomMonster(1, [1, 0, 95, 100, 100, 0, 1, 1], "[fixed]", "[boss]", "monster/strongway-fixture.mob");
        var monsters = DungeonMonsterPlan.FromRoom(new(map, [monster], [], []), customer.Id, checked((ushort)customer.DungeonState!.NextObjectKey));
        var authority = new Strongway2019RewardTests.FixtureAuthority();
        TestCheck.That(SinglePlayerDungeonRun.TryCreate(entry, customer.DungeonState.LastAttempt + 1, 1, new([monsters], []), authority, out var created, out _), "恢复夹具由真实Run验证身份与怪物计划");
        var run = created!;
        var reserved = Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ReserveDungeonEntryInTransaction(db, tx, out commit, a, customer, customer.DungeonState.NextObjectKey + 100, null)); customer = reserved.Character;
        TestCheck.That(run.CompleteLoading(run.Snapshot.Identity, Guid.NewGuid()).Outcome == DungeonRunOutcome.Accepted, "先持久入场尝试再完成加载");
        var death = run.PrepareConfirmedDeath(authority.Death(run.Snapshot.Identity, monsters.Monsters.Single().ObjectKey)).Pending!; run.ConfirmCommittedDeath(death);
        var completion = new Strongway2019RewardPlan(customer, run, run.ClearFact, new(0, new(InventoryListType.Main, 9), new(490012735, ItemKind.Material, 1)), now.ToUnixTimeSeconds());
        bool Freeze() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.FreezeStrongway2019CompletionsInTransaction(db, tx, out commit, [(a, completion)]));
        Fault(storage, "character_strongway2019_completions", "INSERT", true);
        try { RejectDb(() => Freeze(), "冻结完成事实末段失败不占奖励额度"); }
        finally { Fault(storage, "character_strongway2019_completions", "INSERT", false); }
        TestCheck.That(Read((db, tx) => CharacterRepository.ReadStrongway2019Completion(db, tx, a.Account, run.Snapshot.Identity.InstanceId)) is null, "失败冻结不留可恢复半份事实");
        Freeze(); Freeze();
        var frozen = Read((db, tx) => CharacterRepository.ReadStrongway2019Completion(db, tx, a.Account, run.Snapshot.Identity.InstanceId))!;
        Strongway2019RewardCommit Deliver() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.DeliverStrongway2019CompletionInTransaction(db, tx, out commit, a, frozen));
        Fault(storage, "account_strongway2019_rewards", "INSERT", true);
        try { RejectDb(() => Deliver(), "投递后奖励回执失败回滚完整物品和完成状态"); }
        finally { Fault(storage, "account_strongway2019_rewards", "INSERT", false); }
        TestCheck.That(Read((db, tx) => CharacterRepository.ReadStrongway2019Completion(db, tx, a.Account, frozen.Instance))!.State == 0 &&
            !Load(a, customer.Id).Inventory.Items.Any(item => item.Core.ItemId == 490012735), "投递失败仍保留原待恢复事实，未发半份奖励");
        var delivered = Deliver();
        TestCheck.That(delivered is { Granted: true, Duplicate: false } && Deliver() is { Granted: true, Duplicate: true } &&
            Load(a, customer.Id).Inventory.Items.Count(item => item.Core.ItemId == 490012735) == 1, "冻结完成事实恢复完整奖励一次，重放不再次发奖");
    }
}
