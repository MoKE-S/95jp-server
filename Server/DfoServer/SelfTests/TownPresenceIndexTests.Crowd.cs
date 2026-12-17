using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Projection;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class TownPresenceIndexTests
{
    // 最后一名读者在第一帧写入前停住，让整轮场景快照同时在队。其余连接一直读。
    sealed class EntryStream(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Blocked.TrySetResult();
            await Release.Task.WaitAsync(token);
            await base.WriteAsync(buffer, token);
        }
    }

    internal static async Task CrowdAsync(TownCatalog towns)
    {
        const int size = 320;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var owners = new AccountOwners();
        var town = new TownPresence(towns, new(2, 10));
        var peers = new List<(AccountOwners.Lease Owner, GameConnectionSender Sender, CancellationTokenSource Stop,
            NetworkStream Output, TcpClient? Client, Task Read)>();
        int failures = 0;
        using var observer = new TcpPeer(port);
        using var stream = new EntryStream(await listener.AcceptSocketAsync());
        try
        {
            for (ushort id = 1; id <= size; id++)
            {
                TcpClient? client = null;
                NetworkStream output = stream;
                Task read = Task.CompletedTask;
                if (id != size)
                {
                    client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, port);
                    output = new NetworkStream(await listener.AcceptSocketAsync(), ownsSocket: true);
                    read = client.GetStream().CopyToAsync(Stream.Null);
                }
                var stop = new CancellationTokenSource();
                var lease = owners.Acquire("crowd" + id, stop.Cancel);
                var sender = new GameConnectionSender(lease, output, stop, 0, (_, _, _, _, _) => { },
                    failed: (_, _) => Interlocked.Increment(ref failures));
                peers.Add((lease, sender, stop, output, client, read));
                if (id == size)
                {
                    sender.Post(1, 1347, [1], "hold");
                    await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                town.Join(lease, sender, new Character(id, 0, "Crowd" + id, 1, towns.InitialReturn, towns.InitialReturn));
                if (id % 64 == 0 && id < size)
                    await Task.WhenAll(peers.Select(p => p.Sender.DrainAsync()));
            }
            var last = peers[^1];
            Console.WriteLine($"CROWD n={town.Count} failed={failures} stopped={last.Stop.IsCancellationRequested}");
            That(town.Count == size && failures == 0 && !last.Stop.IsCancellationRequested, "同城入场不能挤掉正常连接");
            int chunks = last.Sender.PendingMessages;
            That(chunks == (size - 1 + 31) / 32, "按 32 人分块且不突破原队列容量");
            Console.WriteLine($"CROWD chunks={chunks}");
            stream.Release.TrySetResult();
            var barrier = last.Sender.Send(1, 1347, [2], "end");
            That(observer.Read() is { Kind: 1, Opcode: 1347, Body: [1] }, "首屏前屏障");
            for (ushort id = 1; id < size; id++)
            {
                var actor = observer.Read();
                That(actor is { Kind: 0, Opcode: 2 } && BinaryPrimitives.ReadUInt16LittleEndian(actor.Body.AsSpan(121)) == id,
                    "全部在场角色按原顺序各出现一次");
                That(observer.Read() is { Kind: 0, Opcode: 3 } && observer.Read() is { Kind: 0, Opcode: 23 } &&
                    observer.Read() is { Kind: 0, Opcode: 22 }, "每个入场的状态、区域与位置顺序完整");
            }
            That(observer.Read() is { Kind: 1, Opcode: 1347, Body: [2] }, "不能漏人、重复或越过尾屏障");
            await barrier;
            That(last.Sender.PendingBytes == 0, "分块入场释放预算");
        }
        finally
        {
            stream.Release.TrySetResult();
            foreach (var peer in peers.AsEnumerable().Reverse()) town.Remove(peer.Sender);
            foreach (var peer in peers)
            {
                if (!peer.Stop.IsCancellationRequested) await peer.Sender.DrainAsync();
                await peer.Sender.DisposeAsync();
                peer.Output.Dispose();
                await peer.Read.WaitAsync(TimeSpan.FromSeconds(5));
                peer.Client?.Dispose();
                peer.Owner.Dispose();
                peer.Stop.Dispose();
            }
        }
        That(failures == 0 && town.Count == 0 && owners.TrackedAccounts == 0 && peers.All(p => p.Sender.PendingBytes == 0),
            "全员退场后在场、队列及账号租约全部清空");
        Console.WriteLine($"CROWD enter={size - 1} failed={failures} presence={town.Count} leases={owners.TrackedAccounts}");
    }
}
