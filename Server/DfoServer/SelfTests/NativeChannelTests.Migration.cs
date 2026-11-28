using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Protocol;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class NativeChannelTests
{
    static async Task PeerMigrationAsync(string root)
    {
        string directory = Path.Combine(root, "migration");
        using var log = new ServerLog(directory);
        var online = new OnlineSessionDirectory();
        var owners = new AccountOwners();
        using var owner = owners.Acquire("multi-line", () => { });
        using var otherOwner = owners.Acquire("other-line", () => { });
        using var mainStop = new CancellationTokenSource();
        using var otherStop = new CancellationTokenSource();
        var point = new Location(1, 0, 10, 10);
        var towns = new TownCatalog(new(), point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
        var session = new GameSession(null!, towns, owner);
        var other = new GameSession(null!, towns, otherOwner);
        online.Register(owner, session); online.Register(otherOwner, other);
        await using var sender = new GameConnectionSender(owner, Stream.Null, mainStop, 1, (_, _, _, _, _) => { });
        await using var otherSender = new GameConnectionSender(otherOwner, Stream.Null, otherStop, 2, (_, _, _, _, _) => { });
        var gameAddress = IPAddress.Parse("10.0.0.10");
        var context = new GameConnectionContext(new(101, gameAddress, Stream.Null, mainStop), owner, session, sender);
        var otherContext = new GameConnectionContext(new(102, IPAddress.Parse("::ffff:10.0.0.20"), Stream.Null, otherStop), otherOwner, other, otherSender);
        var channel = new NativeChannel(new(), online, log);
        var running = new List<(CancellationTokenSource Stop, WaitingStream Stream, Task Task)>();
        channel.Start();
        try
        {
            using var registration = channel.Register(context);
            using var otherRegistration = channel.Register(otherContext);
            var migrated = Bind("10.0.0.11", 201);
            await migrated.Stream.WaitForReadAsync();
            That(registration.Current is { IsAlive: true } current && current.Peer.Equals(IPAddress.Parse("10.0.0.11")),
                "无原生租约时允许合法Token从云电脑不同出口绑定");
            using (var rejectedStop = new CancellationTokenSource())
            using (var rejectedStream = new WaitingStream(registration.Token))
                await Rejected(channel.RunAsync(new(202, IPAddress.Parse("10.0.0.20"), rejectedStream, rejectedStop)));
            That(!migrated.Stop.IsCancellationRequested, "他人在线主连接IP不能顶替已漂移租约，IPv4映射地址也必须识别");

            // 首包为空已经记过诊断；后续非空拒收即便主命令门繁忙仍要独立记录。
            await session.CommandGate.WaitAsync();
            try
            {
                await migrated.Stream.FeedAsync(NativeFrame.Build(registration.Token, otherRegistration.Token, [0xFF]));
                await migrated.Stream.WaitForReadAsync();
            }
            finally { session.CommandGate.Release(); }
            log.Flush();
            using (var input = new StreamReader(new FileStream(Path.Combine(directory, "server.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            {
                var events = input.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line)).ToArray();
                try
                {
                    var rejects = events.Where(x => x.RootElement.GetProperty("Kind").GetString() == "native_unimplemented")
                        .Select(x => x.RootElement.GetProperty("Detail")).ToArray();
                    That(rejects.Count(x => x.GetProperty("Length").GetInt32() == 0) == 1 &&
                        rejects.Count(x => x.GetProperty("Length").GetInt32() > 0) == 1,
                        "首个空帧不吞后续非空拒收诊断，各类只记一次");
                    var payload = rejects.Single(x => x.GetProperty("Length").GetInt32() == 1);
                    That(payload.GetProperty("Route").GetUInt32() == otherRegistration.Token &&
                        payload.TryGetProperty("SourcePhase", out _) && payload.TryGetProperty("TargetPhase", out _) &&
                        payload.GetProperty("Connection").GetInt32() == 201 && payload.GetProperty("GameConnection").GetInt32() == 101,
                        "非空拒收包含Route/双方阶段和两连接身份，未输出正文");
                    That(events.Any(x => x.RootElement.GetProperty("Kind").GetString() == "native_peer_migrated"), "合法迁移明确记录");
                }
                finally { foreach (var row in events) row.Dispose(); }
            }
            var moved = Bind("10.0.0.12", 203);
            await Cancelled(migrated.Task);
            await moved.Stream.WaitForReadAsync();
            That(registration.Current!.Peer.Equals(IPAddress.Parse("10.0.0.12")), "已迁移租约可凭合法Token迁到第三个未占用出口");
            var original = Bind("::ffff:10.0.0.10", 204);
            await Cancelled(moved.Task);
            await original.Stream.WaitForReadAsync();
            using (var spoofStop = new CancellationTokenSource())
            using (var spoofStream = new WaitingStream(registration.Token))
                await Rejected(channel.RunAsync(new(205, IPAddress.Parse("10.0.0.13"), spoofStream, spoofStop)));
            That(!original.Stop.IsCancellationRequested, "存活原IP租约禁止异IP抢占，规范化IPv4映射地址");
            original.Stop.Cancel(); await Cancelled(original.Task);
            That(registration.Current is null, "断开后释放原IP保护租约");
            var afterClose = Bind("10.0.0.14", 206);
            await afterClose.Stream.WaitForReadAsync();
            That(!afterClose.Task.IsCompleted, "原IP租约已退出后合法云出口可恢复绑定");

            (CancellationTokenSource Stop, WaitingStream Stream, Task Task) Bind(string address, int id)
            {
                var stop = new CancellationTokenSource();
                var stream = new WaitingStream(registration.Token, empty: true);
                var task = channel.RunAsync(new(id, IPAddress.Parse(address), stream, stop));
                var tuple = (stop, stream, task); running.Add(tuple); return tuple;
            }
        }
        finally
        {
            channel.Stop();
            foreach (var row in running)
            {
                row.Stop.Cancel();
                try { await row.Task.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { }
                row.Stream.Dispose(); row.Stop.Dispose();
            }
        }
    }
}
