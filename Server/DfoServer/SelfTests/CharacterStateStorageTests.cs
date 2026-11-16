using System.Data;
using System.Data.Common;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Tutorials;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterStateStorageTests
{
    internal static void Run(Func<DbConnection> open, AccountDatabase accounts)
    {
        string account = "s" + Guid.NewGuid().ToString("N")[..7];
        new AuthenticationService(new AuthenticationRepository(accounts), 100000).Create(account, "state-password");
        var location = new Location(1, 0, 10, 20);
        ushort id;
        var dungeon = new CharacterDungeonState(65536, long.MaxValue, uint.MaxValue, uint.MaxValue, (ulong)long.MaxValue) { PracticeDay = 3652058, PracticeUsed = 3 };
        var tutorial = new CharacterTutorialState(int.MaxValue, true, true);
        using (var db = open())
        using (var write = accounts.BeginWrite(db, "StateStorage.Initialize"))
        {
            id = CharacterRepository.InsertDirectory(db, write.Transaction, account, 0, new(account + "A", location, null));
            TestCheck.That(CharacterRepository.ReadDungeonState(db, id, write.Transaction) is null && CharacterRepository.ReadFatigue(db, id, write.Transaction) is null &&
                CharacterRepository.ReadTutorial(db, id, write.Transaction) is null, "missing state remains unknown rather than being synthesized");
            TestCheck.That(CharacterRepository.ReadPermanentStats(db, id, write.Transaction) == PermanentStatBonuses.Empty &&
                CharacterRepository.ReadExpertMeta(db, id, write.Transaction) == (0, 1, 300) &&
                CharacterRepository.ReadExpBonus(db, id, write.Transaction) == (0L, 0), "missing optional states keep original defaults");
            CharacterRepository.CreateDungeonState(db, write.Transaction, account, id, dungeon);
            CharacterRepository.CreateTutorial(db, write.Transaction, account, id, tutorial);
            CharacterRepository.InsertFatigueState(db, write.Transaction, account, id, ushort.MaxValue, 3652058);
            Sql(db, write.Transaction, "INSERT INTO character_fatigue_battery(character_id,charging,buff) VALUES(@id,32767,65535)", id, accounts.AccountValue(account));
            Sql(db, write.Transaction, "INSERT INTO character_permanent_stats(character_id,account,max_hp,max_mp,strength,vitality,intelligence,spirit,move_speed,all_element_resistance) VALUES(@id,@account,4294967295,4294967295,32767,1,2,3,4294967295,32767)", id, accounts.AccountValue(account));
            Sql(db, write.Transaction, "INSERT INTO character_expert_job(character_id,account,job_type,expertness,learned_recipes) VALUES(@id,@account,4,2147483647,'[1,2,2147483647]')", id, accounts.AccountValue(account));
            Sql(db, write.Transaction, "INSERT INTO character_expert_meta(character_id,account,giveup_state,machine_grade,machine_endurance) VALUES(@id,@account,3,11,2147483647)", id, accounts.AccountValue(account));
            Sql(db, write.Transaction, "INSERT INTO character_exp_bonus(character_id,account,until_unix,permille) VALUES(@id,@account,9223372036854775807,10000)", id, accounts.AccountValue(account));
            Check(db, write.Transaction);
            using var observer = open();
            TestCheck.That(!CharacterRepository.DirectoryNameExists(observer, null, account + "A"), "state participants do not commit the outer character transaction");
            write.Transaction.Commit();
        }
        using (var db = open())
        using (var read = Read(db)) Check(db, read);
        using (var db = open())
        {
            foreach (var bad in new[] {
                (Table:"character_dungeon_state", Set:"next_object_key=65537", Code:4025),
                (Table:"character_dungeon_state", Set:"practice_day=0", Code:4025),
                (Table:"character_tutorial_state", Set:"completed=2", Code:4025),
                (Table:"character_fatigue", Set:"remaining=65536", Code:4025),
                (Table:"character_fatigue_reset_days", Set:"service_day=0", Code:4025),
                (Table:"character_fatigue_battery", Set:"charging=32768", Code:4025),
                (Table:"character_permanent_stats", Set:"strength=32768", Code:4025),
                (Table:"character_expert_job", Set:"learned_recipes='{}'", Code:4025),
                (Table:"character_expert_meta", Set:"machine_grade=12", Code:4025),
                (Table:"character_exp_bonus", Set:"permille=10001", Code:4025),
                (Table:"character_dungeon_state", Set:"account='wrong-owner'", Code:1452) })
            {
                using var write = accounts.BeginWrite(db, "StateStorage.Reject");
                Reject(() => Sql(db, write.Transaction, "UPDATE " + bad.Table + " SET " + bad.Set + " WHERE character_id=@id", id, accounts.AccountValue(account)), bad.Code,
                    "state contract rejects " + bad.Table + ":" + bad.Set);
                write.Transaction.Rollback();
            }
            using (var write = accounts.BeginWrite(db, "StateStorage.Proficiency"))
            {
                var before = new ProficiencyProgress(uint.MaxValue, (ulong)long.MaxValue);
                CharacterRepository.WriteProficiency(db, write.Transaction, account, id, before, before);
                CharacterRepository.WriteProficiency(db, write.Transaction, account, id, before, new(9, 10));
                bool stale = false;
                try { CharacterRepository.WriteProficiency(db, write.Transaction, account, id, before, new(1, 2)); }
                catch (InvalidOperationException) { stale = true; }
                TestCheck.That(stale && CharacterRepository.ReadDungeonState(db, id, write.Transaction) is { ProficiencyLevel: 9, ProficiencyExperience: 10 },
                    "proficiency no-op matches one row and stale old value cannot overwrite committed plan");
                write.Transaction.Commit();
            }
            using (var write = accounts.BeginWrite(db, "StateStorage.LateFailure"))
            {
                ushort failed = CharacterRepository.InsertDirectory(db, write.Transaction, account, 1, new(account + "B", location, null));
                CharacterRepository.CreateDungeonState(db, write.Transaction, account, failed, CharacterDungeonState.NewOrdinary);
                Reject(() => CharacterRepository.InsertFatigueState(db, write.Transaction, account, failed, 156, 0), 4025, "invalid day after fatigue insert refuses late");
                write.Transaction.Rollback();
            }
            TestCheck.That(!CharacterRepository.DirectoryNameExists(db, null, account + "B"), "late state failure rolls back character head and earlier participant writes");
            using (var write = accounts.BeginWrite(db, "StateStorage.Recover"))
            {
                ushort recovered = CharacterRepository.InsertDirectory(db, write.Transaction, account, 1, new(account + "B", location, null));
                CharacterRepository.CreateDungeonState(db, write.Transaction, account, recovered, CharacterDungeonState.NewOrdinary);
                CharacterRepository.InsertFatigueState(db, write.Transaction, account, recovered, 156, 1);
                write.Transaction.Commit();
            }
        }
        using (var db = open())
        using (var snapshot = Read(db))
        {
            long before = CharacterRepository.ReadExpBonus(db, id, snapshot).Until;
            using (var writer = open())
            using (var write = accounts.BeginWrite(writer, "StateStorage.OtherWriter"))
            { Sql(writer, write.Transaction, "UPDATE character_exp_bonus SET until_unix=7 WHERE character_id=@id", id, accounts.AccountValue(account)); write.Transaction.Commit(); }
            TestCheck.That(before == long.MaxValue && CharacterRepository.ReadExpBonus(db, id, snapshot).Until == before, "state queries share one snapshot across a concurrent writer");
        }
        using (var db = open())
        {
            using (var read = Read(db))
                TestCheck.That(CharacterRepository.ReadExpBonus(db, id, read).Until == 7 && CharacterRepository.ListDirectory(db, read, account).Length == 2,
                    "state reopens with new data and normal input after rejection");
            using (var write = accounts.BeginWrite(db, "StateStorage.Cascade"))
            {
                Sql(db, write.Transaction, "DELETE FROM character_fatigue WHERE character_id=@id", id, accounts.AccountValue(account));
                using var command = db.CreateCommand(); command.Transaction = write.Transaction;
                command.CommandText = "SELECT (SELECT count(*) FROM character_fatigue_battery WHERE character_id=@id)+(SELECT count(*) FROM character_fatigue_reset_days WHERE character_id=@id)";
                AccountDatabase.Bind(command, "@id", id);
                TestCheck.That(Convert.ToInt64(command.ExecuteScalar()) == 0, "fatigue deletion cascades only to reset-day and battery children");
                write.Transaction.Commit();
            }
        }

        void Check(DbConnection db, DbTransaction tx)
        {
            TestCheck.That(CharacterRepository.ReadDungeonState(db, id, tx) == dungeon && CharacterRepository.ReadTutorial(db, id, tx) == tutorial, "dungeon identity counters and tutorial flags retain full values");
            TestCheck.That(CharacterRepository.ReadFatigue(db, id, tx) is { Maximum: 65535, Remaining: 65535, ResetDay: 3652058, BatteryCharging: 32767, BatteryBuff: 65535 }, "fatigue joins preserve full range, date and battery values");
            TestCheck.That(CharacterRepository.ReadPermanentStats(db, id, tx) is { MaxHp: uint.MaxValue, MoveSpeed: uint.MaxValue, Strength: 32767 }, "permanent stats keep unsigned-width values without narrowing");
            var expert = CharacterRepository.ReadExpertJob(db, id, tx);
            TestCheck.That(expert.Type == 4 && expert.Experience == int.MaxValue && expert.Recipes.SetEquals(new[] { 1, 2, int.MaxValue }) &&
                CharacterRepository.ReadExpertMeta(db, id, tx) == (3, 11, int.MaxValue), "expert recipes and metadata retain original validation and defaults");
            TestCheck.That(CharacterRepository.ReadExpBonus(db, id, tx) == (long.MaxValue, 10000), "experience bonus retains signed-64 expiry");
        }
    }
    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginRead() : db.BeginTransaction(IsolationLevel.RepeatableRead);
    static void Sql(DbConnection db, DbTransaction tx, string sql, ushort id, object account)
    { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; AccountDatabase.Bind(command, "@id", id); AccountDatabase.Bind(command, "@account", account); command.ExecuteNonQuery(); }
    static void Reject(Action action, int code, string message)
    {
        bool rejected = false;
        try { action(); } catch (DbException error) when (error is SqliteException { SqliteErrorCode: 19 } || error is MySqlException maria && maria.Number == code) { rejected = true; }
        TestCheck.That(rejected, message);
    }
}
