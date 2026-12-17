using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class ConnectionCapacityTests
{
    internal static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        const int limit = 256;
        That(new ServerOptions().MaxGameConnections == 1024, "游戏连接默认容量");
        foreach (int invalid in new[] { 0, 2049 })
            Reject<InvalidDataException>(() => ServerOptions.Load(new Dictionary<string, string> { ["--max-game-connections"] = invalid.ToString() }), "游戏连接配置越界");
        var options = ServerOptions.Load(new Dictionary<string, string> { ["--max-game-connections"] = "256" });
        That(options.MaxGameConnections == limit, "配置覆盖游戏连接数");
        await using var fixture = new TcpTestFixture(source with { MaxGameConnections = options.MaxGameConnections },
            Path.Combine(root, "capacity"), resources: resources);
        await fixture.StartAsync();
        var peers = new TcpPeer?[limit];
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, limit), new ParallelOptions { MaxDegreeOfParallelism = 8 }, (i, _) =>
            {
                peers[i] = TcpPeer.Open(fixture, $"capacity{i:D4}");
                return ValueTask.CompletedTask;
            });
            using (var rejected = new TcpPeer(fixture.Options.GamePort)) rejected.Closed();
            for (int i = 0; i < 3; i++)
            {
                using var excess = new TcpPeer(fixture.Options.GamePort);
                excess.Closed();
            }
            foreach (var peer in peers) That(peer is not null, "已登录并保留名册连接");
            peers[0]!.Dispose();
            peers[0] = TcpPeer.Open(fixture, "capacity0000");
            That(peers[0]!.Roster.Length > 0, "满载下原账号重连可取得释放的名额");
        }
        finally
        {
            foreach (var peer in peers) peer?.Dispose();
        }
    }
}
