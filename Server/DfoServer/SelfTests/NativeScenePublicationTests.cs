using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Network;
using System.Net;
using System.Threading.Channels;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class NativeScenePublicationTests
{
    internal static Task RunCoreAsync()
    {
        int before = Count;
        var owners = new AccountOwners();
        using var first = owners.Acquire("native-publish-a", () => { });
        using var second = owners.Acquire("native-publish-b", () => { });
        int firstPublished = 0, secondPublished = 0;
        first.BeforeUnlock = () => { That(first.IsExecuting, "只读发布回调仍持原owner锁"); firstPublished++; };
        second.BeforeUnlock = () => { That(second.IsExecuting, "组合发布仍持第二owner锁"); secondPublished++; };
        first.Execute(() =>
        {
            first.Execute(() => true);
            That(firstPublished == 0, "同账号重入不能提前发布半途状态");
            return true;
        });
        That(firstPublished == 1, "最外层单owner边界仅发布一次");
        AccountOwners.Lease.ExecuteTogether(first, second, () =>
        {
            first.Execute(() => true); second.Execute(() => true);
            That(firstPublished == 1 && secondPublished == 0, "双owner业务未完成前不发布任一中途状态");
            return true;
        });
        That(firstPublished == 2 && secondPublished == 1, "双owner退出在全员锁仍持有时统一发布");
        var members = new (AccountOwners.Lease Owner, ushort Character)[] { (first, 1), (second, 2) };
        AccountOwners.Lease.ExecuteGroup(members, () =>
        {
            AccountOwners.Lease.ExecuteGroup(members, () => first.Execute(() => true));
            That(firstPublished == 2 && secondPublished == 1, "固定组重入不发布半个组的场景");
            return true;
        });
        That(firstPublished == 3 && secondPublished == 2, "固定组退出覆盖所有成员");
        Reject<InvalidDataException>(() => first.Execute<bool>(() => throw new InvalidDataException("fixture")),
            "业务异常仍沿原异常传播");
        That(firstPublished == 4, "异常收尾也发布最终有效状态或失效空值");
        That(AccountOwners.Lease.TryExecuteLukeDisconnect(members, () => true, out bool result) && result &&
            firstPublished == 5 && secondPublished == 3, "零等待断线组成功路径同样统一收尾发布");
        Console.WriteLine($"PASS {Count - before} Native只读状态最外层发布边界断言");
        return Task.CompletedTask;
    }

    internal static async Task RejectQueuedAsync(GameSession session, FormalDungeonReceipt capture, Action invalidate)
    {
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        var connection = new ConnectionContext(101, IPAddress.Loopback, stream, stop);
        await using var sender = new NativeConnectionSender(connection, CancellationToken.None, connection.Disconnect);
        byte[] marker = NativeFrame.Build(1, 2, [0xA0]), old = NativeFrame.Build(1, 2, [0xB0]), barrier = NativeFrame.Build(1, 2, [0xC0]);
        That(sender.Post(marker, () => true), "真实Native写泵先持有受控首帧");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            That(sender.Post(old, () => session.CanPublishNativeScene(capture)), "旧场景帧先排队，等待出泵复验");
            invalidate();
            That(!session.CanPublishNativeScene(capture), "生命周期变化完成后旧场景守卫立即失败");
            That(sender.Post(barrier, () => true), "原写泵仍可发送无场景测试屏障");
        }
        finally { stream.Release.TrySetResult(); }
        Bytes(await stream.Written.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)), marker, "首帧正常出泵");
        Bytes(await stream.Written.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)), barrier,
            "排队旧帧被实际写泵跳过，后续屏障紧随首帧");
    }

    sealed class HeldStream : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Channel<byte[]> Written = Channel.CreateBounded<byte[]>(4);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await Written.Writer.WriteAsync(buffer.ToArray(), cancellationToken);
        }
    }
}
