using System.Diagnostics;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Auth;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Adventure;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Persistence;
using DfoServer.Testing;
using MySqlConnector;
using PvfLib;

namespace DfoServer;

internal static partial class CharacterGrowthStorageTests
{
    static Task MariaGrowthHotFixture(Fixture fixture, PvfArchive pvf, CharacterGrowthCatalog growth, string mode)
    {
        var settings = new MySqlConnectionStringBuilder(fixture.ConnectionString!);
        if (settings.Server != "127.0.0.1" || settings.Port is <= 1024 or 3306 ||
            !settings.Database.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidDataException("成长热路径仅使用本机临时 MariaDB");
        if (mode == "init")
        {
            bool created = false;
            SqlBatchStorageTests.CreateMaria(settings, ref created);
            return Task.CompletedTask;
        }
        if (mode is not ("measure" or "verify")) throw new InvalidDataException("未知成长夹具模式");
        int before = TestCheck.Count;
        var db = new MariaDbAccountDatabase(settings.ConnectionString, runtime: true);
        using var writer = db.AcquireRuntimeWriterLease();
        var adventure = new AdventureCatalog(pvf);
        var repo = new CharacterRepository(db, adventureCatalog: adventure, growthCatalog: growth);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var start = new DateTimeOffset(now.Date.AddHours(6), now.Offset).AddDays(-((7 + (int)now.DayOfWeek - 4) % 7));
        if (start > now) start = start.AddDays(-7);
        var policy = new BattlePassMissionPolicy("growth-hot-fixture", start, BattlePassMissionTests.Catalog(growthHot: true), _ => true);
        repo.ConfigureBattlePassMissions(policy);
        var times = new List<double>();
        int iterations = mode == "measure" ? 24 : 4;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            string account = "g" + Guid.NewGuid().ToString("N")[..10];
            new AuthenticationService(new AuthenticationRepository(db), 100000).Create(account, "synthetic-fixture");
            using var owner = new AccountOwners().Acquire(account, () => { });
            ulong cap = growth.GetLevelStartExperience(95);
            var role = DungeonSettlementTests.Fixture(account + "A");
            var character = repo.Create(owner, role with { Level = 95, ActiveMainQuests = [],
                InitialLearning = role.InitialLearning with { Experience = cap, Trees = Array.AsReadOnly(role.InitialLearning.Trees.Select(t => t with { Sp = 0 }).ToArray()) },
                DungeonState = new(256, 1, 0, 20, 0) });
            bool cold = mode == "verify" && iteration == 0;
            if (!cold)
            {
                repo.InitializeAdventure(owner, adventure, now);
                _ = repo.ReadBattlePassMissions(owner, now);
            }
            long crystal = checked((long)adventure.Shops[AdventureProgression.BraveShop].ExperiencePerPoint);
            if (!cold) Execute("UPDATE account_adventures SET brave_experience=@crystal WHERE account=@account");
            ushort key = character.Id is 20 or 21 ? (ushort)1024 : (ushort)20;
            var (run, authority) = DungeonGrowthRepositoryTests.CreateRun(character, firstMonsterKey: key, ordinary: true);
            var death = run.PrepareConfirmedDeath(authority.Death(run.Snapshot.Identity, key, 1)).Pending!;
            death.FreezeBattlePassActivity(run, TimeProvider.System);
            TestCheck.That(death.BattlePassActivity is { IsBoss: false }, "合成普通小怪绑定正式死亡来源");
            var reward = new DungeonExperienceReward("storage-fixture", DungeonKillExperienceCatalog.ResourcePath,
                death.Monster.MonsterId, death.Monster.CandidateLevel, 1000);
            DungeonGrowthCommit Kill() => repo.CommitDungeonGrowth(owner, character, run, death, reward, growth);
            if (mode == "verify" && iteration == 1)
            {
                string source = BattlePassExperienceGainSource.SourceKey("dungeon_growth", $"{character.Id}:{death.Death.EventId:N}");
                Execute("INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at) VALUES(@account,'character_experience_gain',@source,@season,1)", source);
                var prior = repo.LoadCharacter(owner, character.Slot);
                long adventureRevision = Execute("SELECT revision FROM account_adventures WHERE account=@account");
                long position = Execute("SELECT position_experience FROM character_adventure_credits WHERE character_id=@id");
                Reject<InvalidOperationException>(() => Kill(), "战令重复来源拒绝整笔死亡");
                TestCheck.That(Same(prior, repo.LoadCharacter(owner, character.Slot)) &&
                    Execute("SELECT COUNT(*) FROM character_dungeon_growth_receipts WHERE character_id=@id") == 0 &&
                    Execute("SELECT COUNT(*) FROM account_battle_pass_source_events WHERE account=@account") == 1 &&
                    Execute("SELECT revision FROM account_adventures WHERE account=@account") == adventureRevision &&
                    Execute("SELECT position_experience FROM character_adventure_credits WHERE character_id=@id") == position &&
                    run.IsPendingDeath(death), "战令晚拒绝回滚人物、战令、冒险团/里程、回执并保留可重试的原事实");
                Execute("DELETE FROM account_battle_pass_source_events WHERE account=@account AND source_id=@source", source);
            }
            if (mode == "verify" && iteration == 2)
            {
                SetFault(db, "account_battle_pass_mission_progress", true);
                try { RejectDb(() => Kill(), "战令进度晚故障注入"); }
                finally { SetFault(db, "account_battle_pass_mission_progress", false); }
                TestCheck.That(repo.LoadCharacter(owner, character.Slot).Revision == character.Revision &&
                    Execute("SELECT COUNT(*) FROM account_battle_pass_source_events WHERE account=@account") == 0 &&
                    Execute("SELECT COUNT(*) FROM character_dungeon_growth_receipts WHERE character_id=@id") == 0,
                    "合批写入异常时成长回执和来源均回滚");
            }
            if (mode == "measure") Mark($"r95hot_begin_{iteration}");
            long tick = Stopwatch.GetTimestamp();
            var result = Kill();
            times.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
            if (mode == "measure") Mark($"r95hot_end_{iteration}");
            TestCheck.That(!result.Duplicate && result.ProficiencyGained == 1000 && result.Character.DungeonState?.ProficiencyExperience == 1000 &&
                result.Character.Revision == character.Revision + 1 && result.Adventure is not null,
                "满级死亡成长、熟练度、冒险团一起落库");
            var season = repo.ReadBattlePassMissions(owner, now)!;
            TestCheck.That(season.Slots.Any(slot => slot.Instance.Key.Id == 1 && slot.Count == 1) &&
                season.Slots.Count(slot => slot.Instance.Definition.RawTypeCode == 14 && slot.Count == 1000) == 3 &&
                (cold || season.Slots.Any(slot => slot.Instance.Key.Id == 28 && slot.Count == 1)) &&
                Execute("SELECT COUNT(*) FROM account_battle_pass_source_events WHERE account=@account") == (cold ? 2 : 3),
                "小怪死亡、经验、结晶分别保留来源和进度");
            if (mode == "verify") TestCheck.That(season.Season.Revision == 1 && Kill().Duplicate &&
                repo.ReadBattlePassMissions(owner, now)!.Season.Revision == 1, "一笔成长一个战令版本，原死亡回放不再推进版本");

            if (mode == "verify" && iteration == 3)
            {
                run.ConfirmCommittedDeath(death);
                var next = run.PrepareConfirmedDeath(authority.Death(run.Snapshot.Identity, checked((ushort)(key + 1)), 2)).Pending!;
                next.FreezeBattlePassActivity(run, TimeProvider.System);
                var nextReward = new DungeonExperienceReward("storage-fixture", DungeonKillExperienceCatalog.ResourcePath,
                    next.Monster.MonsterId, next.Monster.CandidateLevel, 1000);
                var nextCommit = repo.CommitDungeonGrowth(owner, result.Character, run, next, nextReward, growth);
                run.ConfirmCommittedDeath(next);
                var progressed = repo.ReadBattlePassMissions(owner, now)!;
                TestCheck.That(nextCommit.Character.Revision == result.Character.Revision + 1 &&
                    progressed.Slots.Single(slot => slot.Instance.Key.Id == 1).Count == 2 &&
                    progressed.Slots.Where(slot => slot.Instance.Definition.RawTypeCode == 14).All(slot => slot.Count == 2000) &&
                    progressed.Season.Revision == 2, "成长批第二次击杀以CAS更新既有战令进度行");
            }
            long Execute(string sql, string source = "")
            {
                using var connection = db.Open(); using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                AccountDatabase.Bind(cmd, "@account", db.AccountValue(account));
                AccountDatabase.Bind(cmd, "@source", source);
                AccountDatabase.Bind(cmd, "@season", policy.SeasonKey);
                AccountDatabase.Bind(cmd, "@id", character.Id);
                AccountDatabase.Bind(cmd, "@crystal", crystal - 1);
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
            void Mark(string label)
            {
                using var connection = db.Open(); using var cmd = connection.CreateCommand();
                cmd.CommandText = $"SELECT '{label}'";
                cmd.ExecuteScalar();
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "maria_growth_hot_passed", Mode = mode,
            Schema = $"{db.BusinessVersion}/{db.PhysicalRevision}", Assertions = TestCheck.Count - before, TimesMs = times }));
        return Task.CompletedTask;
    }
}
