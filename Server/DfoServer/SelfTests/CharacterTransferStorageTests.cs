using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auction;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Trade;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterTransferStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count; string root = Path.Combine(Path.GetTempPath(), "transfer-storage-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Transfer fixture required");
                if (fixture.Purpose != "isolated-r95-character-transfer-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal)) throw new InvalidDataException("Explicit isolated transfer fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            var repository = new CharacterRepository(control); Contract(storage, repository);
            if (config is null)
            {
                PlayerTradeRepositoryTests.RunCore();
                AuctionListingTests.Run();
                AuctionCommitTests.Run();
            }
            if (config is not null)
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(query.ExecuteScalar()) == 0, "Maria托管和双方交易未写默认SQLite角色库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "character_transfer_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository)
    {
        string prefix = "m" + Guid.NewGuid().ToString("N")[..7], a = prefix + "a", b = prefix + "b";
        var authentication = new AuthenticationService(new AuthenticationRepository(storage), 100000); authentication.Create(a, "transfer-password"); authentication.Create(b, "transfer-password");
        var owners = new AccountOwners(); using var firstOwner = owners.Acquire(a, () => { }); using var secondOwner = owners.Acquire(b, () => { });
        T Write<T>(AccountOwners.Lease owner, Func<DbConnection, DbTransaction, T> work) => owner.Execute(() =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "TransferStorage.Contract"); var result = work(db, write.Transaction); write.Transaction.Commit(); return result; });
        Character Create(AccountOwners.Lease owner, string suffix, InventorySnapshot inventory)
        {
            var role = new NewCharacter(prefix + suffix, new Location(1, 0, 10, 20), null) { Inventory = inventory }; role.Validate();
            return Write(owner, (db, tx) => repository.CreateInTransaction(db, tx, owner, role));
        }
        Character Load(AccountOwners.Lease owner)
        { using var db = storage.Open(); using var tx = Read(db); return CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, tx, owner.Account).Single(), tx); }
        MailboxEntry Mail(AccountOwners.Lease owner, uint id)
        { using var db = storage.Open(); using var tx = Read(db); return CharacterRepository.ReadMail(db, tx, Load(owner).Id, id) ?? throw new InvalidDataException("Fixture mail missing"); }
        var first = Create(firstOwner, "A", new([new(0, new(InventoryListType.Main, 121), new(1001, ItemKind.Material, 3)),
            new(0, new(InventoryListType.Avatar, 0), new(2002, ItemKind.Avatar, 0)) { Avatar = new() { ClearAvatarId = 2003, Color1 = 7 } }], Gold: 1000));
        var second = Create(secondOwner, "B", new([new(0, new(InventoryListType.Main, 122), new(1002, ItemKind.Material, 4))], Gold: 200));
        first = Load(firstOwner); second = Load(secondOwner); long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var recipient = new MailboxRecipient(second.Id, b, second.Name, second.Job, second.GrowType, second.Level);
        var attachments = first.Inventory.Items;
        var send = new MailboxSendPlan(recipient, new(second.Name.ToUpperInvariant(), 10, [new(0, 121, 1001, 3), new(1, 0, 2002, 1)], "测试"),
            new(first.Inventory, first.Inventory with { Items = [], Gold = 989 }, "mailbox_send"), attachments, 1, 20261116, now);
        MailboxResult Send() => storage is SqliteAccountDatabase ? repository.SendMail(firstOwner, first, send) : Write(firstOwner, (db, tx) => repository.SendMailInTransaction(db, tx, firstOwner, first, send));
        Fault(storage, "mailbox_attachments", true);
        try { RejectDb(() => Send(), "寄信晚失败回滚扣款、实例转移和新邮件"); } finally { Fault(storage, "mailbox_attachments", false); }
        TestCheck.That(Same(first, Load(firstOwner)) && Same(second, Load(secondOwner)), "寄信回滚不泄漏双方资产/版本/UID");
        var sent = Send(); first = Load(firstOwner); second = Load(secondOwner);
        TestCheck.That(sent.Accepted && first.Inventory.Gold == 989 && first.Inventory.Items.IsEmpty && second.Inventory.Gold == 200 && second.Inventory.Items.Length == 1,
            "寄信原子扣费并托管，收件方背包和金币暂不兑现");
        var mail = Mail(secondOwner, sent.MailId);
        TestCheck.That(mail.Attachments.Select(row => row.Item.Uid).Order().SequenceEqual(attachments.Select(item => item.Uid).Order()) &&
            mail.Attachments.Single(row => row.Item.Avatar is not null).Item.Avatar!.Color1 == 7, "托管保留整件UID和完整详情");
        MailboxClaimPlan PlanClaim(Character character, MailboxEntry entry, int chunk = 0)
        {
            using var db = storage.Open(); using var tx = Read(db);
            var claims = CharacterRepository.ReadClaims(db, tx, character.Id, [entry.Id], now);
            var items = entry.Attachments.Select(row => row.Item).ToImmutableArray();
            return new(new(character.Inventory, character.Inventory with { Gold = character.Inventory.Gold + entry.Gold, Items = character.Inventory.Items.AddRange(items) }, "mailbox_claim"),
                claims, items, entry.Gold == 0 ? [] : [entry.Id], now, items.IsEmpty ? [new(entry.Id, entry.Id)] : entry.Attachments.Select(row => new MailboxClaimChange(entry.Id, row.ClaimId)).ToImmutableArray()) { GoldChunkLimit = chunk };
        }
        MailboxResult Claim(Character character, MailboxClaimPlan plan) => storage is SqliteAccountDatabase ? repository.ClaimMail(secondOwner, character, plan) : Write(secondOwner, (db, tx) => repository.ClaimMailInTransaction(db, tx, secondOwner, character, plan));
        var claim = PlanClaim(second, mail);
        Fault(storage, "inventory_audit_log", true);
        try { RejectDb(() => Claim(second, claim), "领取晚失败回滚入包、金币和附件资格"); } finally { Fault(storage, "inventory_audit_log", false); }
        TestCheck.That(Same(second, Load(secondOwner)) && Mail(secondOwner, sent.MailId).Attachments.Length == 2, "失败后原附件仍可完整领取");
        var received = Claim(second, claim); second = Load(secondOwner);
        TestCheck.That(received.Accepted && second.Inventory.Gold == 210 && second.Inventory.Items.Length == 3 && second.Inventory.Items.Any(item => item.Uid == attachments[0].Uid), "领取保留UID/detail并同事务兑现金币");
        TestCheck.That(Claim(second, claim).Error == MailboxError.MailMissing, "重复领取不重复兑现资产");
        var outgoing = second.Inventory.Items.Single(item => item.Core.ItemId == 1002);
        var firstTrade = new InventoryPlan(first.Inventory, first.Inventory with { Gold = 1009, Items = [outgoing with { Position = new(InventoryListType.Main, 121) }] }, "player_trade");
        var secondTrade = new InventoryPlan(second.Inventory, second.Inventory with { Gold = 190, Items = second.Inventory.Items.Remove(outgoing) }, "player_trade");
        (Character First, Character Second) Trade() => storage is SqliteAccountDatabase
            ? repository.CommitPlayerTrade(firstOwner, secondOwner, first, second, firstTrade, secondTrade, new HashSet<long>(), new HashSet<long> { outgoing.Uid })
            : AccountOwners.Lease.ExecuteTogether(firstOwner, secondOwner, () =>
            { using var db = storage.Open(); using var write = storage.BeginWrite(db, "TransferStorage.Trade"); var result = repository.CommitPlayerTradeInTransaction(db, write.Transaction, firstOwner, secondOwner, first, second, firstTrade, secondTrade, new HashSet<long>(), new HashSet<long> { outgoing.Uid }); write.Transaction.Commit(); return result; });
        Fault(storage, "characters", true, second.Id);
        try { RejectDb(() => Trade(), "双方交易第二方失败必须回滚第一方及转移的UID"); } finally { Fault(storage, "characters", false); }
        TestCheck.That(Same(first, Load(firstOwner)) && Same(second, Load(secondOwner)), "双方交易失败后金币、位置、详情和所有权都恢复");
        var exchanged = Trade();
        TestCheck.That(exchanged.First.Inventory.Gold == 1009 && exchanged.Second.Inventory.Gold == 190 && exchanged.First.Inventory.Items.Single().Uid == outgoing.Uid,
            "双方固定owner下一笔事务完成金币与原UID转移");
        Reject<InvalidOperationException>(() => Trade(), "旧报价快照不能重复提交交易");
        first = Load(firstOwner); second = Load(secondOwner);
        var sell = first.Inventory.Items.Single(); byte[] entry = AuctionPackets.ItemEntrySnapshot(sell.Core);
        var register = new AuctionRegisterPlan(sell.Position, (byte)sell.Position.List, checked((ushort)sell.Position.Index), sell.Core.ItemId, (byte)sell.Core.Kind,
            sell.Core.Count, entry, 0, 100, 24, now, now + 86400, new(first.Inventory, first.Inventory with { Gold = 1004, Items = [] }, "auction_register"), null) { DepositGold = 5 };
        var listed = storage is SqliteAccountDatabase ? repository.RegisterListing(firstOwner, first, register) : Write(firstOwner, (db, tx) => repository.RegisterListingInTransaction(db, tx, firstOwner, first, register));
        first = Load(firstOwner);
        AuctionListing listing;
        using (var db = storage.Open()) using (var tx = Read(db)) listing = AuctionListingRepository.LoadSellerListings(db, tx, first.Id, now, false).Single();
        TestCheck.That(listed.Error == AuctionRegisterError.None && first.Inventory.Items.IsEmpty && listing.DepositGold == 5 && listing.ItemEntry.SequenceEqual(entry), "上架扣减、押金及冻结条目同事务落库");
        using (var db = storage.Open()) using (var tx = Read(db))
        {
            var page = AuctionListingRepository.Search(db, tx, new(sell.Core.ItemId, null), now, 0, 10);
            TestCheck.That(page.TotalCount >= 1 && page.Listings.Any(row => row.ListingId == listing.ListingId), "拍卖计数和分页共用真实读快照");
        }
        var couponAfter = first.Inventory with { AccountWallet = first.Inventory.AccountWallet.SetContractExpiry(AuctionService.AuctionCouponContractType, now + 10000) };
        first = Write(firstOwner, (db, tx) => repository.CommitInventoryInTransaction(db, tx, firstOwner, first, new(first.Inventory, couponAfter, "coupon.fixture")));
        first = Load(firstOwner);
        long proceeds = AuctionService.SellerProceeds(100, AuctionService.TaxPercent(true));
        var buy = new AuctionBuyPlan(listing.ListingId, listing.ItemTemplateId, listing.ItemKind, listing.ItemCount, first.Id, first.Name, 100, 100, proceeds,
            AuctionBuyAmountBasis.UnitPrice, 100, checked((uint)listing.ExpiresAtUnix), true,
            [new("auction-buy-" + listing.ListingId, second.Id, true, "拍卖行", "买方托管", 0, [sell with { Uid = 0 }], now, null),
             new("auction-sell-" + listing.ListingId, first.Id, false, "拍卖行", "卖方托管", checked((uint)(proceeds + 5)), [], now, null)],
            new(second.Inventory, second.Inventory with { Gold = 90 }, "auction_buy"), now, listing.ExpiresAtUnix) { SourceItemEntry = [.. entry], SourceDepositGold = 5 };
        AuctionListingBuyResult Buy() => storage is SqliteAccountDatabase ? repository.BuyListing(secondOwner, second, buy) : Write(secondOwner, (db, tx) => repository.BuyListingInTransaction(db, tx, secondOwner, second, buy));
        Fault(storage, "mailbox_messages", true, key: "auction-sell-" + listing.ListingId);
        try { RejectDb(() => Buy(), "卖方托管晚失败回滚买方扣款、挂牌状态及买方邮件"); } finally { Fault(storage, "mailbox_messages", false); }
        using (var db = storage.Open()) using (var tx = Read(db)) TestCheck.That(AuctionListingRepository.LoadListing(db, tx, listing.ListingId)!.State == 0 && Same(second, Load(secondOwner)), "购买失败不留下半笔成交");
        var bought = Buy(); second = Load(secondOwner);
        TestCheck.That(bought.Error == AuctionBuyError.None && second.Inventory.Gold == 90 && second.Inventory.Items.Length == exchanged.Second.Inventory.Items.Length && Load(firstOwner).Inventory.Gold == 1004,
            "购买只扣买方，双方交付均托管，不直接兑现卖方在线资产");
        Reject<AuctionBuyRaceLostException>(() => Buy(), "重复购买由挂牌条件更新拒绝");
        TestCheck.That(proceeds == 97, "二进制账号正确读取卖方优惠券，不丢失3%税率资格");
        AuctionListing Seed(bool expired)
        {
            var single = sell.Core with { Value = 1 }; byte[] bytes = AuctionPackets.ItemEntrySnapshot(single);
            Write(firstOwner, (db, tx) => { AuctionListingRepository.InsertListing(db, tx,
                new AuctionListingDraft(first.Id, first.Name, single.ItemId, (byte)single.Kind, 1, bytes, 0, 30, now - 100, expired ? now - 1 : now + 86400) { DepositGold = 5 }); return true; });
            using var db = storage.Open(); using var tx = Read(db);
            return AuctionListingRepository.LoadSellerListings(db, tx, first.Id, now, true).OrderByDescending(row => row.ListingId).First();
        }
        var cancelSource = Seed(false);
        var cancelItem = sell with { Uid = 0, Core = sell.Core with { Value = 1 } };
        var cancel = new AuctionCancelPlan(cancelSource.ListingId, cancelSource.ItemTemplateId, cancelSource.ItemKind, 1, 1, cancelSource.ExpiresAtUnix,
            new(first.Inventory, first.Inventory, "auction_cancel"), [.. cancelSource.ItemEntry],
            new("auction:cancel:" + cancelSource.ListingId, first.Id, true, "拍卖行", "取消返还", 0, [cancelItem], now, null)) { SourceDepositGold = 5 };
        var cancelled = storage is SqliteAccountDatabase ? repository.CancelListing(firstOwner, first, cancel) : Write(firstOwner, (db, tx) => repository.CancelListingInTransaction(db, tx, firstOwner, first, cancel));
        TestCheck.That(cancelled.Error == AuctionCancelError.None && Same(first, Load(firstOwner)), "取消只返物托管，保持卖方库存资格与版本");
        var expiredSource = Seed(true);
        var expiry = new AuctionExpiryPlan(first.Id, [new(expiredSource.ListingId, expiredSource.ItemTemplateId,
            new("auction:expire:" + expiredSource.ListingId, first.Id, true, "拍卖行", "到期返还", 5, [cancelItem], now, null)) { Source = expiredSource }], [], now);
        AuctionExpiryResult ExpireListing() => storage is SqliteAccountDatabase ? repository.SettleExpiredListings(firstOwner, first, expiry) : Write(firstOwner, (db, tx) => repository.SettleExpiredListingsInTransaction(db, tx, firstOwner, first, expiry));
        TestCheck.That(ExpireListing().SettledCount == 1 && ExpireListing().SettledCount == 0, "到期退物与押金只托管一次，重复状态不重退");
        var goldRecipient = new MailboxRecipient(second.Id, b, second.Name, second.Job, second.GrowType, second.Level);
        var principal = new AuctionCustodyMail("principal-" + prefix, second.Id, true, "拍卖行", "金币本金", 0, [], now, null) { PrincipalGold = 200, PrincipalChunkLimit = 50 };
        var delivery = Write(secondOwner, (db, tx) => CharacterRepository.DeliverAuctionCustody(db, tx, principal, goldRecipient));
        var again = Write(secondOwner, (db, tx) => CharacterRepository.DeliverAuctionCustody(db, tx, principal, goldRecipient));
        TestCheck.That(delivery.Error == MailboxError.None && again.MailId == delivery.MailId && Mail(secondOwner, delivery.MailId).GoldSource is { Total: 200, Pending: 50, Remaining: 150 }, "金币本金只建一封活跃邮件且同来源防重");
        var rebalanced = Write(secondOwner, (db, tx) => repository.RebalanceAuctionGoldMailsInTransaction(db, tx, secondOwner, second, 30, now));
        var goldMail = Mail(secondOwner, delivery.MailId);
        TestCheck.That(rebalanced && goldMail.GoldSource is { Pending: 30, Remaining: 170 } && goldMail.Gold == 30, "本金下调分封保持总额和原邮件身份");
        var goldClaim = PlanClaim(second, goldMail, 30); var goldResult = Claim(second, goldClaim); second = Load(secondOwner);
        TestCheck.That(goldResult.Accepted && second.Inventory.Gold == 120, "本金领取与下一封创建同事务提交");
        using (var db = storage.Open()) using (var tx = Read(db))
        {
            var page = repository.LoadMailboxInTransaction(db, tx, secondOwner, second.Id, now);
            var active = page.Entries.Single(row => row.GoldSource is { Claimed: 30, Pending: 30, Remaining: 140 });
            TestCheck.That(active.Id != goldMail.Id, "续封只保留一封新活跃本金，旧批次不领新封");
            var denied = Write(secondOwner, (connection, transaction) => repository.ChangeMailStateInTransaction(connection, transaction, secondOwner, second.Id, [active.Id], 0, now));
            TestCheck.That(denied.Error == MailboxError.UnclaimedAssets, "未领本金不能被普通删除吞掉");
            var forced = storage is SqliteAccountDatabase ? repository.ForceDeleteMails(secondOwner, second.Id, [active.Id], now) :
                Write(secondOwner, (connection, transaction) => repository.ForceDeleteMailsInTransaction(connection, transaction, secondOwner, second.Id, [active.Id], now));
            TestCheck.That(forced.Accepted, "强删先终结本金来源再移除邮件状态，外键保持闭合");
        }
        var expiredMail = Write(secondOwner, (db, tx) => CharacterRepository.DeliverMailInTransaction(db, tx, new("expired-" + prefix, goldRecipient, "系统", "过期", 0, [cancelItem], now - 100, now - 1)));
        if (storage is SqliteAccountDatabase) repository.ExpireMailbox(secondOwner, second.Id, now);
        else Write(secondOwner, (db, tx) => { repository.ExpireMailboxInTransaction(db, tx, secondOwner, second.Id, now); return true; });
        TestCheck.That(Mail(secondOwner, expiredMail.MailId).State == 0, "过期回收的附件、UID与邮件状态共同落库");
        var feeRepository = new CharacterRepository(storage);
        var feeFirst = Load(firstOwner);
        var feeSecond = Load(secondOwner);
        var feeTicket = new TradeTicket(new(feeFirst.Id, firstOwner.Generation, 1), new(feeSecond.Id, secondOwner.Generation, 1),
            new(100, []), new(0, []));
        var feePlan = TradeSettlement.Plan(feeFirst, feeSecond, feeTicket)!;
        var charged = feeRepository.CommitPlayerTrade(firstOwner, secondOwner, feeFirst, feeSecond, feeTicket, feePlan);
        TestCheck.That(charged.First.Inventory.Gold == feeFirst.Inventory.Gold - 100 &&
            charged.Second.Inventory.Gold == feeSecond.Inventory.Gold + 97 &&
            Load(firstOwner).Inventory.Gold == charged.First.Inventory.Gold &&
            Load(secondOwner).Inventory.Gold == charged.Second.Inventory.Gold, "双账号交易真实落库并精确收取3%手续费");
    }

    static void Fault(AccountDatabase database, string table, bool create, ushort? second = null, string? key = null)
    {
        using var db = database.Open(); using var command = db.CreateCommand(); string name = "r14_fault_" + table;
        string condition = second is ushort id ? "NEW.id=" + id + " AND NEW.revision>OLD.revision" : key is not null ? "NEW.delivery_key='" + key + "'" : "1=1";
        string operation = second is null ? "INSERT" : "UPDATE";
        command.CommandText = create ? db is SqliteConnection ? "CREATE TRIGGER " + name + " BEFORE " + operation + " ON " + table + " WHEN " + condition + " BEGIN SELECT RAISE(ABORT,'fixture failure'); END" :
            "CREATE TRIGGER " + name + " BEFORE " + operation + " ON " + table + " FOR EACH ROW BEGIN IF " + condition + " THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Fixture failure'; END IF; END" : "DROP TRIGGER " + name;
        command.ExecuteNonQuery();
    }
    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : ((MySqlConnection)db).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    static bool Same(Character left, Character right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    static void RejectDb(Action action, string message)
    { try { action(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException error) when (error.Number == 1644) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
