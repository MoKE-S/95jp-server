using DfoServer.Game;
using DfoServer.Game.Dungeons;

namespace DfoServer.Network.Protocol;

internal sealed class DungeonDeathWaveReader(ConnectionContext connection)
{
    static readonly TimeSpan Window = TimeSpan.FromMilliseconds(2);
    readonly Queue<Packet> buffered = new();
    Task<byte[]>? pending;
    bool lastWasBuffered;

    internal static bool IsDeath(Packet packet) => packet is { Kind: 1, Opcode: (ushort)CmdPacketType.DIE_MONSTER };

    internal async Task<Packet> ReadAsync()
    {
        lastWasBuffered = buffered.TryDequeue(out var queued);
        if (lastWasBuffered) return queued!;
        var reading = pending ?? connection.ReadAsync();
        pending = null;
        return GameFrame.ParseClient(await reading);
    }

    // 保留唯一在途读，不取消半包。非死亡帧留给原分派，且总窗口不随来包延长。
    internal async Task<IReadOnlyList<Packet>?> CollectAsync(Packet first, Func<Packet, bool> isOrdinary)
    {
        if (lastWasBuffered || !isOrdinary(first)) return null;
        using var collect = DirectoryMetrics.Begin("wave.collect", false);
        var deadline = Task.Delay(Window, connection.Stop);
        var wave = new List<Packet> { first };
        while (wave.Count < SinglePlayerDungeonRun.MaximumGrowthWaveSize)
        {
            pending ??= connection.ReadAsync();
            if (!pending.IsCompleted && await Task.WhenAny(pending, deadline) != pending) break;
            if (!pending.IsCompletedSuccessfully) break;
            Packet next;
            try { next = GameFrame.ParseClient(pending.Result); }
            catch (InvalidDataException) { break; } // 原收包循环处理坏帧，已缓存有效请求先按序执行。
            pending = null;
            if (!IsDeath(next) || !isOrdinary(next))
            {
                buffered.Enqueue(next);
                break;
            }
            wave.Add(next);
            if (deadline.IsCompleted) break;
        }
        return wave;
    }

    internal void ReplayTail(IReadOnlyList<Packet> wave)
    {
        var tail = buffered.ToArray();
        buffered.Clear();
        foreach (var packet in wave.Skip(1)) buffered.Enqueue(packet);
        foreach (var packet in tail) buffered.Enqueue(packet);
    }
}
