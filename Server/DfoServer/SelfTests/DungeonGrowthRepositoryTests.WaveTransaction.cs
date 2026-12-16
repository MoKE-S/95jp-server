using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Quests;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Quests;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using System.Data.Common;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DungeonGrowthRepositoryTests
{
    sealed record MariaWaveFixture(string Purpose, string ConnectionString);
    enum WaveFault { None, TailWrite, StaleRevision, RetryOnce }

    // 验证原成长公式、逐怪回执和冻结掉落在旧入口及波次入口的事务行为。
    internal static Task RunWaveTransactionFixtureAsync(string root, TcpTestResources resources)
    {
        var connection = Environment.GetEnvironmentVariable("DFO_WAVE_MARIADB_FIXTURE");
        MySqlConnectionStringBuilder? maria = null;
        if (connection is not null)
        {
            var fixture = JsonSerializer.Deserialize<MariaWaveFixture>(File.ReadAllText(connection));
            if (fixture?.Purpose != "isolated-r95-wave-storage") throw new InvalidDataException("仅允许本机波次存储夹具");
            maria = new(fixture.ConnectionString) { Pooling = false };
            if (maria.Server != "127.0.0.1" || maria.Port is <= 1024 or 3306 ||
                !maria.Database.StartsWith("r95_wave_", StringComparison.Ordinal) || !maria.Database.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new InvalidDataException("仅允许本机临时 MariaDB 波次数据库");
        }
        _ = Run(3, false, WaveFault.None);
        _ = Run(3, true, WaveFault.None);
        foreach (int size in new[] { 10, 16, 20 })
        {
            var ordinary = Run(size, false, WaveFault.None);
            var wave = Run(size, true, WaveFault.None);
            That(ordinary.Character == wave.Character && ordinary.Growth == wave.Growth && ordinary.Loot == wave.Loot,
                "同一批逐怪公式在单事务与逐笔提交下得到相同经验、等级、SP、任务、熟练度和冻结掉落");
            That(ordinary.Commits == size && wave.Commits == 1, "每波只提交一次事务");
            if (maria is not null && size == 16)
            {
                var retry = Run(size, true, WaveFault.RetryOnce);
                That(retry.Commits == 1 && retry.Character == wave.Character && retry.Growth == wave.Growth && retry.Loot == wave.Loot,
                    "真库波尾重试复用冻结掉落，跨级、任务上限、直拾和计次效果与一次成功完全一致");
            }
            Console.WriteLine(JsonSerializer.Serialize(new { Size = size, PerDeathMs = ordinary.Milliseconds,
                Provider = maria is null ? "SQLite" : "MariaDB", WaveMs = wave.Milliseconds,
                PerDeathCommits = ordinary.Commits, WaveCommits = wave.Commits }));
        }
        That(Run(10, true, WaveFault.TailWrite).Commits == 0, "波尾写入失败整体回滚");
        That(Run(10, true, WaveFault.StaleRevision).Commits == 0, "基准版本冲突拒绝整波写入");
        SqliteDatabaseBootstrap.ReleaseRuntimePool();
        return Task.CompletedTask;

        (string Character, string Growth, string Loot, int Commits, double Milliseconds) Run(int size, bool wave, WaveFault fault)
        {
            string path = Path.Combine(root, $"growth-wave-{size}-{wave}-{fault}.db");
            if (maria is null) return RunFixture(new SqliteAccountDatabase(path));
            var settings = new MySqlConnectionStringBuilder(maria.ConnectionString) { Database = "r95_wave_" + Guid.NewGuid().ToString("N") };
            bool created = false;
            try
            {
                SqlBatchStorageTests.CreateMaria(settings, ref created);
                return RunFixture(new MariaDbAccountDatabase(settings.ConnectionString));
            }
            finally
            {
                if (created)
                {
                    string schema = settings.Database;
                    settings.Database = "";
                    using var admin = new MySqlConnection(settings.ConnectionString);
                    admin.Open();
                    using var drop = admin.CreateCommand();
                    drop.CommandText = $"DROP DATABASE `{schema}`";
                    drop.ExecuteNonQuery();
                }
            }

            (string Character, string Growth, string Loot, int Commits, double Milliseconds) RunFixture(AccountDatabase database)
            {
                if (database is MariaDbAccountDatabase)
                    new DfoServer.Game.Auth.AuthenticationService(new AuthenticationRepository(database), 100000).Create("growth-wave-fixture", "wave-storage-fixture");
                bool combined = size == 16 || fault == WaveFault.TailWrite;
                var quest = QuestEligibilityTests.Quest(100) with { Condition = "[hunt enemy]", IntData = [3, -1, 1, 1, size] };
                if (combined) quest = quest with { Definition = new([]) { Job = "[all]", Drops = [new(1,1,3,-1,10165055,2,100,5)] } };
                var repository = new CharacterRepository(database, new QuestCatalog(new() { [100] = quest }));
                var growth = resources.Growth;
                using var owner = new AccountOwners().Acquire("growth-wave-fixture", () => { });
                var role = SkillRepositoryTests.Fixture("WaveGrowth", resources.Towns, resources.Characters, resources.Learning);
                var initial = repository.Create(owner, role with
                {
                    Level = 1,
                    InitialLearning = new(0, Array.AsReadOnly(role.InitialLearning.Trees.Select(tree => tree with { Sp = 0 }).ToArray())),
                    ActiveMainQuests = [new(0, 100, checked((uint)size))], DungeonState = new(1000, 1, 0, 20, 0)
                });
                if (combined) initial = repository.CommitInventory(owner, initial, new(initial.Inventory,
                    initial.Inventory with { VariousBuffs = [new(101, 9001, VariousBuffLifetime.EffectApplications, 0, 3)] }, "wave_buff_fixture"));
                var map = new DungeonMap("boss", new(0, 0), 76126, "map/wave-fixture.map");
                var maze = new DungeonMaze(0, 1, 1, "wave-fixture", [map.Position], [map.Position], [map], []);
                var entry = new DungeonEntryPlan(initial.Id, initial.Revision, 3, 0, byte.MaxValue, 0, maze, map, map)
                { QuestAcceptances = initial.ActiveMainQuests.ToImmutableArray() };
                const ushort firstKey = 100;
                var spawn = new DungeonRoomMonster(1, Array.AsReadOnly(new[] { 1, 0, 3, 100, 100, 0, 1, 1 }),
                    "[fixed]", "[normal]", "monster/wave-fixture.mob");
                var monsters = Enumerable.Range(0, size + 1).Select(i => new DungeonPlannedMonster(i, (ushort)(firstKey + i), 1, 3, spawn)).ToArray();
                var monsterPlan = new DungeonMonsterPlan(new(map, Enumerable.Repeat(spawn, monsters.Length).ToArray(), [], []), monsters);
                var authority = new FixtureAuthority();
                That(SinglePlayerDungeonRun.TryCreate(entry, 1, 1, new([monsterPlan], []), authority, out var run, out var reason), "建立回归专用普通副本 " + reason);
                run!.CompleteLoading(run.Snapshot.Identity, Guid.NewGuid());
                var ground = new DungeonGroundState(run, [monsterPlan], monsters.Select((m, index) =>
                    new DungeonGroundReservation(m.ObjectKey, (uint)(400 + index), map, 100, 100, 0)).ToArray(), "wave-fixture");
                MySqlException? retryError = null;
                if (fault == WaveFault.RetryOnce)
                {
                    // 在业务事务外取得真实驱动错误；在第一轮最后一只规划时注入，不依赖竞争时序。
                    using var signal = database.Open();
                    using var command = signal.CreateCommand();
                    command.CommandText = "SIGNAL SQLSTATE '40001' SET MYSQL_ERRNO=1213, MESSAGE_TEXT='wave retry fixture'";
                    try { command.ExecuteNonQuery(); }
                    catch (MySqlException error) when (error.Number == 1213) { retryError = error; }
                    That(retryError is not null, "真库生成可重放的 1213");
                }
                else if (fault != WaveFault.None)
                {
                    using var db = database.Open();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = fault == WaveFault.StaleRevision
                        ? "UPDATE characters SET revision=revision+1"
                        : database is MariaDbAccountDatabase
                            ? $"CREATE TRIGGER fail_wave AFTER INSERT ON character_dungeon_growth_receipts FOR EACH ROW BEGIN IF NEW.monster_key={firstKey + size - 1} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='wave tail'; END IF; END"
                            : $"CREATE TRIGGER fail_wave AFTER INSERT ON character_dungeon_growth_receipts WHEN NEW.monster_key={firstKey + size - 1} BEGIN SELECT RAISE(ABORT, 'wave tail'); END";
                    cmd.ExecuteNonQuery();
                }

                var assets = resources.ItemResources;
                var dropResources = combined ? QuestDropResources.Create(initial, entry, new QuestCatalog(new() { [100] = quest }), assets.Items, assets.EpicPieces) : null;
                var at = DateTimeOffset.UtcNow;
                GrowthWaveStep Plan(Character expected, PreparedDungeonDeath death, DungeonExperienceReward reward, FrozenDungeonGroundDeath loot)
                {
                    if (dropResources is null) return new(reward, loot);
                    var task = QuestDropPlan.Create(expected, entry, dropResources, death.Death.EventId, death.Death.Identity, map.Id,
                        death.Monster.MonsterId, death.Monster.EnemyType, false, _ => 0, at);
                    var pickup = DungeonDirectPickupPlan.Create(expected, death, loot, task.Inventory.After, assets.Items, assets.EpicPieces,
                        true, at, TimeProvider.System, assets.GoldLimits);
                    That(pickup.Entries.Length == 1, "逐只在当前任务材料之后规划直拾金币");
                    // 原冻结福利在提交前已失效，真实到账必须只去掉公会项。
                    var bonuses = new ExperienceBonuses(1000, [new(DfoServer.GameWorld.Characters.ExperienceBonusSource.Guild, 100)])
                    { GuildEntitlement = new(71, 1000, 10, at.ToUnixTimeSeconds() + 600) };
                    reward = reward with { Amount = bonuses.Total, BaseAmount = 1000, Bonuses = bonuses };
                    if (!expected.Inventory.VariousBuffs.IsEmpty) reward = reward with { AppliedVariousBuffs = [101] };
                    return new(reward, loot, task, pickup);
                }
                var beforeWrites = repository.LoadCharacter(owner, initial.Slot);
                Character current = initial;
                PreparedDungeonGrowthWave? preparedWave = null;
                int commits = 0;
                long began = Stopwatch.GetTimestamp();
                try
                {
                    owner.Execute(() =>
                    {
                        if (wave)
                        {
                            var identity = run.Snapshot.Identity;
                            var observations = monsters.Take(size).Select((monster, index) =>
                                authority.Death(identity, monster.ObjectKey, index + 1)).ToArray();
                            preparedWave = run.PrepareGrowthWave(observations);
                            That(preparedWave is not null && run.Snapshot.LivingMonsters.Count == size + 1 && run.HasPendingDeath,
                                "波次等候提交期间保留实际死亡与掉落可用状态");
                            var inputs = preparedWave!.Deaths.Select(Input).ToArray();
                            That(inputs.All(input => ground.FindAvailable(identity, input.Loot.Grounds.Single().Reservation.GroundKey) is null),
                                "波尾提交之前冻结物仍不可取");
                            int attempts = 0;
                            var results = repository.CommitDungeonGrowthWave(owner, initial, run, preparedWave,
                                growth, (actor, death, i) =>
                                {
                                    if (i == 0) attempts++;
                                    if (retryError is not null && attempts == 1 && i == size - 1) throw retryError;
                                    return Plan(actor, death, inputs[i].Reward, inputs[i].Loot);
                                });
                            if (retryError is not null) That(attempts == 2, "尾部失败仅重放一次完整事务");
                            That(results.Length == size && results.Select((row, i) => !row.Duplicate && row.Character.Revision == initial.Revision + i + 1 &&
                                row.GainedExperience == 1000 && (!combined || row.CommittedBonuses?.Total == 1000 &&
                                row.Character.Inventory.Gold == initial.Inventory.Gold + (i + 1) * (40 + i) / 2)).All(ok => ok),
                                "波内跨级、失效福利与直拾逐只实得及版本连续");
                            current = results[^1].Character;
                            run.ConfirmCommittedGrowthWave(preparedWave);
                            for (int index = 0; index < inputs.Length; index++)
                                {
                                That(ground.PublishCommitted(preparedWave.Deaths[index], inputs[index].Loot, results[index].DirectPickup.GroundKeys), "逐只发布原冻结掉落");
                                if (combined) That(ground.FindAvailable(identity, (uint)(400 + index)) is null &&
                                    results[index].Character.Inventory.VariousBuffs.Sum(b => b.Remaining) == Math.Max(0, 2 - index), "已直拾不可再取，按次效果逐只扣减直到耗尽");
                            }
                            commits++;
                        }
                        else
                        {
                            for (int i = 0; i < size; i++)
                            {
                                Apply(i);
                                commits++;
                            }
                        }
                        return true;
                    });
                }
                catch (DbException error) when (fault == WaveFault.TailWrite && error.Message.Contains("wave tail", StringComparison.Ordinal)) { }
                catch (InvalidOperationException error) when (fault == WaveFault.StaleRevision && error.Message.Contains("成长revision", StringComparison.Ordinal)) { }
                double ms = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                var readback = repository.LoadCharacter(owner, initial.Slot);
                var count = Scalar("SELECT COUNT(*) FROM character_dungeon_growth_receipts");
                var drops = Scalar("SELECT COUNT(*) FROM character_dungeon_drop_objects");
                if (fault is WaveFault.TailWrite or WaveFault.StaleRevision)
                {
                    That(count == 0 && drops == 0 && SkillRepositoryTests.Equal(beforeWrites, readback) &&
                        preparedWave is not null && run.IsPendingGrowthWave(preparedWave) && run.Snapshot.LivingMonsters.Count == size + 1,
                        "CAS冲突或波尾异常后保留原候选，成长、任务及掉落无副作用");
                    return ("", "", "", commits, ms);
                }
                That(count == size && drops == size && SkillRepositoryTests.Equal(current, readback), "每只怪恰有一份成长和冻结掉落，回读一致");
                That(readback.ActiveMainQuests.Single().ConditionState == 0 && readback.Level > initial.Level,
                    "经验跨级并打完原猎杀目标");
                if (combined) That(readback.Inventory.Items.Where(i => i.Core.ItemId == 10165055).Sum(i => i.Core.Count) == 5 &&
                    readback.Inventory.Gold - initial.Inventory.Gold == size * (39 + size) / 2 && readback.Inventory.VariousBuffs.IsEmpty,
                    "任务物品数量封顶、直拾金币及药水耗尽一致");
                // IDs of the two runs intentionally differ. Compare the ledger payload rather than instance/event IDs.
                if (combined)
                {
                    That(Scalar("SELECT COUNT(*) FROM character_dungeon_drop_pickups") == size &&
                        Scalar("SELECT COUNT(*) FROM character_quest_drop_receipts") == size &&
                        Scalar("SELECT COUNT(*) FROM guild_experience_receipts") == size,
                        "每次直拾、任务与权益复核各有原事件回执");
                }
                string snapshot = JsonSerializer.Serialize(new { readback.Revision, readback.Level, readback.Learning, readback.Skills,
                    readback.DungeonState, Quests = readback.ActiveMainQuests.Select(q => new { q.Slot, q.QuestId, q.ConditionState }).ToArray() });
                string receipts = Rows("SELECT monster_key,amount,before_experience,after_experience,proficiency_gain FROM character_dungeon_growth_receipts ORDER BY monster_key");
                string loot = Rows("""
                    SELECT b.monster_key,b.object_count,o.ground_key,o.ordinal,o.gold_amount,o.x,o.y,o.record_slot
                    FROM character_dungeon_drop_batches b JOIN character_dungeon_drop_objects o
                        ON o.character_id=b.character_id AND o.event_id=b.event_id
                    ORDER BY b.monster_key,o.ordinal
                    """);
                return (snapshot, receipts, loot, commits, Math.Round(ms, 3));

                (DungeonExperienceReward Reward, FrozenDungeonGroundDeath Loot) Input(PreparedDungeonDeath death) =>
                    (new("wave-fixture", DungeonKillExperienceCatalog.ResourcePath, death.Monster.MonsterId, death.Monster.CandidateLevel, 1000),
                     ground.GetOrFreezeAssets(death, () => [new(null, 20 + death.Death.MonsterKey - firstKey)]));

                void Apply(int index)
                {
                    ushort key = (ushort)(firstKey + index);
                    var pending = run.PrepareConfirmedDeath(authority.Death(run.Snapshot.Identity, key, index + 1)).Pending!;
                    var (reward, frozen) = Input(pending);
                    var plan = Plan(current, pending, reward, frozen);
                    var result = repository.CommitDungeonGrowth(owner, current, run, pending, plan.Reward, growth, frozen, plan.Quest, directPickup: plan.Pickup);
                    current = result.Character;
                    That(run.ConfirmCommittedDeath(pending).Outcome == DungeonRunOutcome.Accepted, "推进逐怪的原死亡候选");
                    That(ground.PublishCommitted(pending, frozen, result.DirectPickup.GroundKeys), "发布逐怪冻结掉落");
                }

                long Scalar(string sql)
                {
                    using var db = database.Open();
                    using var command = db.CreateCommand();
                    command.CommandText = sql;
                    return Convert.ToInt64(command.ExecuteScalar());
                }

                string Rows(string sql)
                {
                    using var db = database.Open();
                    using var command = db.CreateCommand();
                    command.CommandText = sql;
                    using var rows = command.ExecuteReader();
                    var values = new List<long[]>();
                    while (rows.Read()) values.Add(Enumerable.Range(0, rows.FieldCount).Select(rows.GetInt64).ToArray());
                    return JsonSerializer.Serialize(values);
                }
            }
        }
    }
}
