using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.PcRoom;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterWriteStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "write-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db");
            AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Write fixture required");
                if (fixture.Purpose != "isolated-r95-character-write-tests" ||
                    !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal))
                    throw new InvalidDataException("Explicit isolated write fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            var repository = new CharacterRepository(storage);
            var at = new DateTimeOffset(2026, 10, 29, 7, 0, 0, TimeSpan.FromHours(8));
            var clock = new Clock(at);
            var policy = new BattlePassMissionPolicy("write-" + Guid.NewGuid().ToString("N"), at.AddHours(-1),
                BattlePassMissionTests.Catalog(weeklyGroups: 1, repair: true));
            repository.ConfigureBattlePassMissions(policy, clock);
            Contract(storage, repository, policy, clock);
            if (config is not null)
            {
                TestCheck.That(!File.Exists(control), "显式Maria仓储未创建SQLite对照库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "character_write_passed", Provider = config is null ? "SQLite" : "MariaDB",
            Assertions = TestCheck.Count - before, PublicCreateSaveInventory = true, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository, BattlePassMissionPolicy policy, TimeProvider clock)
    {
        string account = "t" + Guid.NewGuid().ToString("N")[..7];
        new AuthenticationService(new AuthenticationRepository(storage), 100000).Create(account, "write-password");
        var owners = new AccountOwners(); using var owner = owners.Acquire(account, () => { });
        SchemaContract(storage, account);
        NewCharacter Role(string suffix) => new(account + suffix, new Location(1, 0, 10, 20), null)
        {
            CompletedQuests = [1, 2], Skills = [new(5, 1)], ActiveMainQuests = [new(0, 30, 1)],
            Inventory = new([new(0, new(InventoryListType.Main, 121), new(1001, ItemKind.Material, 4)),
                new(0, new(InventoryListType.Main, 3), new(2001, ItemKind.Equipment, 0) { Marker16 = 3719 }),
                new(0, new(InventoryListType.Avatar, 0), new(2002, ItemKind.Avatar, 0)) { Avatar = new() { ClearAvatarId = 2003 } }], Gold: 1000)
        };
        Character Create(NewCharacter role)
        {
            role.Validate();
            return repository.Create(owner, role);
        }
        Character Load(ushort slot) => repository.LoadCharacter(owner, slot);
        Character Commit(Character expected, InventoryPlan plan) => repository.CommitInventory(owner, expected, plan);
        var created = Create(Role("A"));
        var first = Load(created.Slot);
        TestCheck.That(first.Id == created.Id && first.Inventory.Items.All(item => item.Uid > 0) && first.Inventory.Items.Length == 3 &&
            first.CompletedQuests.SequenceEqual(new[] { 1, 2 }) && first.ActiveMainQuests.Single().AcceptanceId != Guid.Empty,
            "建角的目录、任务、学习、初装及详情在同一事务落库");
        var pieces = new EpicPieceCatalog("[piece list]\n2001 3001\n[/piece list]");
        var after = first.Inventory with
        {
            Gold = 900, ReviveCoins = 2, CargoCapacity = 16, AccountCargo = new(0, 8, 20),
            AccountWallet = first.Inventory.AccountWallet.Set(CurrencyKind.Cera, 100),
            AccountSkins = new([3001]), Skins = new([3002], 3002), CubeContract = new(1, 0),
            ItemMakingSkills = first.Inventory.ItemMakingSkills.Set(0, 123), EpicPieces = first.Inventory.EpicPieces.Set(pieces, 0, 12),
            ShopPurchases = [new(1, 1001, true, false, 0, 2), new(1, 1001, false, true, 1, 3)],
            ConsumableStates = [new(0, 1003, 10000, 0, 0)],
            PrivilegeService = new(1, 100, 0, 0, 1, 1, 0, 0),
            Items = first.Inventory.Items.Add(new(0, new(InventoryListType.AccountCargo, 0), new(1002, ItemKind.Material, 7)))
        };
        var plan = new InventoryPlan(first.Inventory, after, "skin_storage_add", overflowItems:
            [new(0, new(InventoryListType.Main, 122), new(1004, ItemKind.Material, 2))]);
        var committed = Commit(first, plan); first = Load(first.Slot);
        TestCheck.That(first.Revision == 1 && first.Inventory.Gold == 900 && first.Inventory.AccountWallet.Get(CurrencyKind.Cera) == 100 &&
            first.Inventory.AccountCargo is { Capacity: 8, Gold: 20, Revision: 1 } && first.Inventory.Items.Length == 4,
            "完整库存、钱包、共享仓和实例UID共同提交");
        TestCheck.That(first.Inventory.AccountSkins.Owned.SequenceEqual(new[] { 3001 }) && first.Inventory.Skins.Selected == 3002 &&
            first.Inventory.ItemMakingSkills.Points[0] == 123 && first.Inventory.EpicPieces.Get(0) == 12 && first.Inventory.ShopPurchases.Length == 2 &&
            first.Inventory.ConsumableStates.Length == 1 && first.Inventory.PrivilegeService == after.PrivilegeService,
            "皮肤、制作、碎片、限购、持续状态和礼遇写入完整回读");
        using (var db = storage.Open()) using (var tx = Read(db))
        {
            TestCheck.That(Count(db, tx, storage, account, "cargo_audit_log") == 1 && Count(db, tx, storage, account, "epic_piece_audit_log") == 1 &&
                Count(db, tx, storage, account, "mailbox_audit_log") == 1, "共享仓、碎片及溢出邮件审计同事务保留");
            TestCheck.That(Scalar(db, tx, "SELECT count(*) FROM mailbox_attachments a JOIN mailbox_messages m ON m.mail_id=a.mail_id WHERE m.recipient_id=@id AND a.item_uid IS NOT NULL", ("@id", first.Id)) == 1,
                "溢出奖励持有真实UID且不进入背包位置");
        }
        var secondCreated = Create(Role("B")); var second = Load(secondCreated.Slot);
        TestCheck.That(second.Inventory.AccountWallet.Get(CurrencyKind.Cera) == 100 && second.Inventory.AccountCargo.Gold == 20 &&
            second.Inventory.EpicPieces.Get(0) == 12 && second.Inventory.AccountSkins.Owned.Contains(3001) && second.Inventory.Items.Any(item => item.Core.ItemId == 1002),
            "同账号连续建角不覆盖共享钱包、仓库、皮肤或图鉴");
        var stable = first; long auditBefore;
        using (var db = storage.Open()) using (var tx = Read(db)) auditBefore = Count(db, tx, storage, account, "currency_audit_log");
        var badAfter = first.Inventory with { Gold = 800, AccountCargo = first.Inventory.AccountCargo with { Gold = 19 } };
        Reject<InvalidDataException>(() => Commit(first, new(first.Inventory, badAfter, "late.invalid", overflowItems:
            [new(0, new(InventoryListType.Main, 123), new(-1, ItemKind.Material, 1))])), "晚失败使整个资产事务回滚");
        first = Load(first.Slot);
        using (var db = storage.Open()) using (var tx = Read(db))
            TestCheck.That(first.Revision == stable.Revision && first.Inventory.Gold == 900 && first.Inventory.AccountCargo.Gold == 20 &&
                Count(db, tx, storage, account, "currency_audit_log") == auditBefore, "晚失败后角色/账号版本、余额和审计均未泄漏");
        var modified = first.Inventory with { AccountSkins = new([3001, 3003]), ItemMakingSkills = first.Inventory.ItemMakingSkills.Set(0, 124),
            PrivilegeService = first.Inventory.PrivilegeService with { ExpiresAt = 200 } };
        first = Commit(first, new(first.Inventory, modified, "skin_storage_add")); first = Load(first.Slot);
        TestCheck.That(first.Inventory.AccountSkins.Owned.Length == 2 && first.Inventory.ItemMakingSkills.Points[0] == 124 && first.Inventory.PrivilegeService.ExpiresAt == 200,
            "已有行upsert更新仍按单行成功处理，普通失败后可恢复");
        Reject<InvalidOperationException>(() => Commit(stable, new(stable.Inventory, stable.Inventory with { Gold = 899 }, "stale")), "旧角色revision不能覆盖已提交资产");
        Reject<InvalidOperationException>(() => Commit(second, new(second.Inventory, second.Inventory with { Gold = 999 }, "stale.shared")), "另一角色的旧共享快照不能覆盖账号资产");
        var saved = repository.Save(owner, first, first.Position with { X = 11 }, first.Return);
        first = Load(first.Slot);
        TestCheck.That(first.Position.X == 11 && first.Revision == saved.Revision && first.Inventory.Gold == 900, "普通位置保存保留资产并推进同角色CAS");
        var equipment = first.Inventory.Items.Single(item => item.Core.Kind == ItemKind.Equipment);
        var repairAfter = first.Inventory with { Items = first.Inventory.Items.Replace(equipment, equipment with { Core = equipment.Core with { Durability = 1 } }) };
        var request = new RepairEquipmentRequest(equipment.Position, -1, 0, false);
        var fact = EquipmentRepairFact.Capture(first.Inventory, repairAfter, request, clock.GetUtcNow(), clock)!;
        first = Commit(first, new(first.Inventory, repairAfter, "storage.repair") { EquipmentRepair = fact }); first = Load(first.Slot);
        using (var db = storage.Open()) using (var tx = Read(db))
            TestCheck.That(Scalar(db, tx, "SELECT count(*) FROM account_battle_pass_source_events WHERE account=@account AND source_kind='equipment_repair'", ("@account", storage.AccountValue(account))) == 1 &&
                Scalar(db, tx, "SELECT sum(current_count) FROM account_battle_pass_mission_progress WHERE account=@account AND season_key=@season", ("@account", storage.AccountValue(account)), ("@season", policy.SeasonKey)) == 2,
                "修理来源及日周任务由同一库存事务首次插入");
        equipment = first.Inventory.Items.Single(item => item.Core.Kind == ItemKind.Equipment);
        repairAfter = first.Inventory with { Items = first.Inventory.Items.Replace(equipment, equipment with { Core = equipment.Core with { Durability = 2 } }) };
        var repeated = EquipmentRepairFact.Capture(first.Inventory, repairAfter, request, clock.GetUtcNow(), clock)! with { Id = fact.Id };
        Reject<InvalidOperationException>(() => Commit(first, new(first.Inventory, repairAfter, "storage.repair") { EquipmentRepair = repeated }), "重复来源必须返回零命中并回滚本次库存");
        first = Load(first.Slot);
        TestCheck.That(first.Inventory.Items.Single(item => item.Uid == equipment.Uid).Core.Durability == 1, "重复来源没有提前保存耐久变化");
        first = Commit(first, new(first.Inventory, repairAfter, "storage.repair") { EquipmentRepair = repeated with { Id = Guid.NewGuid() } }); first = Load(first.Slot);
        using (var db = storage.Open()) using (var tx = Read(db))
            TestCheck.That(Scalar(db, tx, "SELECT sum(current_count) FROM account_battle_pass_mission_progress WHERE account=@account AND season_key=@season", ("@account", storage.AccountValue(account)), ("@season", policy.SeasonKey)) == 3,
                "已有周任务走条件UPDATE，已完成日任务不重复递增");
        var claimAfter = first.Inventory with { Gold = first.Inventory.Gold + 1 };
        var claim = new InventoryPlan(first.Inventory, claimAfter, "pcroom.daily") { PcRoomClaim = new(123, false) };
        first = Commit(first, claim); first = Load(first.Slot);
        Reject<PcRoomAlreadyClaimedException>(() => Commit(first, new(first.Inventory, first.Inventory with { Gold = first.Inventory.Gold + 1 }, "pcroom.daily") { PcRoomClaim = new(123, false) }),
            "同日资格条件不命中时返回零，不能把无变化upsert当成功");
        first = Commit(first, new(first.Inventory, first.Inventory with { Gold = first.Inventory.Gold + 1 }, "pcroom.daily") { PcRoomClaim = new(124, false) });
        var privateRole = Role("P") with { Level = 85, PvpPrivateCreation = new(1, 1, clock.GetUtcNow().ToUnixTimeSeconds()) };
        var pvp = Create(privateRole);
        TestCheck.That(Load(pvp.Slot).PvpPrivate?.RecreateDays == 1, "专用建角的账号资格与账本共享原事务");
        Reject<InvalidOperationException>(() => Create(privateRole with { Name = account + "D" }), "同转职专用角色重复创建被拒绝");
        PublicEntryContract(storage, repository, owner, Load(first.Slot));
    }

    static void PublicEntryContract(AccountDatabase storage, CharacterRepository repository, AccountOwners.Lease owner, Character character)
    {
        TestCheck.That(repository.NameExists(character.Name.ToUpperInvariant()) && repository.List(owner).Any(row => row.Id == character.Id),
            "公开仓储名册与ASCII名称查重读取同一provider");
        var gm = repository.ReadGmProgress(owner.Account, character.Name.ToUpperInvariant());
        TestCheck.That(gm.CharacterId == character.Id && gm.Revision == character.Revision, "GM窄仓储查询保留完整NOCASE角色身份");
        var wishes = new DfoServer.Game.EpicWish.EpicWishList([1001, 1002]);
        TestCheck.That(repository.SaveEpicWish(owner, character, wishes), "公开史诗祈愿提交到显式provider");
        character = repository.LoadCharacter(owner, character.Slot);
        TestCheck.That(character.EpicWishes.Same(wishes) && !repository.SaveEpicWish(owner, character, wishes),
            "二进制JSON祈愿重读完整，零变化不重复保存");
        TestCheck.That(repository.ReadOfficialGuildRank(uint.MaxValue, 202610) == 0 &&
            repository.LoadRevisedBeastBestRecords(owner, character.Id, 1, 0).IsEmpty &&
            repository.LoadRevisedBeastRewardUsage(owner, character.Id, new(20261029, 20261026)).DailyUsed == 0,
            "公会JSON数组与魔兽整数JSON/派生查询在同一provider可执行");
        var online = new DfoServer.GameWorld.OnlineEvents.PcRoomTimePointCatalog(new PvfLib.PcRoomTimePointFile(false, true, 1, 1,
            [new(1, 50001, 1, 4000, true, true)], [new(1, 50001, 1, 1, true)], "ui/fixture.xui", []));
        var now = new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.FromHours(8));
        int day = DfoServer.Game.Events.PcRoomTimePointDay.At(now); var segment = Guid.NewGuid();
        repository.Update(owner, character, segment, [new(day, 1000)], now, online);
        var partial = repository.Update(owner, character, segment, [new(day, 3000)], now, online);
        var qualified = repository.Update(owner, character, segment, [new(day, 4000)], now, online);
        TestCheck.That(partial.Snapshot.Seconds == 3 && partial.Snapshot.QualifiedDays == 0 && qualified.Snapshot.QualifiedDays == 1,
            "同段累计仅加增量，Maria赋值顺序不使合格日提前");
        using (var blocker = storage.Open())
        using (var write = storage.BeginWrite(blocker, "WriteStorage.ImmediateBlocker"))
        {
            Execute(blocker, write.Transaction, "UPDATE characters SET revision=revision WHERE id=@id", ("@id", character.Id));
            int calls = 0, reported = 0;
            var result = SqliteBusyRetry.TryExecuteAsync(() =>
            {
                calls++;
                return Task.FromResult(repository.SaveTownImmediate(owner, character, character.Position with { X = 19 }, character.Return));
            }, CancellationToken.None, (_, attempts) => reported = attempts).GetAwaiter().GetResult();
            TestCheck.That(!result.Completed && calls == (storage is MariaDbAccountDatabase ? 1 : SqliteBusyRetry.MaxAttempts) && reported == calls,
                "即时保存忙锁不提交或永久拒绝，Maria不自动重放整业务");
        }
        var reloaded = repository.LoadCharacterImmediate(owner, character.Slot);
        TestCheck.That(reloaded.Revision == character.Revision && reloaded.Position == character.Position, "失败即时保存不泄漏位置或版本");
        character = repository.SaveTownImmediate(owner, reloaded, reloaded.Position with { X = 19 }, reloaded.Return);
        TestCheck.That(repository.LoadCharacter(owner, character.Slot).Revision == character.Revision && character.Position.X == 19,
            "行锁释放后同账号可再次正常提交即时保存");
        using (var db = storage.Open()) using (var write = storage.BeginWrite(db, "WriteStorage.FullRoster"))
        {
            var occupied = new HashSet<int>();
            using (var query = db.CreateCommand())
            {
                query.Transaction = write.Transaction;
                query.CommandText = "SELECT slot FROM characters WHERE account=@account";
                AccountDatabase.Bind(query, "@account", storage.AccountValue(owner.Account));
                using var reader = query.ExecuteReader();
                while (reader.Read()) occupied.Add(reader.GetInt32(0));
            }
            for (int slot = 0; slot < 62; slot++)
                if (!occupied.Contains(slot))
                    CharacterRepository.InsertDirectory(db, write.Transaction, owner.Account, slot,
                        new(owner.Account + "S" + slot, character.Position, null));
            write.Transaction.Commit();
        }
        ushort otherSlot = character.Slot == 0 ? (ushort)1 : (ushort)0;
        repository.SwapSlots(owner, character.Slot, otherSlot);
        var moved = repository.LoadCharacter(owner, otherSlot);
        TestCheck.That(moved.Id == character.Id && moved.Revision == character.Revision + 2,
            "62格满名册经临时槽原子交换，原角色与版本保持");
        using (var db = storage.Open()) using (var read = Read(db))
            TestCheck.That(Scalar(db, read, "SELECT count(*) FROM characters WHERE account=@account AND slot<0", ("@account", storage.AccountValue(owner.Account))) == 0,
                "交换提交后无临时负槽残留");
    }

    static void SchemaContract(AccountDatabase storage, string account)
    {
        using var db = storage.Open(); using var write = storage.BeginWrite(db, "WriteStorage.Schema");
        var tx = write.Transaction;
        (string Name, object Value)[] values = [("@campaign", account), ("@account", storage.AccountValue(account))];
        Execute(db, tx, "INSERT INTO cash_shop_promotion_rules(campaign,period,realm,promotion_group,rules_version,rules_snapshot) VALUES(@campaign,'source','r','g','v1','{}')", values);
        Execute(db, tx, "INSERT INTO cash_shop_promotion_rules(campaign,period,realm,promotion_group,rules_version,rules_snapshot) VALUES(@campaign,'other','r','g','v1','{}')", values);
        TestCheck.That(Scalar(db, tx, "SELECT count(*) FROM cash_shop_promotion_rules WHERE campaign=@campaign", values) == 2,
            "原非衔接规则的全NULL键不受部分唯一索引限制");
        RejectDb(() => Execute(db, tx, "UPDATE cash_shop_promotion_rules SET rules_version='v2' WHERE campaign=@campaign AND period='source'", values), 1644,
            "已冻结促销规则不可原地修改");
        RejectDb(() => Execute(db, tx, "DELETE FROM cash_shop_promotion_rules WHERE campaign=@campaign AND period='other'", values), 1644,
            "已冻结促销规则不可删除");
        const string successor = "INSERT INTO cash_shop_promotion_rules(campaign,period,realm,promotion_group,rules_version,rules_snapshot,rule_kind,carry_campaign,carry_period,carry_rules_version,carry_realm,carry_group,carry_rules_snapshot) VALUES(@campaign,@period,'r','g','v1','{}',1,@campaign,'source',@version,'r','g','{}')";
        RejectDb(() => Execute(db, tx, successor, ("@campaign", account), ("@period", "bad"), ("@version", "unknown")), 1644,
            "促销衔接必须命中完整原版本与快照");
        Execute(db, tx, successor, ("@campaign", account), ("@period", "next"), ("@version", "v1"));
        RejectDb(() => Execute(db, tx, successor, ("@campaign", account), ("@period", "another"), ("@version", "v1")), 1062,
            "同一促销前驱只能有一个衔接规则");
        RejectDb(() => Execute(db, tx, "INSERT INTO cash_shop_promotion_progress(account,campaign,period,realm,promotion_group,count,revision) VALUES(@account,@campaign,'missing','r','g',0,0)", values), 1452,
            "完整促销作用域复合外键不能错连其它规则期");
        Execute(db, tx, "INSERT INTO server_events(event_id,revision,override_active) VALUES(65535,1,0)");
        RejectDb(() => Execute(db, tx, "UPDATE server_events SET event_id=65536 WHERE event_id=65535"), 1644,
            "整数身份范围在Maria触发器中仍受保护");
        TestCheck.That(Scalar(db, tx, "SELECT count(*) FROM server_events WHERE event_id=65535") == 1,
            "范围拒绝不会破坏原有效身份");
        tx.Rollback();
    }

    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : ((MySqlConnection)db).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    static long Count(DbConnection db, DbTransaction tx, AccountDatabase storage, string account, string table) =>
        Scalar(db, tx, "SELECT count(*) FROM " + table + " WHERE account=@account", ("@account", storage.AccountValue(account)));
    static long Scalar(DbConnection db, DbTransaction tx, string sql, params (string Name, object Value)[] values)
    { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(command, name, value); return Convert.ToInt64(command.ExecuteScalar()); }
    static void Execute(DbConnection db, DbTransaction tx, string sql, params (string Name, object Value)[] values)
    { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(command, name, value); command.ExecuteNonQuery(); }
    static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void RejectDb(Action action, int mariaCode, string message)
    {
        try { action(); }
        catch (MySqlException error) when (error.Number == mariaCode) { TestCheck.That(true, message); return; }
        catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; }
        throw new InvalidOperationException(message);
    }
}
