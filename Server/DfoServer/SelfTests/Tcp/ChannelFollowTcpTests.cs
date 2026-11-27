using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class ChannelFollowTcpTests
{
    internal static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await ChannelFollowTests.RunAsync(root, resources);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "channel-follow-tcp"), resources: resources);
        await fixture.StartAsync();
        using var target = Open(fixture, "channel-target"); target.Create("跟随A"); target.Select();
        using var caller = Open(fixture, "channel-caller"); caller.Create("FollowSrc"); caller.Select();
        caller.Barrier();
        byte[] request = Convert.FromHexString("0205000000B8FACBE641");
        foreach (var bad in new byte[][] { [], [2, 0, 0, 0, 0], [2, 1, 0, 0, 0, 0x81] })
        { caller.Send(806, bad); caller.Expect(1, 806, [0, 0]); }
        caller.Send(806, Build(writer => { writer.Write((byte)2); writer.Write(Name("Missing")); }));
        caller.Expect(1, 806, [0, 100]);
        caller.Send(806, request);
        caller.Expect(1, 806, Convert.FromHexString("010105000000B8FACBE641020A"));
        caller.Barrier();
        That(fixture.Query("SELECT count(*) FROM characters") is [[2L]], "真实注册/查询不创建额外角色或改动游戏资产");
    }
}
