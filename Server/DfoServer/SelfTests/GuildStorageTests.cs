using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Guilds;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class GuildStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);

    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "guild-storage-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Guild fixture required");
                if (fixture.Purpose != "isolated-r95-guild-storage-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal))
                    throw new InvalidDataException("Explicit isolated guild fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            var repository = new CharacterRepository(control); Contract(storage, repository);
            if (config is null)
            {
                GuildLevelRecoveryTests.RunCore(); GuildDirectoryTests.RunCore(); GuildPanelTests.RunCore(); GuildPresenceTests.RunCore();
                GuildManagementTests.RunCore(); GuildApplicationTests.RunCore(); GuildGovernanceTests.RunCore(); GuildCargoTests.RunCore();
                GuildHallTests.RunCore(); GuildEconomyTests.RunCore(); GuildHongbaoPurchaseTests.RunCore(); GuildHongbaoTests.RunCore();
                GuildRankingTests.RunCore(); GuildAppearanceTests.RunCore(); GuildAttendanceTests.RunCore(); GuildContributionTests.RunCore();
                GuildHallWaitTests.RunCore(); GuildNpcTests.RunCore(); GuildNpcBenefitPersistenceTests.RunCore(); GuildNpcItemCraftTests.RunCore();
                GuildNpcTeraniumCraftTests.RunCore(); GuildTrainingTests.RunCore(); GuildNpcEmblemConsumptionTests.RunCore();
                GuildExperienceGiftTests.RunCore(); GuildDungeonScrollTests.RunCore(); GuildTeleportTests.RunCore(); GuildCommitTests.Run();
            }
            else
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(query.ExecuteScalar()) == 0, "Maria公会事务未写默认SQLite角色库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "guild_storage_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository)
    {
        string token = Guid.NewGuid().ToString("N"), prefix = "g" + token[..7]; long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string Key(int n) => token + n.ToString("x32");
        var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000); var owners = new AccountOwners();
        var leases = Enumerable.Range(0, 4).Select(index => { string account = prefix + index; auth.Create(account, "guild-password"); return owners.Acquire(account, () => { }); }).ToArray();
        try
        {
            T Write<T>(AccountOwners.Lease owner, Work<T> work) => owner.Execute(() =>
            { using var db = storage.Open(); using var write = storage.BeginWrite(db, "GuildStorage.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
            T Query<T>(Func<DbConnection, DbTransaction, T> read)
            { using var db = storage.Open(); using var tx = Read(db); return read(db, tx); }
            void Sql(string sql) { using var db = storage.Open(); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
            long Number(string sql) => Query((db, tx) => { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); });
            Character Load(int index) => Query((db, tx) => CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, tx, leases[index].Account).Single(), tx));
            var location = new Location(1, 0, 10, 20);
            var item = new ItemCore(6100001, ItemKind.Material, 100) { Extension27 = 123, Extension35 = 456 };
            var characters = leases.Select((owner, index) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) =>
            { commit = true; return repository.CreateInTransaction(db, tx, owner, new(prefix + "C" + index, location, location) { Inventory = new([new(0, new(InventoryListType.Main, 121), item)], Gold: 1000) }); })).ToArray();
            GuildManagementIdentity Actor(int index) => new(null!, leases[index], characters[index].Id, characters[index].Name, 1, new(1, 1), () => leases[index].IsCurrent);
            GuildCargoActor CargoActor(int index) => new(leases[index], characters[index], 1, () => leases[index].IsCurrent);
            GuildManagementState State(int index) => Query((db, tx) => repository.ReadGuildManagementInTransaction(db, tx, leases[index], characters[index].Id))!;
            GuildCreatePlan Plan(int index, string suffix, ushort invitee = 0) => new(prefix + suffix, prefix + suffix, 100, now,
                new(characters[index].Inventory, characters[index].Inventory with { Gold = 900 }, "guild_create"), invitee);
            GuildCreateResult Create(int index, GuildCreatePlan plan) => Write(leases[index], (DbConnection db, DbTransaction tx, out bool commit) => repository.CreateGuildInTransaction(db, tx, out commit, leases[index], characters[index], plan));
            var firstPlan = Plan(0, "One", characters[1].Id);
            Fault(storage, "guild_members", true);
            try { RejectDb(() => Create(0, firstPlan), "建会成员晚失败回滚扣费和公会行"); } finally { Fault(storage, "guild_members", false); }
            TestCheck.That(Load(0).Inventory.Gold == 1000 && Query((db, tx) => repository.GuildOfInTransaction(db, tx, characters[0].Id)) is null, "失败建会没有泄漏金币、版本或会籍");
            var created = Create(0, firstPlan); characters[0] = Load(0); characters[1] = Load(1);
            var other = Create(2, Plan(2, "Two")); characters[2] = Load(2);
            TestCheck.That(created.Error == GuildCreateError.None && other.Error == GuildCreateError.None && State(0).Members.Length == 2 && characters[0].Inventory.Gold == 900, "建会扣费、双方会籍和自增ID同事务保留");
            TestCheck.That(Query((db, tx) => repository.GuildMembershipOfInTransaction(db, tx, characters[0].Id) is not null &&
                repository.FindApplicationGuildInTransaction(db, tx, firstPlan.Name) is not null &&
                repository.ReadGuildExperienceMembershipInTransaction(db, tx, Actor(0)) is not null &&
                repository.ReadGuildHallWaitMembershipInTransaction(db, tx, Actor(0)) is not null), "公会四个简短读取入口沿用外层事务，不丢失当前快照");
            TestCheck.That(Create(3, firstPlan with { Inventory = Plan(3, "One").Inventory }).Error == GuildCreateError.NameTaken && Load(3).Inventory.Gold == 1000, "重名拒绝不扣款且不锁住后续操作");
            TestCheck.That(Query((db, tx) => repository.FindPermitTargetInTransaction(db, tx, characters[1].Name.ToUpperInvariant()))?.Account == leases[1].Account &&
                Query((db, tx) => repository.FindGuildManagementTargetInTransaction(db, tx, characters[1].Name.ToUpperInvariant()))?.Id == characters[1].Id, "角色查找保留ASCII NOCASE和二进制账号身份");
            TestCheck.That(Query((db, tx) => repository.SearchGuildsInTransaction(db, tx, new(0, "one"))).Guilds.Any(g => g.Id == created.GuildId), "公会搜索仅ASCII折叠并保留分页计数");
            var secondBefore = State(2);
            GuildManagementCommit Notice(int index, string text) => Write(leases[index], (DbConnection db, DbTransaction tx, out bool commit) => repository.ChangeGuildManagementInTransaction(db, tx, out commit, Actor(index), new(GuildManagementAction.Notice, null, text), now));
            var changed = Notice(0, "迁移公告");
            TestCheck.That(changed.Success && changed.Revision == 1 && State(0).Revision == 1 && State(2).Revision == secondBefore.Revision, "首次TouchManagement返回正确版本且不更新另一公会");
            TestCheck.That(Notice(0, "第二条公告").Revision == 2 && State(2).Revision == secondBefore.Revision, "既有公会版本更新有guild条件且只递增一次");
            TestCheck.That(!Notice(1, "无权限").Success && Notice(0, "权限拒绝后恢复").Success, "普通权限拒绝后合法请求继续");
            var governance = Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.ChangeGuildGovernanceInTransaction(db, tx, out commit, Actor(0), new(GuildGovernanceAction.RolePermissions, Grade: 4, Permissions: 32768), now));
            TestCheck.That(governance.Success && State(1).Permissions == 32768, "公会职位upsert保持成员权限与版本");
            GuildCargoView Cargo(int index) => Write(leases[index], (DbConnection db, DbTransaction tx, out bool commit) => repository.ReadGuildCargoInTransaction(db, tx, out commit, CargoActor(index), true)).View!;
            var cargo = Cargo(0); long sourceUid = characters[0].Inventory.Items.Single().Uid;
            string seedCore = JsonSerializer.Serialize(item).Replace("'", "''", StringComparison.Ordinal);
            Sql("INSERT INTO guild_cargo_history(guild_id,created_at_unix,kind,name,item_core,moved_count) VALUES" +
                string.Join(",", Enumerable.Range(0, 55).Select(_ => $"({created.GuildId},{now},1,'seed','{seedCore}',1)")) +
                $",({other.GuildId},{now},1,'other','{seedCore}',1)");
            var request = new GuildCargoRequest(true, InventoryListType.Main, 121, 0, item.ItemId, 100);
            var template = new ItemTemplate(item.ItemId, item.Kind, 0, 0, 0, 10000, 0, 0, 0, "[free]", ushort.MaxValue, 0, "Cargo item");
            TestCheck.That(GuildCargoRules.Plan(characters[0], cargo, request, template with { AttachType = "[trade]" },
                true, now, 56).Error != 0, "普通可交易物品不满足公会仓存入资格");
            var deposit = GuildCargoRules.Plan(characters[0], cargo, request, template, true, now, 56);
            GuildCargoCommit Deposit() => Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitGuildCargoInTransaction(db, tx, out commit, CargoActor(0), deposit, Key(1), now));
            Fault(storage, "guild_cargo_receipts", true);
            try { RejectDb(() => Deposit(), "仓库回执晚失败回滚UID转移、位置、历史和版本"); } finally { Fault(storage, "guild_cargo_receipts", false); }
            TestCheck.That(Load(0).Inventory.Items.Single().Uid == sourceUid && Cargo(0).Items.IsEmpty && Cargo(0).Revision == 0, "晚失败后原物品完整保留并能重新提交");
            var stored = Deposit(); characters[0] = Load(0);
            TestCheck.That(stored.Success && stored.View!.Items.Single().Uid == sourceUid && stored.View.Items.Single().Core == item && characters[0].Inventory.Items.IsEmpty, "整件入公会仓保持中央UID和全部核心字段");
            TestCheck.That(Number($"SELECT count(*) FROM guild_cargo_history WHERE guild_id={created.GuildId}") == 50 && Number($"SELECT count(*) FROM guild_cargo_history WHERE guild_id={other.GuildId}") == 1, "仓库历史仅保留本公会最新50条且不删除其它公会");
            var replay = Deposit(); TestCheck.That(replay is { Success: true, Replayed: true } && Cargo(0).Items.Length == 1, "仓库精确回放不重复转移或增加版本");
            var withdraw = GuildCargoRules.Plan(characters[1], Cargo(1), new(false, InventoryListType.Main, 0, 0, item.ItemId, 100), template, true, now, 56);
            var taken = Write(leases[1], (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitGuildCargoInTransaction(db, tx, out commit, CargoActor(1), withdraw, Key(2), now)); characters[1] = Load(1);
            TestCheck.That(taken.Success && Cargo(0).Items.IsEmpty && characters[1].Inventory.Items.Sum(i => i.Core.Count) == 200, "跨账号领取公会共享实例与角色资产原子提交");
            bool attendance = Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.ObserveGuildAttendanceInTransaction(db, tx, out commit, leases[0], characters[0].Id, now));
            TestCheck.That(attendance && !Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.ObserveGuildAttendanceInTransaction(db, tx, out commit, leases[0], characters[0].Id, now)) && Query((db, tx) => repository.ReadGuildAttendanceInTransaction(db, tx, leases[0], characters[0].Id, now))!.Members.Length == 1, "出勤INSERT SELECT去重并保留真实会籍");
            var contribution = Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.ObserveGuildContributionInTransaction(db, tx, out commit, Actor(0), GuildContributionSource.Login, now));
            TestCheck.That(contribution.Success && Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.ObserveGuildContributionInTransaction(db, tx, out commit, Actor(0), GuildContributionSource.Login, now)).Success, "每日贡献来源去重与重放保持版本");
            TestCheck.That(Query((db, tx) => repository.ReadGuildPanelInTransaction(db, tx, leases[0], characters[0].Id)) is not null && Query((db, tx) => repository.ReadGuildRankingInTransaction(db, tx, now)) is not null, "公会面板与排行榜派生表查询可执行");
            Sql($"DELETE FROM character_pvp_ratings WHERE character_id={characters[0].Id}");
            Sql($"INSERT INTO character_pvp_ratings(character_id,account,revision,state_json) VALUES({characters[0].Id},'{leases[0].Account}',1,'{{\"Experience\":42}}')");
            int RankingExperience() => Query((db, tx) => repository.ReadGuildRankingInTransaction(db, tx, now)).Facts.Single(g => g.Id == created.GuildId).Members.Single(m => m.Id == characters[0].Id).PvpExperience;
            TestCheck.That(RankingExperience() == 42, "排行榜JSON整数经验保留原数值");
            Sql($"UPDATE character_pvp_ratings SET state_json='{{\"Experience\":null}}' WHERE character_id={characters[0].Id}");
            TestCheck.That(RankingExperience() == -1, "排行榜JSON null和缺失行均保留原负一缺省");
            Sql($"DELETE FROM character_pvp_ratings WHERE character_id={characters[0].Id}");
            Sql($"UPDATE guilds SET level=10,experience=1010,public_funds=100000,guild_crystal=10000 WHERE guild_id={created.GuildId}");
            var npcs = GuildNpcTests.Synthetic(); var parameters = GuildParameterTests.Synthetic();
            GuildNpcCommit Upgrade(int key) => Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.ChangeGuildNpcInTransaction(db, tx, out commit, Actor(0), npcs, 1, GuildNpcCatalog.Guardian, 0, Key(key), now));
            Fault(storage, "guild_npc_receipts", true);
            try { RejectDb(() => Upgrade(3), "NPC升级回执晚失败回滚共享资金和状态"); } finally { Fault(storage, "guild_npc_receipts", false); }
            var upgrade = Upgrade(3);
            TestCheck.That(upgrade.Success && Upgrade(3).Replayed, "NPC升级恢复后成功且回执不二次扣费");
            var completed = Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.CompleteGuildNpcUpgradesInTransaction(db, tx, out commit, npcs, parameters, now + 86400));
            TestCheck.That(completed.Any(s => s.Npcs.Any(n => n.NpcId == GuildNpcCatalog.Guardian && n.Level == 2)), "NPC到期完成保持条件更新与等级");
            var content = new GuildContentDefinition(201, 7, 1, -1, 1, 0, 0, 10);
            GuildEconomyCommit Purchase() => Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.PurchaseGuildContentInTransaction(db, tx, out commit, Actor(0), content, Key(4), now, 56));
            long funds = Number($"SELECT public_funds FROM guilds WHERE guild_id={created.GuildId}");
            Fault(storage, "guild_economy_receipts", true);
            try { RejectDb(() => Purchase(), "公会福利回执晚失败回滚资金、福利与积分历史"); } finally { Fault(storage, "guild_economy_receipts", false); }
            TestCheck.That(Number($"SELECT public_funds FROM guilds WHERE guild_id={created.GuildId}") == funds && Number($"SELECT count(*) FROM guild_benefits WHERE guild_id={created.GuildId} AND type=7") == 0, "公会福利晚失败没有半笔资金或福利");
            TestCheck.That(Purchase().Success && Purchase().Replayed && Number($"SELECT public_funds FROM guilds WHERE guild_id={created.GuildId}") == funds - 10 && Query((db, tx) => repository.ReadGuildMileageHistoryInTransaction(db, tx, leases[0], characters[0].Id)).Length == 1, "公会福利购买和积分历史同事务，回放不二次扣费");
            var applicant = Write(leases[3], (DbConnection db, DbTransaction tx, out bool commit) => repository.ApplyToGuildInTransaction(db, tx, out commit, Actor(3), firstPlan.Name, "申请", 1, () => now, 300));
            TestCheck.That(applicant.Error == 0, "公会申请写入真实目录与容量判据");
            var approval = Write(leases[0], (DbConnection db, DbTransaction tx, out bool commit) => repository.DecideGuildApplicationInTransaction(db, tx, out commit, Actor(0), characters[3].Id, 1, true, () => now, 300));
            TestCheck.That(approval.Error == 0 && State(0).Members.Any(m => m.Id == characters[3].Id), "申请审批解码二进制账号并在同事务加入成员");
            string Craft(int key, int state) => "INSERT INTO character_guild_npc_item_crafts(craft_id,character_id,guild_id,joined_at,npc_id,benefit_id,deadline,item_core,state,mail_id) VALUES" +
                $"('{Key(key)}',{characters[0].Id},{created.GuildId},{now},400001061,1,{now + 60},'{seedCore}',{state},0)";
            Sql(Craft(101, 0));
            RejectConstraint(() => Sql(Craft(102, 0)), 1062, "个人制作活跃部分唯一索引拒绝同角色同NPC的第二在途记录");
            Sql(Craft(103, 2)); Sql(Craft(104, 2));
            TestCheck.That(Number($"SELECT count(*) FROM character_guild_npc_item_crafts WHERE character_id={characters[0].Id}") == 3, "结束的个人制作记录仍允许保留多条历史");
            RejectConstraint(() => Sql($"INSERT INTO guild_npc_training_receipts(request_id,selection) VALUES('{Key(105)}','[]')"), 1452, "训练选择回执不能引用不存在的父回执");
            Sql($"DELETE FROM character_guild_npc_item_crafts WHERE character_id={characters[0].Id}");
            TestCheck.That(State(2).Revision == secondBefore.Revision, "整批公会资产、贡献、NPC和申请未修改另一公会版本");
            var runtime = new CharacterRepository(storage);
            uint guildId = checked((uint)created.GuildId);
            TestCheck.That(runtime.ReadGuildAttendanceCount(guildId, now) == 1 &&
                runtime.ReadGuildAttendanceCount(guildId, now - 1) == 0, "公会人数只计当前会籍与截止前出勤");
            long cargoRevision = Cargo(0).Revision;
            TestCheck.That(runtime.RaiseGuildCargoCapacity(56).Length > 0 && Cargo(0).Capacity == 56 &&
                Cargo(0).Revision == cargoRevision + 1 && runtime.RaiseGuildCargoCapacity(56).Length == 0 &&
                Cargo(0).Revision == cargoRevision + 1, "启动扩展公会仓容量只递增一次");
            var leader = new GuildTeleportPeer(Actor(1), 0, _ => { }, (_, _) => Task.CompletedTask, 0);
            var follower = new GuildTeleportPeer(Actor(0), 1, _ => { }, (_, _) => Task.CompletedTask, 0);
            var leadBefore = Load(1);
            var followBefore = Load(0);
            var target = new Location(2, 0, 30, 40);
            var stack = leadBefore.Inventory.Items[0];
            var after = leadBefore.Inventory with
                { Items = leadBefore.Inventory.Items.Replace(stack, stack with { Core = stack.Core with { Value = stack.Core.Count - 1 } }) };
            var expense = new InventoryPlan(leadBefore.Inventory, after, "guild_teleport_coin", new(leadBefore));
            var entitlement = runtime.ReadGuildTeleportEntitlement(leases[1], leadBefore.Id)!;
            var plan = new GuildTeleportCommitPlan(Key(106), entitlement, leader,
                [new(leader, leadBefore, target, location), new(follower, followBefore, target, location)],
                () => true, Source: 5, LeaderInventory: expense);
            Fault(storage, "guild_teleport_receipts", true);
            try { RejectDb(() => runtime.CommitGuildTeleport(plan), "传送回执晚失败整组回滚"); }
            finally { Fault(storage, "guild_teleport_receipts", false); }
            TestCheck.That(Load(0).Position == followBefore.Position && Load(1).Position == leadBefore.Position &&
                Load(1).Inventory.Items.SequenceEqual(leadBefore.Inventory.Items), "晚失败不保留扣币或半队传送");
            TestCheck.That(runtime.CommitGuildTeleport(plan).Success && Load(0).Position == target && Load(1).Position == target &&
                Load(1).Inventory.Items.SequenceEqual(after.Items) && Load(1).Revision == leadBefore.Revision + 1 &&
                runtime.ReadGuildTeleportEntitlement(leases[1], leadBefore.Id) == entitlement,
                "带费用组队传送同事务扣资产和落点，并保留公会福利次数");
            TestCheck.That(runtime.CommitGuildTeleport(plan).Replayed && Load(1).Inventory.Items.SequenceEqual(after.Items),
                "原传送回执重放不重复扣费");
            if (storage is SqliteAccountDatabase)
            {
                var gm = repository.ReadGmSocial(leases[0].Account, characters[0].Name);
                var renamed = repository.SetGmGuild(leases[0], gm, gm.Guild! with { Name = prefix + "GM", Level = 1 });
                TestCheck.That(renamed.Guild!.Name == prefix + "GM", "既有SQLite GM公会改名调用共享查重器仍能正确绑定参数");
            }
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : ((MySqlConnection)db).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    static void Fault(AccountDatabase storage, string table, bool create)
    {
        using var db = storage.Open(); using var command = db.CreateCommand(); string name = "r15_fault_" + table;
        command.CommandText = create ? db is SqliteConnection ? $"CREATE TRIGGER {name} BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'fixture failure'); END" :
            $"CREATE TRIGGER {name} BEFORE INSERT ON {table} FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Fixture failure'" : "DROP TRIGGER " + name;
        command.ExecuteNonQuery();
    }
    static void RejectDb(Action action, string message)
    { try { action(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException error) when (error.Number == 1644) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void RejectConstraint(Action action, int mariaCode, string message)
    { try { action(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException error) when (error.Number == mariaCode) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
