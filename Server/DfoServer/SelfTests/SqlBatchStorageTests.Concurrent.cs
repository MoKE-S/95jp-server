using System.Diagnostics;
using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Persistence;
using DfoServer.Testing;
using MySqlConnector;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class SqlBatchStorageTests
{
    internal static async Task RunConcurrentAsync(TcpTestResources resources)
    {
        const int sessions = 100, rounds = 4;
        const string pass = "isolated-load-test-password";
        var path = Environment.GetEnvironmentVariable("DFO_LOAD_MARIADB_FIXTURE")
            ?? throw new InvalidDataException("Set DFO_LOAD_MARIADB_FIXTURE to an isolated local MariaDB configuration");
        var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(path));
        var settings = new MySqlConnectionStringBuilder(fixture?.ConnectionString ?? "") { Pooling = false };
        if (fixture?.Purpose != "isolated-r95-maria-concurrency" || settings.Server != "127.0.0.1" ||
            settings.Port is <= 1024 or 3306 || !settings.Database.StartsWith("r95_load_", StringComparison.Ordinal) ||
            !settings.Database.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidDataException("An explicit loopback load-test MariaDB schema is required");

        bool created = false;
        string schema = settings.Database;
        try
        {
            CreateMaria(settings, ref created);
            var database = new MariaDbAccountDatabase(settings.ConnectionString, runtime: true);
            using var writer = database.AcquireRuntimeWriterLease();
            var growth = resources.Growth;
            var repository = new CharacterRepository(database, growthCatalog: growth);
            var authentication = new AuthenticationService(new AuthenticationRepository(database));
            var owners = new AccountOwners();
            var accounts = Enumerable.Range(0, sessions).Select(i => $"load{i:D3}").ToArray();
            var roles = new Character[sessions];
            var partyEvents = Enumerable.Range(0, sessions / 4).Select(_ => Guid.NewGuid()).ToArray();
            var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
            var inventoryRevisions = new long[sessions];
            var itemRevisions = new long[sessions];
            for (int i = 0; i < sessions; i++)
            {
                authentication.Create(accounts[i], pass);
                using var owner = owners.Acquire(accounts[i], () => { });
                var role = DungeonSettlementTests.Fixture($"Load{i:D3}");
                roles[i] = repository.Create(owner, role with
                {
                    ActiveMainQuests = [], DungeonState = new(256, 1, 0, 20, 0),
                    Inventory = new([new(0, new(InventoryListType.Main, 121), new(1001, ItemKind.Material, 100))], Gold: 1000)
                });
            }

            using var monitor = new MySqlConnection(settings.ConnectionString);
            monitor.Open();
            var initialItemRevisions = roles.Select(role => ItemRevision(monitor, role.Id)).ToArray();
            Execute(monitor, null, "FLUSH STATUS");
            var login = await RunPhase(i =>
            {
                That(authentication.Verify(accounts[i], pass, IPAddress.Loopback, "load", TimeSpan.FromMinutes(1)).Succeeded,
                    "并发登录命中现有凭据");
                using var owner = owners.Acquire(accounts[i], () => { });
                roles[i] = repository.LoadCharacter(owner, roles[i].Slot);
                That(roles[i].Inventory.Gold == 1000 && roles[i].Inventory.Items.Single().Core.Value == 100, "角色和资产快照正确");
            });
            var inventory = await RunPhase(i =>
            {
                using var owner = owners.Acquire(accounts[i], () => { });
                var role = roles[i];
                for (int round = 0; round < rounds; round++)
                {
                    var before = role.Inventory;
                    int delta = i % 2 == 0 ? 1 : -1;
                    var item = before.Items.Single();
                    var after = before with { Gold = checked((uint)(before.Gold + delta)),
                        Items = [item with { Core = item.Core with { Value = item.Core.Value - delta } }] };
                    var saved = repository.CommitInventory(owner, role, new(before, after, "concurrency-fixture"));
                    That(saved.Revision == role.Revision + 1, "每次库存写恰好推进一个版本");
                    role = repository.LoadCharacter(owner, saved.Slot);
                    That(role.Revision == saved.Revision && role.Inventory.Gold == after.Gold &&
                        role.Inventory.Items.Single() is var actual && actual.Uid == item.Uid && actual.Core.Value == after.Items[0].Core.Value,
                        "库存回读验证版本、UID和数量");
                }
                roles[i] = role;
                inventoryRevisions[i] = role.Revision;
                using var check = database.Open();
                itemRevisions[i] = ItemRevision(check, role.Id);
                That(itemRevisions[i] >= initialItemRevisions[i] + rounds, "库存实例 revision 随资产提交推进");
            });
            var kills = await RunPhase(i =>
            {
                using var owner = owners.Acquire(accounts[i], () => { });
                var role = roles[i];
                ushort key = role.Id is 20 or 21 ? (ushort)1024 : (ushort)20;
                var (run, authority) = DungeonGrowthRepositoryTests.CreateRun(role, firstMonsterKey: key, ordinary: true);
                var death = run.PrepareConfirmedDeath(authority.Death(run.Snapshot.Identity, key, 1, partyEvents[i / 4])).Pending!;
                var reward = new DungeonExperienceReward("concurrency-fixture", DungeonKillExperienceCatalog.ResourcePath,
                    death.Monster.MonsterId, death.Monster.CandidateLevel, 1000);
                var result = repository.CommitDungeonGrowth(owner, role, run, death, reward, growth);
                That(!result.Duplicate && result.Character.Revision == inventoryRevisions[i] + 1, "组队成员死亡事务各提交一次");
                roles[i] = result.Character;
            });
            using var peak = Command(monitor, null, "SHOW GLOBAL STATUS LIKE 'Max_used_connections'");
            using var row = peak.ExecuteReader();
            if (!row.Read()) throw new InvalidOperationException("Missing connection peak");
            int maxConnections = int.Parse(row.GetString(1), System.Globalization.CultureInfo.InvariantCulture);
            row.Close();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Sessions = sessions, Parties = partyEvents.Length, InventoryWrites = sessions * rounds,
                ConnectionsPeak = maxConnections, LoginAndLoad = login, Inventory = inventory, Kill = kills,
                Errors = errors.Count, Deadlocks = errors.Count(x => x == "1213"), LockTimeouts = errors.Count(x => x == "1205"),
                ErrorKinds = errors.Distinct().Order().ToArray()
            }));
            That(errors.IsEmpty, "100 会话各阶段无异常");
            That(roles.Sum(x => (long)x.Inventory.Gold) == sessions * 1000 &&
                roles.Sum(x => (long)x.Inventory.Items.Single().Core.Value) == sessions * 100, "金币和材料各自守恒");
            That(Scalar(monitor, null, "SELECT COUNT(*) FROM character_dungeon_growth_receipts") == sessions,
                "数据库中的击杀回执数与会话数完全一致");
            for (int i = 0; i < sessions; i++)
            {
                using var owner = owners.Acquire(accounts[i], () => { });
                var actual = repository.LoadCharacter(owner, roles[i].Slot);
                That(actual.Revision == roles[i].Revision && actual.Inventory.Gold == roles[i].Inventory.Gold &&
                    actual.Inventory.Items.Single().Core.Value == roles[i].Inventory.Items.Single().Core.Value &&
                    ItemRevision(monitor, actual.Id) == itemRevisions[i], "最终持久化库存和版本一致");
            }

            VerifyRetryTransactions(database, monitor);

            static long ItemRevision(System.Data.Common.DbConnection connection, ushort id) =>
                Scalar(connection, null, "SELECT inventory_items_revision FROM characters WHERE id=@id", ("@id", id));

            async Task<object> RunPhase(Action<int> work)
            {
                using var start = new Barrier(sessions + 1);
                var samples = await StartAndCollect();
                Array.Sort(samples);
                return new { P50Ms = Percentile(.50), P95Ms = Percentile(.95), P99Ms = Percentile(.99) };

                double Percentile(double p) => Math.Round(samples[(int)Math.Ceiling(samples.Length * p) - 1], 2);
                Task<double[]> StartAndCollect()
                {
                    var workers = Enumerable.Range(0, sessions).Select(i => Task.Factory.StartNew(() =>
                    {
                        start.SignalAndWait();
                        long began = Stopwatch.GetTimestamp();
                        try { work(i); }
                        catch (Exception error)
                        {
                            for (Exception? e = error; e is not null; e = e.InnerException)
                                if (e is MySqlException sql) { errors.Add(sql.Number.ToString()); return Stopwatch.GetElapsedTime(began).TotalMilliseconds; }
                            Console.Error.WriteLine(error.Message);
                            errors.Add(error.GetType().Name);
                        }
                        return Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                    start.SignalAndWait();
                    return Task.WhenAll(workers);
                }
            }
        }
        finally
        {
            if (created)
            {
                MySqlConnection.ClearAllPools();
                settings.Database = "";
                using var admin = new MySqlConnection(settings.ConnectionString);
                admin.Open();
                Execute(admin, null, $"DROP DATABASE `{schema}`");
                That(Scalar(admin, null, "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@schema", ("@schema", schema)) == 0,
                    "本轮临时数据库已删除");
            }
        }
    }
}
