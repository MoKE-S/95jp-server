using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Quests;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using PvfLib;

namespace DfoServer;

internal static partial class CharacterGrowthStorageTests
{
    sealed record Fixture(string Purpose, string PvfPath, string? ConnectionString);

    internal static Task RunAsync(string config)
    {
        int before = TestCheck.Count;
        var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Growth fixture required");
        if (fixture.Purpose != "isolated-r95-character-growth-tests") throw new InvalidDataException("Explicit growth fixture required");
        string root = Path.Combine(Path.GetTempPath(), "growth-storage-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            using var pvf = PvfArchive.Open(fixture.PvfPath);
            var growth = SelfTestCatalogs.Growth(pvf);
            string control = Path.Combine(root, "control.db");
            AccountDatabase database;
            if (fixture.ConnectionString is null) database = new SqliteAccountDatabase(control);
            else
            {
                if (!new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal)) throw new InvalidDataException("Isolated growth schema required");
                if (Environment.GetEnvironmentVariable("DFO_GROWTH_HOT_FIXTURE") is { } mode)
                    return MariaGrowthHotFixture(fixture, pvf, growth, mode);
                database = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            var quest = QuestEligibilityTests.Quest(100);
            var quests = new QuestCatalog(new() { [100] = quest, [3145] = QuestEligibilityTests.Quest(3145) });
            var repository = new CharacterRepository(control, quests, growthCatalog: growth);
            Contract(database, repository, growth, quests, pvf);
            if (fixture.ConnectionString is not null)
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open();
                using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(query.ExecuteScalar()) == 0, "Maria成长和任务未回落默认SQLite角色库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "character_growth_passed", Provider = fixture.ConnectionString is null ? "SQLite" : "MariaDB",
            Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository, CharacterGrowthCatalog growth, QuestCatalog quests, PvfArchive pvf)
    {
        string account = "g" + Guid.NewGuid().ToString("N")[..7];
        new AuthenticationService(new AuthenticationRepository(storage), 100000).Create(account, "growth-password");
        var owners = new AccountOwners(); using var owner = owners.Acquire(account, () => { });
        T Write<T>(Func<DbConnection, DbTransaction, T> work) => owner.Execute(() =>
        {
            using var db = storage.Open(); using var write = storage.BeginWrite(db, "GrowthStorage.Contract");
            var result = work(db, write.Transaction); write.Transaction.Commit(); return result;
        });
        var role = DungeonSettlementTests.Fixture(account + "A") with { ActiveMainQuests = [new(0, 3145, 1), new(1, 100, 0)] };
        role.Validate(); var created = Write((db, tx) => repository.CreateInTransaction(db, tx, owner, role));
        Character Load()
        {
            using var db = storage.Open(); using var read = Read(db);
            return CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, read, account).Single(), read);
        }
        long Count(string table)
        {
            using var db = storage.Open(); using var read = Read(db); using var query = db.CreateCommand(); query.Transaction = read;
            query.CommandText = "SELECT count(*) FROM " + table + " WHERE character_id=@id"; AccountDatabase.Bind(query, "@id", created.Id);
            return Convert.ToInt64(query.ExecuteScalar());
        }
        var initial = Load();
        ushort monsterKey = initial.Id is 20 or 21 ? (ushort)1024 : (ushort)20;
        var (run, authority) = DungeonGrowthRepositoryTests.CreateRun(initial, firstMonsterKey: monsterKey);
        var death = run.PrepareConfirmedDeath(authority.Death(run.Snapshot.Identity, monsterKey, 1)).Pending!;
        var reward = new DungeonExperienceReward("storage-fixture", DungeonKillExperienceCatalog.ResourcePath, death.Monster.MonsterId, death.Monster.CandidateLevel, 72);
        DungeonGrowthCommit CommitGrowth(Character expected, DungeonExperienceReward value) => storage is SqliteAccountDatabase
            ? repository.CommitDungeonGrowth(owner, expected, run, death, value, growth) : Write((db, tx) =>
            repository.CommitDungeonGrowthInTransaction(db, tx, owner, expected, run, death, value, growth, null, null, null, null, null, null));
        SetFault(storage, "character_dungeon_growth_receipts", true);
        try { RejectDb(() => CommitGrowth(initial, reward), "成长回执晚失败触发真实回滚"); }
        finally { SetFault(storage, "character_dungeon_growth_receipts", false); }
        TestCheck.That(Same(initial, Load()) && Count("character_dungeon_growth_receipts") == 0 && run.IsPendingDeath(death), "成长晚失败不留下经验/技能/revision/回执，原死亡仍待恢复");
        var first = CommitGrowth(initial with { Name = initial.Name.ToUpperInvariant() }, reward);
        TestCheck.That(!first.Duplicate && first.GainedExperience == 72 && first.Character.Learning.Experience == 72 &&
            first.Character.Revision == initial.Revision + 1 && Count("character_dungeon_growth_receipts") == 1,
            "成长、双树和原死亡回执共同提交一次，并保留ASCII名称比较语义");
        TestCheck.That(run.IsPendingDeath(death), "仓储参与者不提前确认副本内存");
        SchemaContract(storage, owner.Account, initial.Id, death);
        var replay = CommitGrowth(initial, reward);
        TestCheck.That(replay.Duplicate && Same(replay.Character, first.Character) && Count("character_dungeon_growth_receipts") == 1,
            "提交返回丢失以原回执恢复，不重加经验或重建事件ID");
        Reject<InvalidDataException>(() => CommitGrowth(initial, reward with { Amount = 73 }), "同事件篡改奖励被拒绝");
        Reject<InvalidDataException>(() => CommitGrowth(initial with { Id = checked((ushort)(initial.Id + 100)) }, reward), "旧请求归属不能换成另一角色");
        TestCheck.That(run.ConfirmCommittedDeath(death).Outcome == DungeonRunOutcome.Accepted, "调用方确认提交后才推进副本死亡");
        var current = Load();
        var (clearRun, clearAuthority) = DungeonSettlementTests.CreateRun(current, monsterKey: monsterKey);
        clearRun.AcceptConfirmedDeath(clearAuthority.Death(clearRun.Snapshot.Identity, monsterKey));
        var clearReward = new DungeonClearExperienceReward(990, 10, 1000, 1, "fixture-clear", "fixture/clear-exp.tbl");
        var settlement = clearRun.PrepareSettlement(clearRun.ClearFact!, new byte[] { 1, 2, 3 }, clearReward).Pending!;
        DungeonSettlementCommit Settle() => storage is SqliteAccountDatabase
            ? repository.CommitDungeonSettlement(owner, current, clearRun, settlement, growth, grantLuckyStar: true, luckyStarLimit: 999) : Write((db, tx) => repository.CommitDungeonSettlementInTransaction(db, tx, owner, current, clearRun, settlement, growth, null, false, null, true, 999, false));
        SetFault(storage, "character_dungeon_settlement_receipts", true);
        try { RejectDb(() => Settle(), "结算回执晚失败触发真实回滚"); }
        finally { SetFault(storage, "character_dungeon_settlement_receipts", false); }
        TestCheck.That(Same(current, Load()) && Count("character_dungeon_settlement_receipts") == 0 && clearRun.HasPendingSettlement, "结算回滚保留经验/两树/资产和原冻结报告");
        var settled = Settle();
        TestCheck.That(!settled.Duplicate && settled.Character.Learning.Experience == 1072 && settled.Character.Level == 2 && settled.LuckyStarGained,
            "通关经验、双树余额和幸运星同事务落库");
        var recovered = Settle();
        TestCheck.That(recovered.Duplicate && !recovered.LuckyStarGained && Same(recovered.Character, settled.Character) && Count("character_dungeon_settlement_receipts") == 1,
            "同报告回放不重复通关经验、SP或幸运星");
        TestCheck.That(clearRun.ConfirmCommittedSettlement(settlement) == DungeonRunOutcome.Accepted, "提交确认仍由原实例调用方负责");
        current = Load();
        var quest = quests.Get(100);
        var parameters = SelfTestCatalogs.QuestRewardParameters(pvf);
        var items = new ItemCatalog(pvf, new Dictionary<int, string>(), new Dictionary<int, string>(), 100);
        var preparation = QuestCompletionPlan.Prepare(current, quest, ushort.MaxValue, quests, parameters, items,
            new GoldLimitCatalog(pvf), new EpicPieceCatalog("[piece list]\n2001 3001\n[/piece list]"), growth, DateTimeOffset.UtcNow);
        if (preparation.Plan is not { } plan) throw new InvalidOperationException("任务存储夹具未形成规划：" + preparation.Reason);
        QuestCompletionCommit Finish() => storage is SqliteAccountDatabase ? repository.CommitQuestCompletion(owner, plan) :
            Write((db, tx) => repository.CommitQuestCompletionInTransaction(db, tx, owner, plan));
        SetFault(storage, "character_quest_completion_receipts", true);
        try { RejectDb(() => Finish(), "领奖回执晚失败触发真实回滚"); }
        finally { SetFault(storage, "character_quest_completion_receipts", false); }
        TestCheck.That(Same(current, Load()) && Count("character_quest_completion_receipts") == 0, "领奖失败不泄漏完成位、清槽、资产或经验");
        var completed = Finish(); var completionReplay = Finish();
        TestCheck.That(!completed.Duplicate && completionReplay.Duplicate && completed.Character.CompletedQuests.Contains(100) &&
            completed.Character.ActiveMainQuests.All(active => active.QuestId != 100) && Same(completed.Character, completionReplay.Character),
            "任务完成与原接取回执一次提交并精确回放");
        current = Load();
        if (!QuestQuickClearPlan.TryCreateManual(current, Guid.NewGuid(), quests, ImmutableDictionary<int, byte>.Empty, out var manual, out string manualReason))
            throw new InvalidOperationException("手册存储夹具未形成规划：" + manualReason);
        using (var db = storage.Open()) using (var write = storage.BeginWrite(db, "GrowthStorage.ManualRollback"))
        {
            var skipped = owner.Execute(() => repository.CommitQuestQuickClearInTransaction(db, write.Transaction, owner, manual!));
            TestCheck.That(!skipped.Duplicate && skipped.Character.CompletedQuests.Contains(3145) && skipped.Character.ActiveMainQuests.Length == 0,
                "快清手册在同事务写完成位、清槽及独立操作回执");
            write.Transaction.Rollback();
        }
        TestCheck.That(Same(current, Load()) && Count("character_quest_skip_receipts") == 0, "手册回滚保留原任务、经验和操作身份");
        var giveup = QuestLifecyclePlan.Giveup(current, quests.Get(3145), quests, DateTimeOffset.UtcNow);
        var abandoned = storage is SqliteAccountDatabase ? repository.CommitQuestLifecycle(owner, giveup) : Write((db, tx) => repository.CommitQuestLifecycleInTransaction(db, tx, owner, giveup));
        var abandonReplay = storage is SqliteAccountDatabase ? repository.CommitQuestLifecycle(owner, giveup) : Write((db, tx) => repository.CommitQuestLifecycleInTransaction(db, tx, owner, giveup));
        TestCheck.That(!abandoned.Duplicate && abandonReplay.Duplicate && abandoned.Character.ActiveMainQuests.Length == 0 &&
            Count("character_quest_lifecycle_receipts") == 1, "生命周期清槽与回执防重共同保留");
        current = Load();
        var advanced = storage is SqliteAccountDatabase ? repository.AdvanceQuestCycle(owner, current, 20261116) : Write((db, tx) => repository.AdvanceQuestCycleInTransaction(db, tx, owner, current, 20261116, null));
        TestCheck.That(advanced.QuestCycleDay == 20261116 && advanced.Revision == current.Revision + 1, "任务日切保留当前进度并原子推进版本");
        var noChange = storage is SqliteAccountDatabase ? repository.AdvanceQuestCycle(owner, advanced, 20261115) : Write((db, tx) => repository.AdvanceQuestCycleInTransaction(db, tx, owner, advanced, 20261115, null));
        TestCheck.That(Same(noChange, advanced), "时钟回拨不倒退任务日或制造新提交");
        Reject<InvalidDataException>(() => Write((db, tx) => repository.AdvanceQuestCycleInTransaction(db, tx, owner, advanced, 0, null)), "非法日期仍先拒绝而非被回拨零变化掩盖");
    }

    static void SchemaContract(AccountDatabase database, string account, ushort id, PreparedDungeonDeath death)
    {
        using var db = database.Open(); using var write = database.BeginWrite(db, "GrowthStorage.Schema"); var tx = write.Transaction;
        void Execute(string sql, params (string Name, object Value)[] values)
        { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(command, name, value); command.ExecuteNonQuery(); }
        (string Name, object Value)[] RunValues(int state) => [("@run", Guid.NewGuid().ToString("N")), ("@account", database.AccountValue(account)), ("@id", id), ("@state", state)];
        const string mock = "INSERT INTO account_monster_mock_battle_runs(run_id,account,character_id,world_id,opened_at,paid_revision,state) VALUES(@run,@account,@id,0,0,1,@state)";
        Execute(mock, RunValues(0));
        RejectConstraint(() => Execute(mock, RunValues(0)), 1062, "模拟战只允许一个有效在途实例");
        Execute(mock, RunValues(1));
        Execute("UPDATE account_monster_mock_battle_runs SET state=1 WHERE account=@account AND state=0", ("@account", database.AccountValue(account)));
        Execute(mock, RunValues(0));
        TestCheck.That(true, "模拟战历史实例可共存，普通状态结束后恢复新准入");
        const string contribution = "INSERT INTO guild_contribution_events(event_id,character_id,guild_id,joined_at_unix,source,business_day_unix,week_start_unix,points,created_at_unix) VALUES(@event,@id,NULL,0,@source,1,1,1,1)";
        (string Name, object Value)[] Contribution(int source) => [("@event", Guid.NewGuid().ToString("N")), ("@id", id), ("@source", source)];
        Execute(contribution, Contribution(1));
        RejectConstraint(() => Execute(contribution, Contribution(1)), 1062, "公会每日来源1/2仍保持部分唯一资格");
        Execute(contribution, Contribution(3)); Execute(contribution, Contribution(3));
        TestCheck.That(true, "公会非每日来源不被错误纳入唯一限制");
        (string Name, object Value)[] keys = [("@id", id), ("@account", database.AccountValue(account)), ("@event", death.Death.EventId.ToString("N")), ("@instance", death.Death.Identity.InstanceId.ToString("N")),
            ("@attempt", death.Death.Identity.TaskAttempt), ("@epoch", death.Death.Identity.Epoch), ("@map", death.Result.Snapshot.CurrentMap.Id), ("@monster", death.Death.MonsterKey)];
        Execute("INSERT INTO character_dungeon_drop_batches(character_id,account,event_id,instance_id,quest_id,task_attempt,epoch,map_id,monster_key,rule_id,resource_source,object_count) VALUES(@id,@account,@event,@instance,0,@attempt,@epoch,@map,@monster,'fixture','fixture',1)", keys);
        Execute("INSERT INTO character_dungeon_drop_objects(character_id,event_id,instance_id,ordinal,ground_key,core,gold_amount,x,y,record_slot) VALUES(@id,@event,@instance,0,1,NULL,1,1,1,0)", keys);
        const string pickup = "INSERT INTO character_dungeon_drop_pickups(character_id,account,event_id,ground_key,instance_id,task_attempt,epoch,amount,revision,epic_piece,receipt_format) VALUES(@id,@account,@event,1,@instance,@attempt,@epoch,1,1,@piece,1)";
        RejectConstraint(() => Execute(pickup, keys.Append(("@piece", (object)"{}")).ToArray()), 4025,
            "JSON缺失整数身份字段必须拒绝，不能因NULL比较通过CHECK");
        Execute(pickup, keys.Append(("@piece", (object)"{\"Index\":0,\"PieceId\":3001,\"Amount\":1,\"Balance\":1,\"BookRevision\":1}")).ToArray());
        TestCheck.That(true, "完整碎片回执保留JSON类型与复合掉落身份约束");
        tx.Rollback();
    }

    static void SetFault(AccountDatabase database, string table, bool create)
    {
        using var db = database.Open(); using var command = db.CreateCommand();
        string name = "r13_fault_" + table;
        command.CommandText = create ? db is SqliteConnection
            ? "CREATE TRIGGER " + name + " BEFORE INSERT ON " + table + " BEGIN SELECT RAISE(ABORT,'storage fixture failure'); END"
            : "CREATE TRIGGER " + name + " BEFORE INSERT ON " + table + " FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Storage fixture failure'"
            : "DROP TRIGGER " + name;
        command.ExecuteNonQuery();
    }
    static bool Same(Character left, Character right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : ((MySqlConnection)db).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    static void RejectDb(Action action, string message)
    {
        try { action(); }
        catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; }
        catch (MySqlException error) when (error.Number == 1644) { TestCheck.That(true, message); return; }
        throw new InvalidOperationException(message);
    }
    static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void RejectConstraint(Action action, int mariaCode, string message)
    {
        try { action(); }
        catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; }
        catch (MySqlException error) when (error.Number == mariaCode) { TestCheck.That(true, message); return; }
        throw new InvalidOperationException(message);
    }
}
