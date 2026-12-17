using System.Diagnostics;
using System.Net;
using DfoServer.Game;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Network;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class DeathWaveSchedulingTests
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync()
    {
        long second = Stopwatch.Frequency;
        foreach (int finished in new[] { 0, 1, 2, 3 })
        {
            var (total, occupied) = DirectoryMetrics.HotSelection.Split(second, finished * second, 3 * second);
            That(total == 2 * TimeSpan.TicksPerSecond && occupied == Math.Max(0, finished - 1) * TimeSpan.TicksPerSecond,
                "写泵空闲、前项跨入队、前项恰好结束的占用与唤醒时间互斥");
        }
        That(new[] { 4, 5, 13, 24 }.All(type => PvpArenaDirectoryProjection.Supports(type)) &&
            new int?[] { null, 0, 8, 10, 56 }.All(type => !PvpArenaDirectoryProjection.Supports(type)),
            "决斗房间目录按原固定类型订阅，不误用含类型8的落地规则");
        await PumpAsync();
        await AdmissionAsync();
        await MembersAsync();
        await ReaderAsync();
    }

    static async Task PumpAsync()
    {
        if (!DirectoryMetrics.Enabled) return;
        var owners = new AccountOwners();
        using var owner = owners.Acquire("queue", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new GameSenderBudgetTests.BatchOutput { HoldAt = 2 };
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        var sample = new DirectoryMetrics.HotSelection(sender.DiagnosticKey!);
        using var scope = new DirectoryMetrics.SelectionScope(sample);
        await sender.Send(1, 4, [1], "select_character");
        sender.Post(0, 22, [1], "prior");
        await stream.Entered.Task.WaitAsync(Deadline);
        var barrier = sender.Send(1, 1347, [1], "scene_event_ack");
        long held = Stopwatch.GetTimestamp();
        await Task.Delay(10);
        long minimum = Stopwatch.GetElapsedTime(held).Ticks;
        stream.Release.TrySetResult();
        await barrier.WaitAsync(Deadline);
        var split = sample.QueueTimes;
        That(split.Occupied >= minimum && split.Wakeup >= 0 && split.Occupied + split.Wakeup == split.Total,
            "前帧停在写流期间不能归入唤醒延迟，拆分之和精确等于队列总量");
    }

    static async Task AdmissionAsync()
    {
        var scheduler = new DeathWaveScheduler(16, 8);
        That(scheduler.TeamLimit == 2 && scheduler.MemberLimit == 4, "16 连接最多两支四人队同时提交");
        using var entered = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        int started = 0;
        var active = Enumerable.Range(0, 2).Select(_ => Task.Run(async () => await scheduler.CommitAsync(true, limit =>
        {
            Interlocked.Increment(ref started);
            entered.Signal();
            if (!release.Wait(Deadline)) throw new TimeoutException();
            return limit;
        }))).ToArray();
        try
        {
            That(entered.Wait(Deadline), "两队可并发进入");
            var next = scheduler.CommitAsync(true, limit => Interlocked.Increment(ref started));
            That(!next.IsCompleted && Volatile.Read(ref started) == 2, "第三队在组合锁外异步等待");
            release.Set();
            That(await next.AsTask().WaitAsync(Deadline) == 3, "释放后进入且仅执行一次");
        }
        finally { release.Set(); await Task.WhenAll(active).WaitAsync(Deadline); }
        var tiny = new DeathWaveScheduler(1, 1);
        That(tiny.MemberLimit == 1 && tiny.SoloLimit == 1 && tiny.TeamLimit == 1, "单连接不扇出");
        bool propagated = false;
        try { await tiny.CommitAsync<int>(true, _ => throw new IOException("rollback")); }
        catch (IOException) { propagated = true; }
        That(propagated, "故障必须传回原调用方");
        That(await tiny.CommitAsync(false, n => n).AsTask().WaitAsync(Deadline) == 1, "异常后共享许可归还");
    }

    static async Task MembersAsync()
    {
        var scheduler = new DeathWaveScheduler(64, 8);
        var accounts = new AccountOwners();
        var leases = Enumerable.Range(0, 4).Select(i => accounts.Acquire("wave" + i, () => { })).ToArray();
        var roster = leases.Select((lease, i) => (lease, (ushort)(i + 1))).ToArray();
        var calls = new int[4];
        using var entered = new Barrier(4);
        var original = new IOException("member failed");
        ValueTask<FormalDungeonDeathResult[]> Run(bool fail) => scheduler.CommitAsync(true, limit =>
            AccountOwners.Lease.ExecuteGroup(roster, () => PartyDungeonInstance.CommitWaveMembers(leases, true, limit, i =>
            {
                That(leases[i].IsExecuting && !leases[(i + 1) % 4].IsExecuting, "授权只限本账号");
                Reject<InvalidOperationException>(() => leases[(i + 1) % 4].Execute(() => true));
                if (!entered.SignalAndWait(Deadline)) throw new TimeoutException("四人没有重叠执行");
                if (fail && i == 1) throw original;
                Interlocked.Increment(ref calls[i]);
                return new(DungeonRunOutcome.Accepted, MonsterKey: (ushort)(i + 1));
            }, DirectoryMetrics.StartScheduling())));
        try
        {
            var rows = await Run(false);
            That(rows.Select(row => row.MonsterKey).SequenceEqual(new ushort[] { 1,2,3,4 }) && calls.All(n => n == 1),
                "四人并行仍与冻结输入逐位对齐");
            bool same = false;
            try { await Run(true); } catch (IOException failure) { same = ReferenceEquals(original, failure); }
            That(same && calls.SequenceEqual(new[] { 2,1,2,2 }), "一人异常不取消另外三人，原异常在全员收口后重抛");
            using var replacement = accounts.Acquire(leases[1].Account, () => { });
            bool stale = false;
            try { await Run(false); } catch (InvalidOperationException) { stale = true; }
            That(stale && calls.SequenceEqual(new[] { 2,1,2,2 }), "接管后整组陈旧名册不能开始写入");
            Reject<AccountOwners.Lease.StaleGenerationException>(() => leases[1].Execute(() => true));
            That(replacement.Execute(() => true) && leases.Where((_, i) => i != 1).All(l => l.Execute(() => true)),
                "新代次及其余三人均可独立使用自己的租约");
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
        That(accounts.TrackedAccounts == 0, "组锁、保留授权与租约均释放");
    }

    static async Task ReaderAsync()
    {
        using var stop = new CancellationTokenSource();
        using var input = new MemoryStream(GameFrame.Build(1, 1347, 3, [2]));
        var reader = new DungeonDeathWaveReader(new ConnectionContext(1, IPAddress.Loopback, input, stop));
        var first = new Packet(1, 39, []) { Sequence = 1 };
        var result = await reader.CollectAsync(first, _ => true);
        That(result is { Count: 1 }, "屏障不能并入击杀");
        reader.ReplayTail([first, first with { Sequence = 2 }]);
        var second = await reader.ReadAsync();
        That(second.Sequence == 2 && await reader.CollectAsync(second, _ => true) is null &&
            (await reader.ReadAsync()).Sequence == 3, "回退按原顺序逐包续读，不二次收集或吞屏障");
        using var slow = new SlowSynchronousPacket();
        var sync = new DungeonDeathWaveReader(new ConnectionContext(3, IPAddress.Loopback, slow, stop));
        var expired = await sync.CollectAsync(first, _ => true).WaitAsync(Deadline);
        That(expired is { Count: 1 } && slow.Reads == 2, "同步完成的超窗帧不并入本波");
        var retained = await sync.ReadAsync().WaitAsync(Deadline);
        That(retained.Sequence == 5 && retained.Body is [7] && slow.Reads == 2, "超窗同步帧由下一轮完整消费且不重读");
        using var paused = new PartialPacket();
        var delayed = new DungeonDeathWaveReader(new ConnectionContext(2, IPAddress.Loopback, paused, stop));
        var single = await delayed.CollectAsync(first, _ => true).WaitAsync(Deadline);
        That(single is { Count: 1 } && paused.Reads == 2, "收集超时保留半包且不启动第二次帧读取");
        paused.Resume.TrySetResult();
        That((await delayed.ReadAsync().WaitAsync(Deadline)).Sequence == 4 && paused.Reads == 2,
            "同一在途读续完后按原序交回命令循环");
    }

    static byte[] ClientDeath()
    {
        byte[] frame = [1, 39, 0, 14, 0, 0, 0, 0, 0, 0, 0, 5, 0, 7];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(7), GameFrame.Crc(frame.AsSpan(11)));
        return frame;
    }

    sealed class SlowSynchronousPacket() : MemoryStream(ClientDeath())
    {
        internal int Reads;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++Reads == 2) Thread.Sleep(10);
            return new(Read(buffer.Span));
        }
    }

    sealed class PartialPacket() : MemoryStream(GameFrame.Build(1, 39, 4, [1]))
    {
        internal int Reads;
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++Reads == 2) await Resume.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
