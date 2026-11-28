using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class FiendwarAutoReturnTests
{
    internal static void RunCore()
    {
        int before = Count;
        using var owner = new AccountOwners().Acquire("fiendwar-auto-token", () => { });
        var session = new GameSession(null!, null!, owner);
        for (int i = 0; i < 128; i++)
        {
            var old = session.BeginFiendwarClearAutoReturn();
            var current = session.BeginFiendwarClearAutoReturn();
            That(old.IsCancellationRequested && session.IsFiendwarClearAutoReturnCurrent(current), "新报告取消旧令牌而保留新令牌");
            session.CancelFiendwarClearAutoReturn(old);
            old.Dispose();
            That(session.IsFiendwarClearAutoReturnCurrent(current), "旧任务finally不能取消后继令牌");
            Parallel.Invoke(() => session.CancelFiendwarClearAutoReturn(), () =>
            {
                try { session.CancelFiendwarClearAutoReturn(current); }
                finally { current.Dispose(); }
            });
            That(!session.IsFiendwarClearAutoReturnCurrent(current), "并发取消/任务释放无ObjectDisposedException且不残留当前引用");
            Reject<ObjectDisposedException>(() => _ = current.Token, "任务归属的CTS最终已释放");
        }
        Console.WriteLine($"PASS {Count - before} 漩涡自动返城令牌替换、并发取消与释放断言");
    }
}
