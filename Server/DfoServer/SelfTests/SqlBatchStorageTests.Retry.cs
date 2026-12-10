using System.Data.Common;
using DfoServer.Persistence;
using MySqlConnector;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class SqlBatchStorageTests
{
    static void VerifyRetryTransactions(MariaDbAccountDatabase database, DbConnection monitor)
    {
        int before = Count;
        Execute(monitor, null, "CREATE TABLE retry_fixture (id INT PRIMARY KEY, value INT NOT NULL) ENGINE=InnoDB");
        Execute(monitor, null, "INSERT INTO retry_fixture VALUES(1,0)");
        Check(1213, 1, 2, shouldCommit: true);
        Check(1205, 2, 3, shouldCommit: true);
        Check(1213, 3, 3, shouldCommit: false);
        Check(1064, 1, 1, shouldCommit: false);
        var repo = new AuthenticationRepository(database);
        That(repo.TryUpdate("load000", 1, null, true) is { Disabled: true, Revision: 2 } &&
            repo.TryUpdate("load000", 1, null, false) is null && repo.Find("load000") is { Disabled: true, Revision: 2 },
            "实际 MariaDB CAS 入口只提交一次并拒绝陈旧版本");
        Console.WriteLine($"PASS MariaDB retry fixture: {Count - before} assertions");

        void Check(int number, int failures, int expectedAttempts, bool shouldCommit)
        {
            Execute(monitor, null, "UPDATE retry_fixture SET value=0 WHERE id=1");
            int attempts = 0;
            var notices = new List<int>();
            MySqlException? lastError = null;
            bool committed = false;
            try
            {
                committed = database.RunReplayableWrite("retry_fixture", (db, tx) =>
                {
                    attempts++;
                    That(Scalar(db, tx, "SELECT value FROM retry_fixture WHERE id=1") == 0, "重试前无前一事务的部分写入");
                    Execute(db, tx, "UPDATE retry_fixture SET value=value+1 WHERE id=1");
                    if (attempts > failures) return true;
                    // 由真实驱动返回指定错误码，保留前面已成功的写入来验证显式回滚。
                    try { Execute(db, tx, $"SIGNAL SQLSTATE '45000' SET MYSQL_ERRNO={number}, MESSAGE_TEXT='retry fixture'"); }
                    catch (MySqlException error) { lastError = error; throw; }
                    throw new InvalidOperationException("MariaDB did not return fixture error");
                }, (code, attempt, delay) =>
                {
                    That(code == number && attempt == notices.Count + 1 && delay is >= 8 and <= 24, "重试事件记录原错误码、次数及短退避");
                    That(Scalar(monitor, null, "SELECT value FROM retry_fixture WHERE id=1") == 0, "退避前已确认回滚");
                    notices.Add(attempt);
                });
            }
            catch (MySqlException error)
            {
                That(!shouldCommit && ReferenceEquals(error, lastError), "超限或非瞬态错误原样传播");
            }
            That(attempts == expectedAttempts && notices.Count == expectedAttempts - 1 && committed == shouldCommit &&
                Scalar(monitor, null, "SELECT value FROM retry_fixture WHERE id=1") == (shouldCommit ? 1 : 0), "重试上限及一次提交结果正确");
        }
    }
}
