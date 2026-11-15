using System.Data;
using MySqlConnector;

namespace StorageMigration;

internal static class MariaTests
{
    internal static void Run(string config, string output)
    {
        if (File.Exists(output) || Directory.Exists(output)) throw new IOException("New MariaDB test directory required");
        Directory.CreateDirectory(output); int assertions = 0;
        void Check(bool ok) { assertions++; if (!ok) throw new InvalidDataException("MariaDB transaction assertion failed"); }
        void Refuse(Action work)
        {
            bool refused = false; try { work(); } catch (InvalidDataException) { refused = true; } Check(refused);
        }
        string fixture = Path.Combine(output, "fixture"); Tests.Run(fixture);
        string directory = Path.Combine(fixture, "package"); var package = PackageFiles.Load(directory);
        _ = MariaStage.Import(directory, package, config);
        Check(MariaStage.Verify(directory, package, config).Length == 4);
        Refuse(() => MariaStage.Import(directory, package, config));
        MariaStage.Restore(directory, package, config, Path.Combine(output, "roundtrip"));
        Check(File.Exists(Path.Combine(output, "roundtrip", "receipt.json")));
        using var admin = MariaStage.Open(config);
        string ledger = MariaStage.Qualified(package, "__r95_migration_tables");
        Check(Scalar(admin, null, "SELECT count(*) FROM " + ledger) == 4);
        Execute(admin, null, "UPDATE " + ledger + " SET row_count=row_count+1 WHERE table_name='parent'");
        Refuse(() => MariaStage.Verify(directory, package, config));
        Execute(admin, null, "UPDATE " + ledger + " SET row_count=row_count-1 WHERE table_name='parent'");
        Execute(admin, null, "ALTER TABLE " + MariaStage.Qualified(package, "parent") + " DROP PRIMARY KEY");
        Refuse(() => MariaStage.Verify(directory, package, config));
        Execute(admin, null, "ALTER TABLE " + MariaStage.Qualified(package, "parent") + " ADD PRIMARY KEY(__r95_rowid)");
        Check(MariaStage.Verify(directory, package, config).Length == 4);
        Execute(admin, null, "UPDATE " + MariaStage.Qualified(package, "parent") + " SET name='altered' WHERE __r95_rowid=1");
        Refuse(() => MariaStage.Verify(directory, package, config));
        Execute(admin, null, "UPDATE " + MariaStage.Qualified(package, "parent") + " SET name='汉字 A ' WHERE __r95_rowid=1");
        Check(MariaStage.Verify(directory, package, config).Length == 4);
        // 失败run先有DDL和部分表，后半笔数据失败；这张表回滚，phase不得变为已验。
        var failed = package with { RunId = Guid.NewGuid().ToString("N") };
        Refuse(() => MariaStage.Import(directory, failed, config, (table, rowid) =>
        {
            if (table == "parent" && rowid == 1) throw new InvalidDataException("Injected stage failure");
        }));
        Check(Scalar(admin, null, "SELECT count(*) FROM " + MariaStage.Qualified(failed, "parent")) == 0);
        Check(Scalar(admin, null, "SELECT count(*) FROM " + MariaStage.Qualified(failed, "__r95_migration_tables") + " WHERE table_name='parent'") == 0);
        using (var query = admin.CreateCommand())
        {
            query.CommandText = "SELECT phase FROM " + MariaStage.Qualified(failed, "__r95_migration_meta");
            Check((string?)query.ExecuteScalar() == "copying");
        }
        Refuse(() => MariaStage.Verify(directory, failed, config));

        string schema = "r95_probe_" + Guid.NewGuid().ToString("N"), prefix = MariaStage.Quote(schema) + ".";
        Execute(admin, null, "CREATE DATABASE " + MariaStage.Quote(schema) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin");
        Execute(admin, null, "CREATE TABLE " + prefix + "wallet(id INT PRIMARY KEY,balance BIGINT NOT NULL CHECK(balance>=0)) ENGINE=InnoDB");
        Execute(admin, null, "CREATE TABLE " + prefix + "receipt(operation_id VARCHAR(32) PRIMARY KEY) ENGINE=InnoDB");
        Execute(admin, null, "INSERT INTO " + prefix + "wallet VALUES(1,10),(2,20);INSERT INTO " + prefix + "receipt VALUES('same-operation')");
        using (var tx = admin.BeginTransaction(IsolationLevel.ReadCommitted))
        {
            Execute(admin, tx, "UPDATE " + prefix + "wallet SET balance=balance+5 WHERE id=1");
            bool duplicate = false;
            try { Execute(admin, tx, "INSERT INTO " + prefix + "receipt VALUES('same-operation')"); }
            catch (MySqlException error) when (error.Number == 1062) { duplicate = true; }
            Check(duplicate); tx.Rollback();
        }
        Check(Scalar(admin, null, "SELECT balance FROM " + prefix + "wallet WHERE id=1") == 10);
        using (var blocker = MariaStage.Open(config))
        using (var contender = MariaStage.Open(config))
        using (var held = blocker.BeginTransaction(IsolationLevel.ReadCommitted))
        {
            Execute(blocker, held, "UPDATE " + prefix + "wallet SET balance=99 WHERE id=1");
            Execute(contender, null, "SET SESSION innodb_lock_wait_timeout=1");
            using var tx = contender.BeginTransaction(IsolationLevel.ReadCommitted);
            Execute(contender, tx, "UPDATE " + prefix + "wallet SET balance=balance+1 WHERE id=2");
            bool timeout = false;
            try { Execute(contender, tx, "UPDATE " + prefix + "wallet SET balance=balance+1 WHERE id=1"); }
            catch (MySqlException error) when (error.Number == 1205) { timeout = true; }
            Check(timeout);
            // 默认MariaDB 1205只回滚失败语句；前一条变更仍在本事务，需要主动整笔回滚。
            Check(Scalar(contender, tx, "SELECT balance FROM " + prefix + "wallet WHERE id=2") == 21);
            tx.Rollback(); held.Rollback();
        }
        Check(Scalar(admin, null, "SELECT balance FROM " + prefix + "wallet WHERE id=2") == 20);
        using (var snapshot = MariaStage.Open(config))
        using (var other = MariaStage.Open(config))
        using (var read = snapshot.BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true))
        {
            Check(Scalar(snapshot, read, "SELECT balance FROM " + prefix + "wallet WHERE id=1") == 10);
            Execute(other, null, "UPDATE " + prefix + "wallet SET balance=11 WHERE id=1");
            Check(Scalar(snapshot, read, "SELECT balance FROM " + prefix + "wallet WHERE id=1") == 10);
            read.Commit();
        }
        Execute(admin, null, "UPDATE " + prefix + "wallet SET balance=10 WHERE id=1");
        using (var barrier = new Barrier(2))
        {
            var tasks = new[] { (First: 1, Second: 2), (First: 2, Second: 1) }.Select(pair => Task.Run(() =>
            {
                using var db = MariaStage.Open(config); using var tx = db.BeginTransaction(IsolationLevel.ReadCommitted);
                try
                {
                    Execute(db, tx, "UPDATE " + prefix + "wallet SET balance=balance+1 WHERE id=" + pair.First);
                    if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new InvalidOperationException("Deadlock fixture barrier timeout");
                    Execute(db, tx, "UPDATE " + prefix + "wallet SET balance=balance+1 WHERE id=" + pair.Second);
                    tx.Commit(); return true;
                }
                catch (MySqlException error) when (error.Number == 1213) { tx.Rollback(); return false; }
            })).ToArray();
            Task.WaitAll(tasks); Check(tasks.Count(t => t.Result) == 1);
        }
        Check(Scalar(admin, null, "SELECT balance FROM " + prefix + "wallet WHERE id=1") == 11);
        Check(Scalar(admin, null, "SELECT balance FROM " + prefix + "wallet WHERE id=2") == 21);
        JsonFiles.Create(Path.Combine(output, "maria-selftest-receipt.json"), new { Passed = true, Assertions = assertions, TransportRoundtrip = true,
            StatementTimeoutRequiresTransactionRollback = true, DeadlockExactlyOneCommit = true, ConsistentReadSnapshot = true, RuntimeGameplayValidated = false });
        Program.Print(new { State = "maria_selftest_passed", Assertions = assertions, RuntimeGameplayValidated = false });
    }
    static void Execute(MySqlConnection db, MySqlTransaction? tx, string sql)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
    static long Scalar(MySqlConnection db, MySqlTransaction? tx, string sql)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
