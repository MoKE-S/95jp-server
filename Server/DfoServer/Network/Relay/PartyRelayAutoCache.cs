// 定级：一级（失败样本只影响后续同账号、同出口的玩家对）。
namespace DfoServer.Network.Relay;

internal sealed class PartyRelayAutoCache(TimeProvider clock)
{
    static readonly TimeSpan Lifetime = TimeSpan.FromHours(5);
    const int Capacity = 4096;
    internal readonly record struct Peer(string Account, uint Address);
    internal readonly record struct Pair(Peer First, Peer Second)
    {
        internal static Pair Of(Peer a, Peer b) => string.CompareOrdinal(a.Account, b.Account) < 0 ||
            (a.Account == b.Account && a.Address <= b.Address) ? new(a, b) : new(b, a);
    }

    // 由中继 gate 串行调用，时间戳仅在新的独立样本写入时更新。
    readonly Dictionary<Pair, long> failed = [];
    internal bool Contains(Pair pair) => failed.TryGetValue(pair, out long at) && clock.GetElapsedTime(at) < Lifetime;
    internal int FailedPeers(Peer peer) => failed.Count(row =>
        (row.Key.First == peer || row.Key.Second == peer) && clock.GetElapsedTime(row.Value) < Lifetime);

    internal void Record(Pair pair)
    {
        if (failed.Count >= Capacity && !failed.ContainsKey(pair))
            failed.Remove(failed.MinBy(row => row.Value).Key);
        failed[pair] = clock.GetTimestamp();
    }
}
