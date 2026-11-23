using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Characters;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DungeonSettlementTests
{
    internal static void RunBestClearTime(CharacterGrowthCatalog growth)
    {
        string root = Path.Combine(Path.GetTempPath(), "S5A9-clear-time-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "game.db");
        try
        {
            var repository = new CharacterRepository(path);
            using var owner = new AccountOwners().Acquire("best-time", () => { });
            var role = repository.Create(owner, Fixture("BestTime") with { ActiveMainQuests = [] });
            Execute("""
                DROP TABLE character_dungeon_best_clear_times;
                DROP TABLE character_dazzlement_tower_progress;
                DROP TABLE character_dazzlement_tower_clears;
                PRAGMA user_version=215;
                """);
            repository = new CharacterRepository(path);
            Check(Convert.ToInt64(Execute("PRAGMA user_version")) == SqliteMigrations.CurrentVersion &&
                Convert.ToInt64(Execute("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('character_dungeon_best_clear_times','character_dazzlement_tower_progress','character_dazzlement_tower_clears')")) == 3 &&
                repository.List(owner).Single().Id == role.Id, "215 升级创建最佳时间及眩惑表并保留原角色");

            var first = Prepare(6000);
            Execute("CREATE TRIGGER fail_best BEFORE INSERT ON character_dungeon_best_clear_times BEGIN SELECT RAISE(ABORT, 'best time failure'); END");
            Reject<SqliteException>(() => repository.CommitDungeonSettlement(owner, role, first.Run, first.Prepared, growth),
                "最佳用时写入失败时整笔结算回滚");
            Check(Convert.ToInt64(Execute("SELECT count(*) FROM character_dungeon_settlement_receipts")) == 0 &&
                repository.List(owner).Single().Revision == role.Revision, "失败不残留结算或推进角色版本");
            Execute("DROP TRIGGER fail_best");
            Finish(first, new(6000, false));
            Finish(Prepare(4200), new(4200, true));
            Finish(Prepare(5200), new(4200, false));
            Finish(Prepare(4700, difficulty: 1), new(4700, false));
            Check(Convert.ToInt64(Execute("SELECT count(*) FROM character_dungeon_best_clear_times")) == 2,
                "难度各有独立纪录，重复结算不增行");
            var body = DungeonSettlementPackets.PlayResult(role.Id, new(6000, 99, 1, 0)
                { BestClearTime = new(4200, true) }, [role.Id, 999]);
            Check(body.Length == 23 && BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1)) == 6000 &&
                BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(11)) == 4200 && body[15] == 1 &&
                BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(18)) == 6000 && body[22] == 0,
                "结果包保留本场用时、队友占位及 7 字节成员行，只在本人行显示持久纪录");

            (SinglePlayerDungeonRun Run, PreparedDungeonSettlement Prepared) Prepare(uint elapsed, byte difficulty = 0)
            {
                var (run, authority) = CreateRun(role, entry => entry with
                    { QuestId = 0, RouteQuestId = 0, ActiveQuestSlot = byte.MaxValue, Difficulty = difficulty });
                run.AcceptConfirmedDeath(authority.Death(run.Snapshot.Identity, 20));
                var prepared = run.PrepareSettlement(run.ClearFact!, [1, 2, 3], Reward).Pending!;
                prepared.FreezeRecordableClearTime(elapsed);
                return (run, prepared);
            }

            void Finish((SinglePlayerDungeonRun Run, PreparedDungeonSettlement Prepared) pending, DungeonBestClearTime expected)
            {
                var result = repository.CommitDungeonSettlement(owner, role, pending.Run, pending.Prepared, growth);
                var replay = new CharacterRepository(path).CommitDungeonSettlement(owner, role, pending.Run, pending.Prepared, growth);
                Check(!result.Duplicate && replay.Duplicate && result.BestClearTime == expected &&
                    replay.BestClearTime == expected && result.Character.Revision == replay.Character.Revision,
                    "首次、更新或未超越纪录都能在重开库后按原回执恢复");
                role = result.Character;
            }

            object? Execute(string sql)
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                return command.ExecuteScalar();
            }
        }
        finally { if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true); }
    }
}
