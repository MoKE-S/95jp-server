using DfoServer.GameWorld.Dungeons;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    const int ProbeLoadingTimeoutMilliseconds = 300;

    public static async Task RunLoadingTimeoutAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow);
        await using var fixture = new TcpTestFixture(source with { PartyLoadingTimeoutMilliseconds = ProbeLoadingTimeoutMilliseconds },
            Path.Combine(root, "party-loading-timeout"), resources: resources, clock: clock);
        await fixture.StartAsync();
        using (var group = Make("ldfirst"))
        {
            group.Join();
            group.Enter(3, 0);
            var survivor = group.Peers[1];
            var deadline = clock.GetUtcNow().AddMilliseconds(ProbeLoadingTimeoutMilliseconds);
            await clock.WaitForOneShotTimerAsync(deadline);
            survivor.Send(37, new byte[8]);
            NoLoadingRelease(group.All(survivor).SelectMany(rows => rows));
            int before = TimeoutCount(fixture);
            clock.Advance(TimeSpan.FromMilliseconds(ProbeLoadingTimeoutMilliseconds));
            await CheckTimedOutLoadingAsync(fixture, survivor, survivingSlot: 1, before);
        }
        using (var group = Make("ldnext"))
        {
            group.Join();
            group.Enter(3, 0);
            var initialDeadline = clock.GetUtcNow().AddMilliseconds(ProbeLoadingTimeoutMilliseconds);
            await clock.WaitForOneShotTimerAsync(initialDeadline);
            var survivor = group.Peers[0];
            survivor.Send(37, new byte[8]);
            NoLoadingRelease(group.All(survivor).SelectMany(rows => rows));
            clock.Advance(TimeSpan.FromMilliseconds(100));
            group.Peers[1].Send(37, new byte[8]);
            That(group.All(group.Peers[1]).All(rows => rows.Count(p => p is { Kind: 0, Opcode: 30 }) == 1),
                "最后一人在阈值前补报，两个连接各收一次加载完成");
            MoveNext(group);
            var nextDeadline = clock.GetUtcNow().AddMilliseconds(ProbeLoadingTimeoutMilliseconds);
            await clock.WaitForOneShotTimerAsync(nextDeadline);
            survivor.Send(37, new byte[8]);
            NoLoadingRelease(group.All(survivor).SelectMany(rows => rows));
            clock.Advance(initialDeadline - clock.GetUtcNow());
            NoLoadingRelease(group.All().SelectMany(rows => rows));
            That(clock.GetUtcNow() < nextDeadline, "旧代次到达期限时两个真实连接仍在线，新房仍独立等待");
            int before = TimeoutCount(fixture);
            clock.Advance(nextDeadline - clock.GetUtcNow());
            await CheckTimedOutLoadingAsync(fixture, survivor, survivingSlot: 0, before);
        }
        foreach (bool disconnect in new[] { false, true })
        {
            using var group = Make(disconnect ? "lddrop" : "ldleft");
            group.Join();
            group.Enter(3, 0);
            var survivor = group.Peers[1];
            var deadline = clock.GetUtcNow().AddMilliseconds(ProbeLoadingTimeoutMilliseconds);
            await clock.WaitForOneShotTimerAsync(deadline);
            int before = TimeoutCount(fixture);
            survivor.Send(37, new byte[8]);
            NoLoadingRelease(group.All(survivor).SelectMany(rows => rows));
            if (disconnect) group.Peers[0].Dispose();
            else { group.Peers[0].Send(13); Drain(group.Peers[0]); }
            if (disconnect) survivor.Expect(0, 6);
            CheckRelease(Drain(survivor), 1);
            clock.Advance(deadline - clock.GetUtcNow() + TimeSpan.FromMilliseconds(1));
            NoLoadingRelease(Drain(survivor));
            That(TimeoutCount(fixture) == before, "主动退队和断线收尾后旧计时器不再执行");
        }
        await EvildomWarTcpTests.RunLoadingTimeoutAsync(source with { PartyLoadingTimeoutMilliseconds = ProbeLoadingTimeoutMilliseconds }, root, resources);

        Coop Make(string name) => new(fixture, resources, name, new(38, 2, 1085, 249), [3145], 95, 2);
        void MoveNext(Coop group)
        {
            group.Clear();
            var maze = resources.Dungeons.Get(3).Mazes.Single(m => m.SourceOrdinal == group.Information[7]);
            var from = new DungeonPoint(group.Map[0], group.Map[1]);
            var next = maze.StaticTopology.Links!.Where(edge => edge.First == from || edge.Second == from)
                .Select(edge => edge.First == from ? edge.Second : edge.First).First();
            group.Move((byte)next.X, (byte)next.Y);
        }
    }

    internal static void NoLoadingRelease(IEnumerable<WirePacket> packets) =>
        That(packets.All(p => p is not ({ Kind: 0, Opcode: 30 } or { Kind: 1, Opcode: 37 })), "缺报时加载屏障仍等待");

    internal static async Task CheckTimedOutLoadingAsync(TcpTestFixture fixture, TcpPeer survivor, byte survivingSlot, int before)
    {
        survivor.Expect(0, 6);
        CheckRelease(Drain(survivor), survivingSlot);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var rows = fixture.Events().Where(row => row.GetProperty("Kind").GetString() == "party_loading_timeout").ToArray();
            if (rows.Length > before || watch.Elapsed >= TimeSpan.FromSeconds(3))
            {
                That(rows.Length == before + 1 && rows[^1].GetProperty("Detail").GetProperty("Disconnected").GetInt32() == 1,
                    "本次只取消仍未上报的一个连接");
                return;
            }
            await Task.Delay(20);
        }
    }

    internal static int TimeoutCount(TcpTestFixture fixture) => fixture.Events().Count(row => row.GetProperty("Kind").GetString() == "party_loading_timeout");

    static void CheckRelease(WirePacket[] rows, byte slot)
    {
        int host = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 26 } && p.Body.SequenceEqual(new[] { slot }));
        int release = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 30 });
        That(host >= 0 && release > host && rows.Count(p => p is { Kind: 0, Opcode: 30 }) == 1 &&
            rows.Count(p => p is { Kind: 1, Opcode: 37, Body: [1] }) == 1,
            "剩余成员先迁移主机，再各收一次原加载应答及解除通知");
    }
}
