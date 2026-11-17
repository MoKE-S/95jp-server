using System.Net.Sockets;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static async Task RunPeerConnectionAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        NativePeerConnectionTests.RunCore();
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "party-peer-connection"), resources: resources);
        await fixture.StartAsync();
        using var group = new Coop(fixture, resources, "peerconn", new(38, 2, 1085, 249), [3145], 95, 3);
        group.Join();
        var peers = group.Peers;
        uint[] tokens = peers.Select(peer => U32(peer.LoginEndpoint, 5)).ToArray();
        int port = checked((int)U32(peers[0].LoginEndpoint, 13 + checked((int)U32(peers[0].LoginEndpoint, 9))));
        using var alpha = await NativeChannelTcpTests.Connect(port);
        using var beta = await NativeChannelTcpTests.Connect(port);
        await NativeChannelTcpTests.Send(alpha, tokens[0]);
        await NativeChannelTcpTests.Send(beta, tokens[1]);
        await NativeChannelTcpTests.Seen(fixture, "native_associated", 2);
        string before = fixture.Snapshot();

        async Task Forward(TcpClient source, TcpClient target, int from, int to, uint serial)
        {
            byte[] body = PeerConnectionRecord((byte)from, peers[from].Id, serial);
            await source.GetStream().WriteAsync(Outer(tokens[from], tokens[to], body));
            Bytes(await ReadFrame(target), Outer(tokens[from], tokens[to], body), "城镇同队双方通过真实Native流原字节交换连接握手");
        }
        await Forward(alpha, beta, 0, 1, 1);
        await Forward(beta, alpha, 1, 0, 2);
        byte[] Reliable(int from, ushort character) => Build(w =>
        {
            var handshake = PeerConnectionRecord((byte)from, character, 0, 2)[9..];
            var payload = Build(p =>
            {
                p.Write((ushort)handshake.Length); p.Write(handshake);
                p.Write(Convert.FromHexString("0800009500c22331dced070001010000000000"));
            });
            w.Write((byte)1); w.Write((uint)0); w.Write((ushort)payload.Length);
            w.Write((byte)from); w.Write((byte)0); w.Write(payload);
        });
        async Task ForwardBody(TcpClient source, TcpClient target, int from, int to, byte[] body)
        {
            await source.GetStream().WriteAsync(Outer(tokens[from], tokens[to], body));
            Bytes(await ReadFrame(target), Outer(tokens[from], tokens[to], body),
                "可靠最终握手、同批控制及确认位图保持原序列与字节");
        }
        await ForwardBody(alpha, beta, 0, 1, Reliable(0, peers[0].Id));
        await ForwardBody(beta, alpha, 1, 0, Reliable(1, peers[1].Id));
        await ForwardBody(alpha, beta, 0, 1, Convert.FromHexString("0000000000000080"));
        await ForwardBody(beta, alpha, 1, 0, Convert.FromHexString("0001000000000080"));
        // 原生可靠接收按序交付：先发149/150回应，再发完整预同步，进图前必须均可见。
        await ForwardBody(alpha, beta, 0, 1, NativePeerConnectionTests.TownControlRecord(0, 0, (150, 2), (149, 1)));
        await ForwardBody(alpha, beta, 0, 1, NativePeerConnectionTests.TownControlRecord(0, 1,
            (2, 55), (3, 10), (26, 15), (47, 4), (116, 4), (117, 4), (119, 4), (124, 16), (131, 12),
            (135, 4), (149, 1), (150, 2), (166, 5), (175, 2), (179, 10), (193, 4)));
        await ForwardBody(beta, alpha, 1, 0, NativePeerConnectionTests.TownControlRecord(1, 0, (150, 2), (26, 19)));
        byte[] wrongSlot = PeerConnectionRecord(2, peers[0].Id, 3);
        byte[] wrongActor = PeerConnectionRecord(0, peers[1].Id, 4);
        byte[] badCrc = PeerConnectionRecord(0, peers[0].Id, 5); badCrc[12] ^= 1;
        byte[] mixed = [.. PeerConnectionRecord(0, peers[0].Id, 6), .. Record(0, 0, 7)];
        byte[] reliableBattle = Reliable(0, peers[0].Id); reliableBattle[26] = 19;
        foreach (byte[] body in new[] { wrongSlot, wrongActor, badCrc, mixed,
            Reliable(0, peers[1].Id), Reliable(1, peers[0].Id), reliableBattle,
            NativePeerConnectionTests.TownControlRecord(0, 2, (150, 2), (19, 4)) })
            await alpha.GetStream().WriteAsync(Outer(tokens[0], tokens[1], body));
        // 同一输入流与目标FIFO中的合法帧作为屏障：若前置坏帧被放行，这里会读到错误内容。
        await Forward(alpha, beta, 0, 1, 8);
        That(fixture.Snapshot() == before, "握手、拒绝及恢复均不改角色资产或数据库版本");

        peers[2].Send(13); group.All(peers[2]);
        using (var outsider = await NativeChannelTcpTests.Connect(port))
        {
            byte[] body = PeerConnectionRecord(2, peers[2].Id, 9);
            await outsider.GetStream().WriteAsync(Outer(tokens[2], tokens[1], body));
            await outsider.GetStream().WriteAsync(Outer(0, tokens[1], body));
            That(await ReadOne(outsider) == 0, "非队员不能借已知注册值给队内成员发送握手，拒绝不影响主连接");
        }
        await Forward(alpha, beta, 0, 1, 10);
        using var replacement = await NativeChannelTcpTests.Connect(port);
        await NativeChannelTcpTests.Send(replacement, tokens[1]);
        await NativeChannelTcpTests.Seen(fixture, "native_associated", 4);
        That(await ReadOne(beta) == 0, "同一账号重绑Native精确关闭旧连接");
        await Forward(alpha, replacement, 0, 1, 11);
        await ForwardBody(alpha, replacement, 0, 1, Reliable(0, peers[0].Id));

        peers[1].Send(13); group.All(peers[1]);
        byte[] departed = PeerConnectionRecord(0, peers[0].Id, 12);
        await alpha.GetStream().WriteAsync(Outer(tokens[0], tokens[1], departed));
        await alpha.GetStream().WriteAsync(Outer(0, tokens[1], departed));
        That(await ReadOne(alpha) == 0, "离队后路由不再有握手资格，原Native流完成顺序拒绝");
        group.Join();
        using var renewed = await NativeChannelTcpTests.Connect(port);
        await Forward(renewed, replacement, 0, 1, 13);
        await ForwardBody(renewed, replacement, 0, 1, Reliable(0, peers[0].Id));
        peers[0].Barrier(); peers[1].Barrier(); peers[2].Barrier();

        // 实机选图期间仍发送可靠149/150和SELECT_DUNGEON；必须在CMD16之前交付，不能靠进图重传补齐。
        group.Open();
        string selecting = fixture.Snapshot();
        await ForwardBody(renewed, replacement, 0, 1,
            NativePeerConnectionTests.TownControlRecord(0, 14, (149, 1), (3, 10)));
        await ForwardBody(replacement, renewed, 1, 0,
            NativePeerConnectionTests.TownControlRecord(1, 15, (150, 2), (1, 0)));
        await ForwardBody(renewed, replacement, 0, 1, Convert.FromHexString("00000F0000000080"));
        await ForwardBody(replacement, renewed, 1, 0, Convert.FromHexString("00010E0000000080"));
        foreach (byte[] body in new[] { wrongSlot, wrongActor, badCrc, mixed,
            NativePeerConnectionTests.TownControlRecord(0, 16, (149, 1), (19, 4)) })
            await renewed.GetStream().WriteAsync(Outer(tokens[0], tokens[1], body));
        await ForwardBody(renewed, replacement, 0, 1,
            NativePeerConnectionTests.TownControlRecord(0, 17, (149, 1)));
        That(fixture.Snapshot() == selecting, "选图控制、确认及坏批次拒绝恢复不更改角色资产");
        peers[0].Send(132);
        That(group.All().All(rows => rows.Any(p => p is { Kind: 1, Opcode: 132, Body: [1] })),
            "选图同步后仍可正常取消，全员返回城镇");
        await Forward(renewed, replacement, 0, 1, 18);
        group.Open();
        await ForwardBody(replacement, renewed, 1, 0,
            NativePeerConnectionTests.TownControlRecord(1, 19, (150, 2)));
        peers[0].Send(132); group.All();

        group.Enter(3, 0); group.Load();
        string entered = fixture.Snapshot();
        // 同一真实实例/房间：大消息先正常分片，再按客户端缓存构包重发；每个原Native流均应持续可用。
        foreach (byte index in new byte[] { 1, 0, 1 })
            await ForwardBody(renewed, replacement, 0, 1, NativeFragmentTests.Fragment(index: index));
        foreach (byte bits in new byte[] { 0, 8, 32, 245 })
        {
            byte[] fragment = NativeFragmentTests.Fragment(index: 1);
            await renewed.GetStream().WriteAsync(NativeFragmentTests.Cached(tokens[0], tokens[1], fragment, bits));
            Bytes(await ReadFrame(replacement), Outer(tokens[0], tokens[1], fragment),
                "真实副本中缓存分片恢复规范外头，后续重传不再关闭原Native连接");
        }
        await ForwardBody(replacement, renewed, 1, 0, NativeFragmentTests.Fragment(1));
        byte[] tailFragment = NativeFragmentTests.Fragment(index: 1);
        byte[] tailCache = Build(w => { w.Write((ushort)1); w.Write((ushort)412);
            w.Write(tokens[0]); w.Write(tokens[1]); w.Write((byte)0); w.Write(tailFragment); });
        byte[] acknowledgement = [0, 0, 3, 0, 0, 0, 0, 0];
        await renewed.GetStream().WriteAsync(Outer(tokens[0], tokens[1], [.. acknowledgement, .. tailCache]));
        Bytes(await ReadFrame(replacement), Outer(tokens[0], tokens[1], [.. acknowledgement, .. tailFragment]),
            "缓存追加在实际Native流中保留前置确认，移除冗余头后持续转发");
        await NativeChannelTcpTests.Seen(fixture, "native_cached_fragment_recovered", 1);
        byte[] wrongFragment = NativeFragmentTests.Fragment(2);
        await renewed.GetStream().WriteAsync(Outer(tokens[0], tokens[1], wrongFragment));
        await ForwardBody(renewed, replacement, 0, 1, NativeFragmentTests.Fragment());
        That(fixture.Snapshot() == entered, "分片、缓存重传及源槽拒绝恢复不写玩家资产");
        peers[1].Send(42); group.All(peers[1]);
        await renewed.GetStream().WriteAsync(NativeFragmentTests.Cached(tokens[0], tokens[1], NativeFragmentTests.Fragment()));
        await renewed.GetStream().WriteAsync(Outer(0, tokens[1], []));
        That(await ReadOne(renewed) == 0 && replacement.Available == 0,
            "离开原副本后旧缓存重传不能借恢复逻辑投递给已回城者");
    }

    static byte[] PeerConnectionRecord(byte slot, ushort character, uint serial, byte stage = 3)
    {
        byte[] plain = Build(w => { w.Write(slot); w.Write(stage); w.Write((byte)2); w.Write(character); });
        uint crc = uint.MaxValue;
        foreach (byte value in plain)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = crc >> 1 ^ ((crc & 1) != 0 ? 0x4DB89129u : 0);
        }
        // 独立固定向量的编码，不调用生产Parser、Transform或NativeFrame构造期望。
        var encrypted = plain.Select(value => { int x = value ^ 0x6E; return (byte)(x >> 3 | x << 5); }).ToArray();
        return Build(w => { w.Write((byte)2); w.Write(serial); w.Write((ushort)12); w.Write(slot); w.Write((byte)0);
            w.Write((byte)0); w.Write((ushort)0); w.Write(~crc); w.Write(encrypted); });
    }
}
