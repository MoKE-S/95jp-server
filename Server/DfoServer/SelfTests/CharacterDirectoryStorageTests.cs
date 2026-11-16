using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterDirectoryStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);

    internal static async Task RunAsync(string? config)
    {
        int before = TestCheck.Count;
        if (config is null)
        {
            CharacterReadTests.Run(); // 覆盖真实Create初装和完整List/ReadProgress共享快照。
            PvpPrivateCharacterTests.Run(includeMigrations: false);
            await NativeFrameTests.RunAsync(); // 同步主开发分支后受影响的独立传输语义。
            await RunSqliteContractAsync();
        }
        else
        {
            var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Fixture required");
            var settings = new MySqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false, DefaultCommandTimeout = 5, ConnectionTimeout = 5 };
            if (fixture.Purpose != "isolated-r95-character-directory-tests" || !settings.Database.StartsWith("r95_directory_", StringComparison.Ordinal))
                throw new InvalidDataException("Explicit isolated directory fixture required");
            using var admin = OpenMaria(settings.ConnectionString);
            using (var metadata = admin.CreateCommand())
            {
                metadata.CommandText = "SELECT scope,phase,physical_revision,business_version FROM __r95_character_directory WHERE id=1";
                using var row = metadata.ExecuteReader();
                if (!row.Read() || row.GetString(0) != CharacterDirectorySchema.Scope || row.GetString(1) != "directory_verified" ||
                    row.GetInt32(2) != CharacterDirectorySchema.PhysicalRevision || row.GetInt32(3) != CharacterDirectorySchema.BusinessVersion)
                    throw new InvalidDataException("Directory fixture mapping phase differs");
            }
            string user = "r95_" + Guid.NewGuid().ToString("N")[..16];
            string password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            using (var create = admin.CreateCommand())
            {
                create.CommandText = "CREATE USER '" + user + "'@'%' IDENTIFIED BY @password";
                create.Parameters.AddWithValue("@password", password); create.ExecuteNonQuery();
            }
            try
            {
                Execute(admin, null, "GRANT SELECT,INSERT,UPDATE ON `" + settings.Database + "`.characters TO '" + user + "'@'%'");
                settings.UserID = user; settings.Password = password;
                await ContractAsync(() => OpenMaria(settings.ConnectionString));
                using var runtime = OpenMaria(settings.ConnectionString);
                Reject(() => Execute(runtime, null, "DELETE FROM characters WHERE id=-1"), "runtime cannot delete directory rows", 1142);
                Reject(() => Execute(runtime, null, "UPDATE __r95_character_directory SET phase='wrong' WHERE id=0"), "runtime cannot mutate schema identity", 1142);
                long next = Scalar(admin, "SELECT COALESCE(MAX(id),0)+1 FROM characters");
                try
                {
                    Execute(admin, null, "ALTER TABLE characters AUTO_INCREMENT=65536");
                    using var tx = Write(runtime);
                    Reject(() => CharacterRepository.InsertDirectory(runtime, tx.Transaction, "range", 0, Role("RangeOverflow")), "generated id cannot escape ushort identity", 1644);
                    tx.Transaction.Rollback();
                }
                finally { Execute(admin, null, "ALTER TABLE characters AUTO_INCREMENT=" + next); }
                long existingId = Scalar(admin, "SELECT MIN(id) FROM characters");
                Reject(() => Execute(runtime, null, "UPDATE characters SET id=65536 WHERE id=" + existingId), "updates retain original id range", 1644);
            }
            finally { Execute(admin, null, "DROP USER '" + user + "'@'%'"); }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "character_directory_passed", Provider = config is null ? "SQLite" : "MariaDB",
            Assertions = TestCheck.Count - before, FullMariaDbCharacterCreation = false, RuntimeGameProviderSelected = false }));
    }

    internal static async Task RunSqliteContractAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "directory-storage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var database = new SqliteGameDatabase(Path.Combine(root, "game.db"));
            await ContractAsync(() => database.Open());
        }
        finally { if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true); }
    }

    static NewCharacter Role(string name) => new(name, new Location(1, 2, 123, 456, 1), null) { Job = 3, GrowType = 2, EquipmentSlotFlags = 9 };

    static async Task ContractAsync(Func<DbConnection> open)
    {
        string prefix = Guid.NewGuid().ToString("N")[..7];
        string account = prefix + "Account";
        ushort id;
        using (var db = open())
        using (var tx = Write(db))
        {
            id = CharacterRepository.InsertDirectory(db, tx.Transaction, account, 2, Role(prefix + "First"));
            CharacterRepository.InsertDirectory(db, tx.Transaction, account, 0, Role(prefix + "Second"));
            CharacterRepository.InsertDirectory(db, tx.Transaction, account + " ", 0, Role(prefix + "Other"));
            var rows = CharacterRepository.ListDirectory(db, tx.Transaction, account);
            TestCheck.That(rows.Length == 2 && rows[0].Slot == 0 && rows[1].Id == id && rows[1].Name == prefix + "First" &&
                rows[1].Position == new Location(1, 2, 123, 456, 1) && rows[1].Return is null && rows[1].Job == 3 && rows[1].EquipmentSlotFlags == 9,
                "directory preserves account, slot order, names and nullable return location");
            using var observer = open();
            TestCheck.That(!CharacterRepository.DirectoryNameExists(observer, null, prefix + "First"), "helper does not commit caller transaction");
            tx.Transaction.Commit();
        }
        using (var db = open())
        {
            TestCheck.That(CharacterRepository.DirectoryNameExists(db, null, prefix + "FIRST"), "name equality folds ASCII only");
            foreach (string suffix in new[] { "é", "É", "e\u0301", "tail", "tail ", "汉🙂", "nul\0x", "nul\0yy" })
            {
                using var tx = Write(db);
                int slot = suffix switch { "é" => 3, "É" => 4, "e\u0301" => 5, "tail" => 6, "tail " => 7, "汉🙂" => 8, "nul\0x" => 9, _ => 10 };
                CharacterRepository.InsertDirectory(db, tx.Transaction, account, slot, Role(prefix + suffix));
                tx.Transaction.Commit();
                TestCheck.That(CharacterRepository.DirectoryNameExists(db, null, prefix + suffix), "name preserves Unicode, bytes and padding");
            }
            TestCheck.That(CharacterRepository.DirectoryNameExists(db, null, prefix + "NUL\0z") &&
                !CharacterRepository.DirectoryNameExists(db, null, prefix + "tail  "), "NUL comparison keeps SQLite prefix and full byte length");
            foreach (var attempt in new[] { (Name: prefix + "FIRST", Slot: 11), (Name: prefix + "Unique", Slot: 2), (Name: prefix + "nul\0z", Slot: 11) })
            {
                using var tx = Write(db);
                Reject(() => CharacterRepository.InsertDirectory(db, tx.Transaction, account, attempt.Slot, Role(attempt.Name)), "exact name/slot uniqueness rejects conflicting insert", 1062);
                tx.Transaction.Rollback();
            }
            using (var tx = Write(db))
            {
                CharacterRepository.InsertDirectory(db, tx.Transaction, account, 11, Role(prefix + "Recover"));
                tx.Transaction.Commit();
            }
            TestCheck.That(CharacterRepository.DirectoryNameExists(db, null, prefix + "Recover"), "ordinary constraint rejection permits next normal request");
            using (var tx = Write(db))
            {
                ushort late = CharacterRepository.InsertDirectory(db, tx.Transaction, account, 12, Role(prefix + "Rollback"));
                Reject(() => Execute(db, tx.Transaction, "UPDATE characters SET level=0 WHERE id=" + late), "late invalid write rejects");
                tx.Transaction.Rollback();
            }
            TestCheck.That(!CharacterRepository.DirectoryNameExists(db, null, prefix + "Rollback"), "outer rollback removes previously inserted character head");
            foreach (string mutation in new[] { "job=16", "slot=62", "gold=-1", "experience=-1", "avatar_expansion=106", "devil_usage='null'", "npc_favor='{}'", "knight_shield_deck='[0]'", "selected_skill_tree=2" })
            {
                using var tx = Write(db);
                Reject(() => Execute(db, tx.Transaction, "UPDATE characters SET " + mutation + " WHERE id=" + id), "original integer/JSON constraint rejects " + mutation);
                tx.Transaction.Rollback();
            }
        }
        // 已开始的多语句只读必须保持同一快照，不挡另一个连接的写提交。
        using (var db = open())
        using (var snapshot = db is SqliteConnection sqlite ? sqlite.BeginRead() : db.BeginTransaction(IsolationLevel.RepeatableRead))
        {
            int original = CharacterRepository.ListDirectory(db, snapshot, account).Length;
            using (var other = open())
            using (var write = Write(other))
            {
                CharacterRepository.InsertDirectory(other, write.Transaction, account, 13, Role(prefix + "Snapshot"));
                write.Transaction.Commit();
            }
            TestCheck.That(CharacterRepository.ListDirectory(db, snapshot, account).Length == original, "multi-statement directory read retains snapshot");
        }
        foreach (bool slotRace in new[] { false, true })
        {
            using var start = new Barrier(2);
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(index => Task.Run(() =>
            {
                using var db = open();
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("directory contenders did not arrive");
                using var write = Write(db);
                try
                {
                    CharacterRepository.InsertDirectory(db, write.Transaction, account, slotRace ? 16 : 14 + index,
                        Role(prefix + (slotRace ? "Slot" + index : "NameRace")));
                    write.Transaction.Commit(); return "committed";
                }
                catch (DbException error) when (error is SqliteException { SqliteErrorCode: 19 } or MySqlException { Number: 1062 or 1213 })
                {
                    // 这里只核真实引擎的竞争终态，不给业务层增加死锁/Handler自动重放。
                    write.Transaction.Rollback();
                    if (db is MySqlConnection && Scalar(db, "SELECT @@in_transaction") != 0)
                        throw new InvalidOperationException("directory contender transaction remains active");
                    return error is MySqlException { Number: 1213 } ? "deadlock_rolled_back" : "unique_conflict_rolled_back";
                }
            })));
            Console.WriteLine(JsonSerializer.Serialize(new { DirectoryRace = slotRace ? "slot" : "name", Outcomes = outcomes }));
            TestCheck.That(outcomes.Count(outcome => outcome == "committed") == 1, "concurrent " + (slotRace ? "slot" : "name") + " claim has exactly one winner");
            int loser = Array.FindIndex(outcomes, outcome => outcome != "committed");
            using var retry = open();
            using var retryWrite = Write(retry);
            Reject(() => CharacterRepository.InsertDirectory(retry, retryWrite.Transaction, account, slotRace ? 16 : 14 + loser,
                Role(prefix + (slotRace ? "Slot" + loser : "NameRace"))), "after rollback the frozen loser input sees actual committed uniqueness", 1062);
            retryWrite.Transaction.Rollback();
        }
        using (var db = open())
        using (var write = Write(db))
        {
            CharacterRepository.InsertDirectory(db, write.Transaction, account, 17, Role(prefix + "AfterRace"));
            write.Transaction.Commit();
        }
        using var reopened = open();
        using var read = reopened is SqliteConnection sqliteRead ? sqliteRead.BeginRead() : reopened.BeginTransaction(IsolationLevel.RepeatableRead);
        TestCheck.That(CharacterRepository.ListDirectory(reopened, read, account).Length == 15, "reopened connection observes committed rows and permits new input after contention");
    }

    static MySqlConnection OpenMaria(string connection)
    {
        var db = new MySqlConnection(connection);
        try { db.Open(); Execute(db, null, "SET SESSION sql_mode='STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION'"); return db; }
        catch { db.Dispose(); throw; }
    }
    static AccountWriteLease Write(DbConnection db)
    {
        if (db is not SqliteConnection sqlite) return new(db.BeginTransaction(IsolationLevel.ReadCommitted));
        var write = sqlite.BeginWrite("CharacterDirectoryStorageTests"); return new(write.Transaction, write);
    }
    static void Execute(DbConnection db, DbTransaction? tx, string sql)
    {
        using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; command.ExecuteNonQuery();
    }
    static long Scalar(DbConnection db, string sql)
    {
        using var command = db.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar());
    }
    static void Reject(Action action, string message, int mariaCode = 4025)
    {
        bool rejected = false;
        try { action(); } catch (DbException error) when (error is SqliteException { SqliteErrorCode: 19 } || error is MySqlException mysql && mysql.Number == mariaCode) { rejected = true; }
        TestCheck.That(rejected, message);
    }
}
