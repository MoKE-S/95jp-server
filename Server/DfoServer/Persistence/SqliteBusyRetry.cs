using Microsoft.Data.Sqlite;
using System.Data.Common;
using MySqlConnector;

namespace DfoServer.Persistence;

// SQLite 忙锁（SQLITE_BUSY=5 / SQLITE_LOCKED=6）表示写锁正被其他连接占用，不是连接或业务故障。
// 只对这两类错误做有界重试；约束冲突、损坏等其它 SqliteException 仍按原语义向上抛出。
internal static class SqliteBusyRetry
{
    // 只在可重放事务体最终一次忙锁且 ROLLBACK 已确认时标记，提交结果未知不能当作业务失败。
    internal static readonly object RolledBackAttempts = DfoServer.Game.Characters.ConfirmedWriteRollback.Attempts;
    const int SqliteBusy = 5;
    const int SqliteLocked = 6;

    // 各次重试前的等待（毫秒），合计不超过约 375ms；抖动避免同时撞锁的连接在固定间隔上再次互撞。
    internal static readonly int[] DelaysMilliseconds = [25, 50, 100, 200];

    // 单次业务包含首次尝试与全部重试，用于日志记录实际尝试次数。
    public static int MaxAttempts => DelaysMilliseconds.Length + 1;

    public static bool IsBusy(Exception error) =>
        error is SqliteException sqlite && sqlite.SqliteErrorCode is SqliteBusy or SqliteLocked ||
        error is MySqlException { Number: 1205 or 1213 };

    // 重试耗尽后仍抛出最后一次忙锁异常，由调用方决定记录并跳过当前请求。
    public static async Task<T> ExecuteAsync<T>(Func<Task<T>> work, CancellationToken stop)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await work();
            }
            catch (SqliteException error) when (IsBusy(error) && attempt < MaxAttempts)
            {
                int delay = DelaysMilliseconds[attempt - 1];
                await Task.Delay(delay + Random.Shared.Next(delay / 2 + 1), stop);
            }
        }
    }

    // 分发层入口：忙锁重试耗尽时只回调一次并返回 false（调用方记录后跳过当前包，会话保持）；
    // 其它数据库错误不进入该分支，保持原有的向上抛出与断线语义。
    public static async Task<(bool Completed, T Value)> TryExecuteAsync<T>(Func<Task<T>> work, CancellationToken stop,
        Action<DbException, int>? exhausted = null)
    {
        try
        {
            return (true, await ExecuteAsync(work, stop));
        }
        catch (SqliteException error) when (IsBusy(error))
        {
            exhausted?.Invoke(error, MaxAttempts);
            return (false, default!);
        }
        catch (MySqlException error) when (IsBusy(error))
        {
            // 事务栈已退出并回滚。Maria只跳过本包，不自动重放含运行态变更的整笔业务；
            // 网络/COMMIT结果未知不属于1205/1213，继续交原恢复链处理。
            exhausted?.Invoke(error, error.Data[RolledBackAttempts] is int attempts ? attempts : 1);
            return (false, default!);
        }
    }
}
