using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using DfoServer.Network;
using DfoServer.Network.Handlers;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class ChannelFollowTests
{
    internal static async Task RunAsync(string root, TcpTestResources resources)
    {
        int before = Count;
        byte[] request = Convert.FromHexString("0205000000B8FACBE641"); // u8 server + u32 CP936字节数 + 跟随A。
        That(ChannelFollowRequests.TryRead(request, out var parsed) && parsed.Server == 2 && parsed.Name == "跟随A", "独立客户端字节向量按CP936而非UTF8解析");
        var repository = new CharacterRepository(Path.Combine(root, "channel-follow.db"));
        var owners = new AccountOwners(); var online = new OnlineSessionDirectory();
        using var callerOwner = owners.Acquire("follow-caller", () => { });
        using var targetOwner = owners.Acquire("follow-target", () => { });
        repository.Create(callerOwner, new("FollowSrc", resources.Towns.Room, resources.Towns.InitialReturn));
        repository.Create(targetOwner, new("跟随A", resources.Towns.Room, resources.Towns.InitialReturn));
        var caller = new GameSession(repository, resources.Towns, callerOwner, entry: new(new(2, 10), 22, "[fixture]"));
        var target = new GameSession(repository, resources.Towns, targetOwner, entry: new(new(17, 255), 22, "[fixture]"));
        caller.Select(0); caller.MarkReady(); target.Select(0);
        online.Register(callerOwner, caller); online.Register(targetOwner, target);
        using var stop = new CancellationTokenSource();
        var sent = new List<byte[]>();
        await using var sender = new GameConnectionSender(callerOwner, Stream.Null, stop, 1,
            (kind, opcode, _, body, _) => { That(kind == 1 && opcode == 806, "每条查询只回原CMD806应答"); sent.Add(body.ToArray()); });
        var context = new GameConnectionContext(new(1, IPAddress.Loopback, Stream.Null, stop), callerOwner, caller, sender);
        var commands = new GameCommandRegistry(); new ChannelFollowHandler(online).Register(commands); commands.Seal();
        async Task Expect(byte[] body, byte[] expected)
        {
            int count = sent.Count;
            That(await commands.DispatchAsync(context, new(1, 806, body)) == CommandResult.Handled, "频道跟随通过真实分派与WorldReady门禁");
            That(sent.Count == count + 1 && sent[^1].AsSpan().SequenceEqual(expected), "每条请求精确应答一次且内容独立匹配");
        }
        try
        {
            await Expect(request, [0, 100]); // 已选角但未ready不能作为已进频道目标。
            target.MarkReady();
            await Expect(request, Convert.FromHexString("010105000000B8FACBE64111FF"));
            await Expect(Convert.FromHexString("0205000000B8FACBE661"), [0, 100]); // 小写a不按忽略大小写命中。
            foreach (var bad in new byte[][] { [], [2], [2, 0, 0, 0, 0], [2, 0xFF, 0xFF, 0xFF, 0xFF],
                [2, 1, 0, 0, 0, 0x81], [2, 1, 0, 0, 0, 65, 66], [2, 2, 0, 0, 0, 65] })
                await Expect(bad, [0, 0]);
            byte[] longest = [2, 255, 0, 0, 0, .. Enumerable.Repeat((byte)65, 255)];
            await Expect(longest, [0, 100]);
            online.Remove(targetOwner.Account, target);
            await Expect(request, [0, 100]);
            var noChannel = new GameSession(repository, resources.Towns, targetOwner);
            noChannel.Select(0); noChannel.MarkReady(); online.Register(targetOwner, noChannel);
            await Expect(request, [0, 100]);
            noChannel.End();
            online.Register(targetOwner, target);
            using var replacement = owners.Acquire(targetOwner.Account, () => { });
            await Expect(request, [0, 100]); // 旧generation仍在索引时也不能返回旧频道。
        }
        finally { caller.End(); target.End(); }
        Console.WriteLine($"PASS {Count - before} 频道跟随解析、逐条应答、动态组号/255频道及在线身份断言");
    }
}
