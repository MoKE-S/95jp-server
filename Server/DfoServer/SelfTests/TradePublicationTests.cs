using DfoServer.Game.Accounts;
using DfoServer.Game.Events;
using DfoServer.Network.Builders;
using DfoServer.Game.Session;
using DfoServer.Game.Trade;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Handlers;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class TradePublicationTests
{
    static async Task VerifyControlIdentity(string root, TcpTestResources resources)
    {
        var clock = new LukeRaidClockTests.Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        var repo = new CharacterRepository(Path.Combine(root, "trade-expiry.db"));
        var registry = new TradeRegistry();
        var online = new OnlineSessionDirectory();
        var owners = new AccountOwners();
        using var a = owners.Acquire("expirefirst", () => { });
        using var b = owners.Acquire("expiresecond", () => { });
        var config = AdventurerBenefitConfiguration.Default;
        var settings = new Game.Settings.GameDebugSettings
        {
            AdventurerBenefits = new(new(resources.Archive), config with
                { ReturningUntil = config.ReturningUntil.Add(b.Account, now + 1).Add(a.Account, now + 2) }, _ => { })
        };
        using var log = new ServerLog("", TextWriter.Null, fileEnabled: false);
        var handler = new TradeHandler(registry, online, resources.ItemResources.Items, resources.ItemResources.GoldLimits, log, clock);
        using var stopA = new CancellationTokenSource(); using var stopB = new CancellationTokenSource();
        List<(ushort Op, byte[] Body)> left = [], right = [];
        await using var writerA = new GameConnectionSender(a, Stream.Null, stopA, 0, (_, op, _, body, _) => left.Add((op, body.ToArray())));
        await using var writerB = new GameConnectionSender(b, Stream.Null, stopB, 0, (_, op, _, body, _) => right.Add((op, body.ToArray())));
        GameConnectionContext Open(AccountOwners.Lease lease, int id, GameConnectionSender writer, CancellationTokenSource stop)
        {
            repo.Create(lease, new(lease.Account, resources.Towns.Room, resources.Towns.InitialReturn));
            var session = new GameSession(repo, resources.Towns, lease, debugSettings: settings, timeProvider: clock);
            session.Select(0); session.MarkReady(); online.Register(lease, session);
            online.RegisterConnection(id, session, (_, _, _) => { }, guardedProbe: (op, body, action, guard) =>
                writer.TryPost(0, op, body, action, guard));
            return new(new(id, System.Net.IPAddress.Loopback, Stream.Null, stop), lease, session, writer);
        }
        async Task Hold(GameConnectionSender writer, Func<Task> action)
        {
            using var resume = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            writer.TryPost(0, 9999, [], "trade_barrier", afterWritten: () =>
            {
                entered.SetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            });
            try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await action(); }
            finally { resume.Set(); }
            await writer.DrainAsync();
        }
        var first = Open(a, 11, writerA, stopA); var second = Open(b, 12, writerB, stopB);
        var pa = first.Session.CapturePlayerTrade()!.Value.Participant;
        var pb = second.Session.CapturePlayerTrade()!.Value.Participant;
        var request = new Packet(1, 10, [.. BitConverter.GetBytes(pb.CharacterId), 1, 42, 0, 0, 0, 0, 0, 0, 0]);
        var accept = new Packet(1, 11, [.. BitConverter.GetBytes(pa.CharacterId), 1, 0, 0, 0, 0]);
        await Hold(writerB, async () =>
        {
            var display = second.Session.PublicCharacter(pb.CharacterId)!;
            That(display.ReturningAdventurerType == 1 && await handler.TryInviteAsync(first, request), "回归到期前邀请已送入对端队列");
            clock.Advance(1);
            That(!display.IsCurrent() && display.Online(), "7写出前仅展示过期");
        });
        That(left is [(10, [1])] && right is [(9999, _), (7, _)], "邀请成功且不误报离线");
        Bytes(right[1].Body, TradePackets.Invite(pa.CharacterId, 42, (uint)now), "到期后7的双方和令牌不变");
        var pending = registry.Find(pa)!.Value;
        await Hold(writerA, async () =>
        {
            var display = first.Session.PublicCharacter(pa.CharacterId)!;
            That(display.ReturningAdventurerType == 1 && await handler.TryRespondAsync(second, accept), "接受成功已排入8");
            clock.Advance(1);
            That(!display.IsCurrent() && display.Online() && clock.PendingOneShots.Length == 0, "8写出前仅展示过期，邀请计时已撤销");
        });
        That(left is [(10, _), (9999, _), (8, _)] && right is [(9999, _), (7, _), (11, _)] &&
            registry.Find(pa) is { Accepted: true } x && registry.Find(pb) is { Accepted: true } y && x.Id == pending.Id && x.Id == y.Id,
            "同一交易双方均接受，得到一次8及一次11");
        Bytes(left[2].Body, TradePackets.Accepted(pb.CharacterId, 42, (uint)now + 1), "已接受8不能随回归展示过期消失");
        Bytes(right[2].Body, TradePackets.ResponseAck(pa.CharacterId), "接受成功11不误报离线");
        handler.Release(pa, pending); await writerB.DrainAsync(); left.Clear(); right.Clear();
        await handler.TryInviteAsync(first, request); await writerB.DrainAsync();
        AccountOwners.Lease? next = null;
        try
        {
            await Hold(writerA, async () =>
            {
                That(await handler.TryRespondAsync(second, accept), "接管反例先接受");
                next = owners.Acquire(b.Account, () => { });
            });
            That(!b.IsCurrent && left is [(10, [1]), (9999, _)], "真实接管应答者后，旧8不能送达仍在线的邀请者");
            handler.Release(pb); await writerA.DrainAsync();
            That(left.Last().Op == 16 && registry.Find(pa) is null && registry.Find(pb) is null, "接管清理只关闭原实例");
        }
        finally { next?.Dispose(); }
    }

    internal static async Task RunAsync(string root, TcpTestResources resources)
    {
        await VerifyControlIdentity(root, resources);
        var registry = new TradeRegistry();
        var online = new OnlineSessionDirectory();
        var repo = new CharacterRepository(Path.Combine(root, "trade-publication.db"));
        var owners = new AccountOwners();
        using var a = owners.Acquire("tradefirst", () => { });
        using var b = owners.Acquire("tradesecond", () => { });
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_923));
        using var log = new ServerLog("", TextWriter.Null, fileEnabled: false);
        var handler = new TradeHandler(registry, online, resources.ItemResources.Items, resources.ItemResources.GoldLimits, log, clock);
        using var stop = new CancellationTokenSource(); using var peerStop = new CancellationTokenSource();
        using var stream = new GameSenderBudgetTests.HeldStream();
        List<ushort> frames = [];
        await using var sender = new GameConnectionSender(a, Stream.Null, stop, 0, (_, _, _, _, _) => { });
        await using var peer = new GameConnectionSender(b, stream, peerStop, 0, (_, op, _, _, _) => frames.Add(op));
        GameSession Open(AccountOwners.Lease owner, int id, GameConnectionSender writer)
        {
            repo.Create(owner, new(owner.Account, resources.Towns.Room, resources.Towns.InitialReturn));
            var session = new GameSession(repo, resources.Towns, owner);
            session.Select(0); session.MarkReady(); online.Register(owner, session);
            online.RegisterConnection(id, session, (_, _, _) => { }, guardedProbe: (op, data, action, guard) =>
                writer.TryPost(0, op, data, action, guard));
            return session;
        }
        var first = Open(a, 1, sender); var second = Open(b, 2, peer);
        var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, Stream.Null, stop), a, first, sender);
        var pa = first.CapturePlayerTrade(false)!.Value.Participant;
        var pb = second.CapturePlayerTrade(false)!.Value.Participant;
        var pc = new TradeParticipant(500, 1, 1);
        var request = new Packet(1, 10, [.. BitConverter.GetBytes(pb.CharacterId), 1, .. new byte[8]]);
        await handler.TryInviteAsync(context, request);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var old = registry.Find(pa)!.Value;
        handler.Release(pa, old);
        await handler.TryInviteAsync(context, request);
        stream.Release.SetResult();
        await peer.DrainAsync();
        That(frames.SequenceEqual<ushort>([7, 7]) && registry.Find(pa) is { } active && active.Id != old.Id,
            "已投递的旧邀请后排入断线关闭，写泵冻结期间同角色重邀，旧16不误关新窗");
        clock.AdvanceMillisecondsWithoutCallbacks(29999);
        That(!registry.Invite(pc, pa, 3, clock, out _), "毫秒偏移的第29.999秒仍忙，不能按整秒早退");
        clock.AdvanceMillisecondsWithoutCallbacks(1);
        That(registry.Invite(pc, pa, 3, clock, out var id), "定时线程未调度时第三人触发精确30秒惰性过期");
        await peer.DrainAsync();
        That(frames.SequenceEqual<ushort>([7, 7, 16]) && registry.Find(pb) is null, "原对端收到且只收到一次关闭通知");
        That(registry.Accept(pa, pc, clock, out _, out _, id), "新邀请在旧计时回调前接受");
        handler.Release(pa, old); clock.Advance(60);
        That(registry.Find(pa) is { Accepted: true } && registry.Cancel(pc, id) is not null &&
            registry.Find(pa) is null && registry.Find(pb) is null && registry.Find(pc) is null && clock.PendingOneShots.Length == 0,
            "迟到清理不误拆接受态，终止后双方与时钟归零");
        That(registry.Invite(pa, pb, 4, clock, out var firstId) && registry.Cancel(pa, firstId) is { } prior &&
            registry.Invite(pa, pb, 5, clock, out var nextId) && registry.Cancel(pb, nextId) is { } last &&
            !registry.CanClose(pb, prior) && registry.CanClose(pb, last), "后继邀请也结束，旧关闭守卫仍不能重新成立");
    }
}
