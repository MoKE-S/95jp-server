using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Testing;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class TownPresenceIndexTests
{
    internal static async Task SlowAsync(TownCatalog towns)
    {
        var owners = new AccountOwners();
        var town = new TownPresence(towns, new(2, 10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var reader = new TcpPeer(port);
        using var fastStream = new NetworkStream(await listener.AcceptSocketAsync(), ownsSocket: true);
        using var paused = new TcpClient { ReceiveBufferSize = 4096 };
        await paused.ConnectAsync(IPAddress.Loopback, port);
        using var socket = await listener.AcceptSocketAsync();
        socket.SendBufferSize = 4096;
        using var slowStream = new NetworkStream(socket);
        using var fastStop = new CancellationTokenSource();
        using var slowStop = new CancellationTokenSource();
        int failed = 0;
        using (var fastOwner = owners.Acquire("fast", fastStop.Cancel))
        using (var slowOwner = owners.Acquire("paused", slowStop.Cancel))
        await using (var fast = new GameConnectionSender(fastOwner, fastStream, fastStop, 0, (_, _, _, _, _) => { }))
        await using (var slow = new GameConnectionSender(slowOwner, slowStream, slowStop, 0, (_, _, _, _, _) => { },
            failed: (stage, _) => { if (stage == "pump") Interlocked.Increment(ref failed); }))
        await using (var source = new Peer(owners, town, 1))
        {
            var pos = towns.InitialReturn;
            Character Role(ushort id) => new(id, 0, "Peer" + id, 1, pos, pos);
            town.Join(source.Owner, source.Sender, Role(1));
            town.Join(fastOwner, fast, Role(2));
            town.Join(slowOwner, slow, Role(3));
            try
            {
                await Task.WhenAll(fast.DrainAsync(), slow.DrainAsync());
                // 对端从不读取，填满回环窗口但远低于连接的 2 MiB 预算。
                for (int i = 0; i < 12; i++) slow.Post(1, 1347, new byte[65520], "pressure");
                var watch = Stopwatch.StartNew();
                for (int i = 1; i <= 600; i++)
                {
                    var actor = Role(1) with { Position = pos with { X = (ushort)(pos.X + i) } };
                    town.Move(source.Owner, source.Sender, actor);
                    town.Refresh(source.Owner, source.Sender, actor);
                    if (i % 100 != 0) continue;
                    byte serial = (byte)(i / 100);
                    await fast.Send(1, 1347, [serial], "reliable").WaitAsync(TimeSpan.FromSeconds(2));
                    int x = -1;
                    bool refreshed = false;
                    while (true)
                    {
                        var frame = reader.Read();
                        if (frame.Kind == 1)
                        {
                            That(frame.Opcode == 1347 && frame.Body.SequenceEqual(new[] { serial }) && x == pos.X + i && refreshed,
                                "健康端可靠帧顺序与最新位置、刷新齐全");
                            break;
                        }
                        if (frame.Opcode == 22) x = BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(2));
                        if (frame.Opcode == 2) refreshed = true;
                    }
                }
                double elapsed = watch.Elapsed.TotalMilliseconds;
                That(!slowStop.IsCancellationRequested && slow.PendingMoves == 1 && slow.PendingMessages <= 13,
                    "慢读端只保留最新未发移动与外观，未按消息数误拒绝");
                var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = slowStop.Token.Register(() => canceled.TrySetResult());
                await canceled.Task.WaitAsync(TimeSpan.FromSeconds(7));
                town.Remove(slow);
                await slow.DisposeAsync();
                That(failed == 1 && slow.PendingBytes == 0 && slow.PendingMoves == 0 && !fastStop.IsCancellationRequested,
                    "只隔离写超时端且清空滞留消息");
                await fast.Send(1, 1347, [7], "after");
                That(reader.Read() is { Kind: 0, Opcode: 6, Body: [3,0] } && reader.Read() is { Kind: 1, Opcode: 1347, Body: [7] },
                    "健康端只收到一次精确离场，后续可靠应答正常");
                Console.WriteLine($"SLOW fastMs={elapsed:F2} timeoutMs={watch.ElapsedMilliseconds} isolated={failed} pending={slow.PendingBytes}");
            }
            finally { town.Remove(slow); town.Remove(fast); }
        }
        That(town.Count == 0 && owners.TrackedAccounts == 0, "慢端测试没有残留在场和账号租约");
    }
}
