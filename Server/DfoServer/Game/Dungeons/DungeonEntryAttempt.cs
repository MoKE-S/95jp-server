using DfoServer.Game.Accounts;

namespace DfoServer.Game.Dungeons;

// 仅包围 CMD16 同步规划/安装栈，不跨 await。提交开始（包括结果未知）后不能再声称原选择可重试。
internal static class DungeonEntryAttempt
{
    [ThreadStatic] static bool? committing;
    internal static void BeginCommit()
    {
        if (committing.HasValue) committing = true;
    }

    internal static bool Recoverable(Exception error) => error is not (OutOfMemoryException or StackOverflowException or
        AccessViolationException or OperationCanceledException or AccountOwners.Lease.StaleGenerationException or
        ObjectDisposedException or System.Net.Sockets.SocketException or Game.Trade.PlayerTradeCommitUnknownException) &&
        (error is AggregateException many ? many.InnerExceptions.All(Recoverable) : error.InnerException is null || Recoverable(error.InnerException));

    internal static T Run<T>(Func<T> enter, Func<Exception, bool> busy, Action<Exception, bool> report, T rejected)
    {
        bool? previous = committing;
        committing = false;
        try { return enter(); }
        catch (Exception error) when (Recoverable(error) && !busy(error))
        {
            report(error, committing == true);
            if (committing == true) throw;
            return rejected;
        }
        finally { committing = previous; }
    }
}
