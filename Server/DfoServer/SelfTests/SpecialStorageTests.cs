using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Guild;
using DfoServer.Game.ImperialArena;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class SpecialStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);
    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count; string root = Path.Combine(Path.GetTempPath(), "special-storage-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Special fixture required");
                if (fixture.Purpose != "isolated-r95-special-storage-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal)) throw new InvalidDataException("Explicit isolated special fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            var rewardItems = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
            var dungeon = GuildDungeonProgressTests.Fixture();
            var templates = dungeon.Find(101)!.Rewards.Select(r => r.ItemId).Append(dungeon.RepeatRewardItem).Distinct()
                .Select(id => new ItemTemplate(id, ItemKind.Material, 0, 0, 0, 10000, 0, 0, 0, "[trade]", ushort.MaxValue, 0, "fixture"))
                .Append(new(987656, ItemKind.Consumable, 0, 1, 0, 1000, 0, 2, 1, "[trade]", ushort.MaxValue, 0, "fixture"));
            rewardItems.PrefillTemplates(templates.Select(t => KeyValuePair.Create(t.Id, t)));
            Contract(storage, new CharacterRepository(control, rewardItems: rewardItems));
            if (config is null)
            {
                GuildDungeonProgressTests.RunCore(); GuildDungeonScrollTests.RunCore(); RaidQuotaEpochTests.RunCore();
                EvildomWarRecoverySchemaTests.RunCore();
            }
            else
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var command = db.CreateCommand(); command.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(command.ExecuteScalar()) == 0, "特殊玩法Maria事务未写默认SQLite角色库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "special_storage_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository)
    {
        string token = Guid.NewGuid().ToString("N"), prefix = "s" + token[..7]; var now = DateTimeOffset.UtcNow; long unix = now.ToUnixTimeSeconds();
        string Key(int n) => token + n.ToString("x32");
        var authentication = new AuthenticationService(new AuthenticationRepository(storage), 100000); var owners = new AccountOwners();
        var leases = Enumerable.Range(0, 2).Select(i => { string name = prefix + i; authentication.Create(name, "special-password"); return owners.Acquire(name, () => { }); }).ToArray();
        try
        {
            T Write<T>(int i, Work<T> work) => leases[i].Execute(() =>
            { using var db = storage.Open(); using var write = storage.BeginWrite(db, "SpecialStorage.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
            T Query<T>(Func<DbConnection, DbTransaction, T> read)
            { using var db = storage.Open(); using var tx = Read(db); return read(db, tx); }
            void Sql(string sql, params (string Name, object Value)[] values)
            { using var db = storage.Open(); using var command = db.CreateCommand(); command.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(command, name, value); command.ExecuteNonQuery(); }
            long Number(string sql) => Query((db, tx) => { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); });
            Character Load(int i) => Query((db, tx) => CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, tx, leases[i].Account).Single(), tx));
            var location = new Location(1, 0, 10, 20); var slot = new InventorySlot(InventoryListType.Main, 68);
            var roles = leases.Select((owner, i) => Write(i, (DbConnection db, DbTransaction tx, out bool commit) =>
            { commit = true; return repository.CreateInTransaction(db, tx, owner, new(prefix + i, location, location) { Inventory = new([new(0, slot, new(987656, ItemKind.Consumable, 3))], Gold: 1000) }); })).ToArray();
            var plan = new GuildCreatePlan(prefix, prefix, 10, unix, new(roles[0].Inventory, roles[0].Inventory with { Gold = 990 }, "guild_create"), roles[1].Id);
            var guild = Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.CreateGuildInTransaction(db, tx, out commit, leases[0], roles[0], plan)); roles[0] = Load(0); roles[1] = Load(1);
            TestCheck.That(guild.Error == GuildCreateError.None, "特殊玩法夹具通过真实建会参与者登记会籍");
            GuildManagementIdentity Actor(int i) => new(null!, leases[i], roles[i].Id, roles[i].Name, 1, new(1, 1), () => leases[i].IsCurrent);
            var catalog = GuildDungeonProgressTests.Fixture();
            var membership = Query((db, tx) => repository.ReadGuildDungeonScrollMembershipInTransaction(db, tx, Actor(0)))!;
            TestCheck.That(membership.GuildId == guild.GuildId && Query((db, tx) => repository.PrepareGuildDungeonEntryInTransaction(db, tx, leases[0], roles[0].Id, 101, catalog)) is not null, "公会副本准入读取复用真实会籍和同一事务");
            var template = new ItemTemplate(987656, ItemKind.Consumable, 0, 1, 0, 1000, 0, 2, 1, "[trade]", ushort.MaxValue, 0, "fixture");
            var source = roles[0].Inventory.Find(slot)!; var deletion = InventoryDeleteService.Plan(roles[0].Inventory, slot, source.Core.Value, 1);
            var scroll = new GuildDungeonScrollPlan(roles[0], source, new(template, 101, 1), new(roles[0].Inventory, deletion.Plan!.After, "guild_dungeon_scroll", new(roles[0], requirePosition: true)), membership);
            GuildDungeonScrollCommit Scroll() => Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitGuildDungeonScrollInTransaction(db, tx, out commit, Actor(0), scroll, catalog, Key(1), unix));
            Fault(storage, "guild_dungeon_scroll_receipts", "INSERT", true);
            try { RejectDb(() => Scroll(), "卷轴末段回执失败回滚消耗、净化值与版本"); } finally { Fault(storage, "guild_dungeon_scroll_receipts", "INSERT", false); }
            TestCheck.That(Load(0).Inventory.Find(slot)!.Core.Value == 3 && Number($"SELECT count(*) FROM guild_dungeon_progress WHERE guild_id={guild.GuildId}") == 0, "卷轴失败后保留原实例、数量和原进度");
            var consumed = Scroll(); roles[0] = Load(0);
            TestCheck.That(consumed.Success && roles[0].Inventory.Find(slot) is { Core.Value: 2 } remaining && remaining.Uid == source.Uid, "卷轴提交只消耗一份且保持源UID");
            TestCheck.That(Scroll().Replayed && Query((db, tx) => repository.ReplayGuildDungeonScrollInTransaction(db, tx, Actor(0), Key(1), slot.Index, unix)) is { Replayed: true }, "卷轴原回执精确回放不二次消耗");
            PreparedDungeonSettlement Prepared(int i, Guid instance)
            {
                var fact = new DungeonClearFact(new(roles[i].Id, 0, 1, instance, 1), 101, [Guid.NewGuid()]);
                var pending = new PreparedDungeonSettlement(fact, [], new(0, 0, 0, 0, "fixture", "fixture"), 1);
                var definition = catalog.Find(101)!;
                var reward = new GuildDungeonClearReward(101, definition.Rewards.Select(r => new GuildDungeonRewardChoice(r, new(r.ItemId, ItemKind.Material, r.Amount))).ToImmutableArray(), unix,
                    new(catalog.RepeatRewardItem, ItemKind.Material, catalog.RepeatRewardAmount));
                pending.FreezeGuildContribution([new(roles[0].Id, (uint)guild.GuildId, unix), new(roles[1].Id, (uint)guild.GuildId, unix)], GuildContributionSource.GuildDungeon, catalog, reward);
                return pending;
            }
            var clear = Prepared(0, Guid.NewGuid());
            GuildDungeonProgress? Clear() => Write(0, (DbConnection db, DbTransaction tx, out bool commit) => { var result = repository.CommitGuildDungeonProgress(db, tx, clear, unix); commit = true; return result; });
            Fault(storage, "guild_dungeon_clear_receipts", "INSERT", true);
            try { RejectDb(() => Clear(), "通关回执晚失败回滚历史次数和有效次数"); } finally { Fault(storage, "guild_dungeon_clear_receipts", "INSERT", false); }
            TestCheck.That(Number($"SELECT clear_count FROM guild_dungeon_progress WHERE guild_id={guild.GuildId} AND dungeon_id=101") == 1, "失败通关不留下半份净化进度");
            TestCheck.That(Clear() is not null && Clear() is not null && Number($"SELECT clear_count FROM guild_dungeon_progress WHERE guild_id={guild.GuildId} AND dungeon_id=101") == 2, "同一真实实例每公会仅累计一次");
            var sharedInstance = Guid.NewGuid(); var first = Prepared(0, sharedInstance); var peer = Prepared(1, sharedInstance);
            var delivered = Write(0, (DbConnection db, DbTransaction tx, out bool commit) => { var result = repository.CommitGuildDungeonReward(db, tx, leases[0], roles[0], first, unix); repository.CommitGuildDungeonProgress(db, tx, first, unix); commit = true; return result; });
            var peerDelivery = Write(1, (DbConnection db, DbTransaction tx, out bool commit) => { var result = repository.CommitGuildDungeonReward(db, tx, leases[1], roles[1], peer, unix); commit = true; return result; });
            long ratios = Number($"SELECT count(DISTINCT reward_json) FROM guild_dungeon_reward_receipts WHERE guild_id={guild.GuildId} AND instance_id='{sharedInstance:N}'");
            TestCheck.That(delivered.Delivery is not null && peerDelivery.Delivery is not null && ratios == 1 &&
                Load(0).Inventory.Items.Any(i => i.Core.ItemId == catalog.Find(101)!.Rewards[0].ItemId) && Load(1).Inventory.Items.Any(i => i.Core.ItemId == catalog.Find(101)!.Rewards[0].ItemId), "同会同实例后续成员复用首人的JSON整数奖励比例，原完整奖励实际入包");
            Sql($"UPDATE guild_dungeon_progress SET clear_count=4294967295 WHERE guild_id={guild.GuildId} AND dungeon_id=101; UPDATE guild_dungeon_effective_progress SET decay_anchor_unix={unix + 100} WHERE guild_id={guild.GuildId} AND dungeon_id=101");
            var saturated = Prepared(0, Guid.NewGuid());
            Write(0, (DbConnection db, DbTransaction tx, out bool commit) => { var result = repository.CommitGuildDungeonProgress(db, tx, saturated, unix); commit = true; return result; });
            TestCheck.That(Number($"SELECT clear_count FROM guild_dungeon_progress WHERE guild_id={guild.GuildId} AND dungeon_id=101") == uint.MaxValue && Number($"SELECT decay_anchor_unix FROM guild_dungeon_effective_progress WHERE guild_id={guild.GuildId} AND dungeon_id=101") == unix + 100, "标量LEAST/GREATEST保留历史饱和与单调衰减锚点");

            Sql($"INSERT INTO character_fatigue(character_id,account,used,maximum,used_maximum,remaining,context_auxiliary,selection_auxiliary) VALUES({roles[0].Id},'{leases[0].Account}',30,100,100,70,0,0)"); roles[0] = Load(0);
            Guid battle = Guid.NewGuid(), oldToken = Guid.NewGuid(), newToken = Guid.NewGuid();
            var view = new EvildomWarView(battle, 0, 0, now.AddMinutes(5), [new(1001, 0, 0, 0), new(1002, 0, 1, 0), new(1003, 0, 2, 0), new(1004, 0, 3, 0), new(1005, 1, 0, 3)]) { StartedAt = now };
            var checkpoint = new EvildomWarCheckpoint(view); checkpoint.Validate();
            var payment = new EvildomWarPayment(new(roles[0].Id, 0, 1, Guid.NewGuid(), 1), 0, QuestCycle.Day(now), 1001, new(10, 20), new(30, 0), 10, 10);
            Sql("INSERT INTO evildom_war_battles(battle_id,revision,deadline,checkpoint_json) VALUES(@battle,0,@deadline,@json)", ("@battle", battle.ToString("N")), ("@deadline", view.Deadline.ToUnixTimeSeconds()), ("@json", JsonSerializer.Serialize(checkpoint)));
            Sql($"INSERT INTO character_evildom_war_seats(character_id,account,battle_id,binding_token,state,reconnect_until,payment_json,latest_instance) VALUES({roles[0].Id},@account,@battle,@token,0,NULL,@json,@instance)", ("@account", leases[0].Account), ("@battle", battle.ToString("N")), ("@token", oldToken.ToString("N")), ("@json", JsonSerializer.Serialize(payment)), ("@instance", payment.FirstRun.InstanceId.ToString("N")));
            var recovery = Query((db, tx) => repository.LoadEvildomWarRecoveryInTransaction(db, tx, leases[0], roles[0].Id, now))!;
            TestCheck.That(recovery.BindingToken == oldToken && recovery.Payment == payment, "战役恢复读取完整冻结支付与绑定身份");
            TestCheck.That(Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.ClaimEvildomWarSeatInTransaction(db, tx, out commit, leases[0], roles[0].Id, recovery, newToken, now)) && !Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.ClaimEvildomWarSeatInTransaction(db, tx, out commit, leases[0], roles[0].Id, recovery, Guid.NewGuid(), now)), "席位CAS只接受旧绑定一次，过期绑定不能抢回新席位");
            var after = new EvildomWarCheckpoint(view with { Revision = 1 });
            Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitEvildomWarCheckpointInTransaction(db, tx, out commit, leases[0], roles[0].Id, newToken, view, after));
            Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.DisconnectEvildomWarSeatInTransaction(db, tx, out commit, leases[0], roles[0].Id, battle, oldToken, now.AddSeconds(1)));
            TestCheck.That(Query((db, tx) => repository.LoadEvildomWarRecoveryInTransaction(db, tx, leases[0], roles[0].Id, now)) is { ReconnectUntil: null, Checkpoint.View.Revision: 1 }, "旧连接断线不能修改新绑定，检查点只沿原战役版本推进");
            Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.DisconnectEvildomWarSeatInTransaction(db, tx, out commit, leases[0], roles[0].Id, battle, newToken, now.AddSeconds(1)));
            Sql($"INSERT INTO character_dungeon_incount(character_id,account,dungeon,day,daily_used,week,weekly_used) VALUES({roles[0].Id},'{leases[0].Account}',1001,10,1,20,1); INSERT INTO character_weekly_dungeon(character_id,account,week,slot,used) VALUES({roles[0].Id},'{leases[0].Account}',30,0,0)");
            EvildomWarRefund Refund() => Write(0, (DbConnection db, DbTransaction tx, out bool commit) => repository.RefundExpiredEvildomWarSeatsInTransaction(db, tx, out commit, leases[0], roles[0], now.AddSeconds(2)));
            Fault(storage, "characters", "UPDATE", true, "NEW.id=" + roles[0].Id);
            try { RejectDb(() => Refund(), "退票最终版本写入失败回滚席位、疲劳和日周计数"); } finally { Fault(storage, "characters", "UPDATE", false); }
            TestCheck.That(Load(0).Fatigue!.Used == 30 && Number($"SELECT daily_used FROM character_dungeon_incount WHERE character_id={roles[0].Id} AND dungeon=1001") == 1, "退票晚失败仍保留整份原支付");
            var refunded = Refund(); roles[0] = Load(0);
            TestCheck.That(refunded.Seats == 1 && roles[0].Fatigue is { Used: 20, Remaining: 80 } && Number($"SELECT weekly_used FROM character_dungeon_incount WHERE character_id={roles[0].Id} AND dungeon=1001") == 0 && Number($"SELECT used FROM character_weekly_dungeon WHERE character_id={roles[0].Id} AND week=30") == 0, "退票原子恢复支付，日周值饱和至零");
            TestCheck.That(Refund().Seats == 0 && Query((db, tx) => repository.LoadEvildomWarRecoveryInTransaction(db, tx, leases[0], roles[0].Id, now)) is null, "补偿席位只能消费一次，不复活已退席位");
            int day = ImperialArenaPeriod.At(now).Day;
            Sql($"INSERT INTO account_imperial_arena_days(account,day,mode,hard_round) VALUES('{leases[0].Account}',{day},1,2),('{leases[1].Account}',{day},1,3)");
            var reset = Write(0, (DbConnection db, DbTransaction tx, out bool commit) => { var result = CharacterRepository.ResetRewardLimitsInTransaction(db, tx, leases[0], now); commit = true; return result; });
            TestCheck.That(reset.ImperialDayRows == 1 && Number($"SELECT day FROM account_imperial_arena_days WHERE account='{leases[0].Account}'") > 100000000 && Number($"SELECT day FROM account_imperial_arena_days WHERE account='{leases[1].Account}'") == day, "配额MAX嵌套查询正确归档本账号且不改其它账号历史");
            byte[] marker = Guid.NewGuid().ToByteArray()[..5];
            Sql("INSERT INTO account_adventure_weekly_config(account,slots) VALUES(NULL,@slots),(NULL,@slots)", ("@slots", marker));
            Sql("DELETE FROM account_adventure_weekly_config WHERE account IS NULL AND slots=@slots", ("@slots", marker));
            TestCheck.That(true, "原SQLite可空文本主键保留多条NULL行，不被Maria隐式NOT NULL收窄");
            string Reservation(int n, int state) => $"INSERT INTO character_beast_dungeon_reservations(character_id,account,instance_id,attempt,entry_epoch,day,dungeon_id,expected_used,state) VALUES({roles[0].Id},'{leases[0].Account}','{Key(n)[..32]}',{n},1,1,310,0,{state})";
            // 使用独立GUID，避免同一主键遮蔽正在检验的部分唯一约束。
            string active = Guid.NewGuid().ToString("N"), duplicate = Guid.NewGuid().ToString("N"), ended = Guid.NewGuid().ToString("N");
            Sql(Reservation(10, 0).Replace(Key(10)[..32], active, StringComparison.Ordinal));
            RejectConstraint(() => Sql(Reservation(11, 0).Replace(Key(11)[..32], duplicate, StringComparison.Ordinal)), "野兽在途部分唯一索引拒绝同角色第二预约");
            Sql(Reservation(12, 2).Replace(Key(12)[..32], ended, StringComparison.Ordinal));
            TestCheck.That(Number($"SELECT count(*) FROM character_beast_dungeon_reservations WHERE character_id={roles[0].Id}") == 2, "终态预约可与在途预约保留，未把部分索引变成全行唯一");
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : ((MySqlConnection)db).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    static void Fault(AccountDatabase storage, string table, string operation, bool create, string condition = "1=1")
    {
        using var db = storage.Open(); using var command = db.CreateCommand(); string name = "r16_fault_" + table;
        command.CommandText = create ? db is SqliteConnection ? $"CREATE TRIGGER {name} BEFORE {operation} ON {table} WHEN {condition} BEGIN SELECT RAISE(ABORT,'fixture failure'); END" :
            $"CREATE TRIGGER {name} BEFORE {operation} ON {table} FOR EACH ROW BEGIN IF {condition} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Fixture failure'; END IF; END" : "DROP TRIGGER " + name;
        command.ExecuteNonQuery();
    }
    static void RejectDb(Action action, string message)
    { try { action(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException error) when (error.Number == 1644) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void RejectConstraint(Action action, string message)
    { try { action(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException error) when (error.Number == 1062) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
