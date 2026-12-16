using System.Text.Json;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

/// <summary>
/// 保活包线上回归（真 socket，无需真实客户端）：客户端每 10 秒发 <c>CMD 0x04FE CHECK_USER_CONNECTION</c>（空 body）
/// 与 <c>CMD 0x06BB PING</c>（17 字节客户端时钟/序号），服务端必须回同 opcode 的 <c>Kind=1</c> 帧：
/// CHECK 回单字节成功标志，PING 回成功标志与请求末尾的四字节时钟。
/// 同时锁住日志边界：两个 opcode 不再记 <c>unimplemented</c>，也不再逐包记 <c>recv</c>/<c>send</c>，
/// 正常保活只按连接每 60 秒汇总一条 <c>keepalive</c>；异常长度只记 <c>keepalive_rejected</c> 且不断线。
/// </summary>
internal static class KeepaliveTcpTests
{
    const ushort CommandCheckUserConnection = 0x04FE;
    const ushort CommandPing = 0x06BB;
    // 前缀与末尾时钟使用不同字节，验证回复确实从偏移13取值。
    static readonly byte[] PingBody = Convert.FromHexString("BA7C70890AD7233C010203040506070809");

    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        // 保活与角色进度无关：登录后停在选角阶段即可，不需要建立角色或入城。
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "keepalive"), resources: resources);
        await fixture.StartAsync();
        int[] invalidLengths = [0, 16, 18, 65521];
        using (var peer = Open(fixture, "keepalive"))
        {
            peer.Send(CommandCheckUserConnection);
            var checkAck = peer.Expect(1, CommandCheckUserConnection);
            Bytes(checkAck.Body, [0x01], "CHECK_USER_CONNECTION 空 body 回同 opcode 单字节成功 ack");

            peer.Send(CommandPing, PingBody);
            Bytes(peer.Expect(1, CommandPing).Body, [1, 6, 7, 8, 9], "PING 只回成功标志及偏移13的四字节时钟");
            var next = (byte[])PingBody.Clone();
            next.AsSpan(13).Fill(0xFF);
            peer.Send(CommandPing, next);
            Bytes(peer.Expect(1, CommandPing).Body, [1, 0xFF, 0xFF, 0xFF, 0xFF], "连续 PING 使用各自的时间戳");

            foreach (int length in invalidLengths)
            {
                peer.Send(CommandPing, new byte[length]);
                peer.Send(CommandCheckUserConnection);
                Bytes(peer.Expect(1, CommandCheckUserConnection).Body, [1],
                    $"PING 异常长度{length}不回包，且下一条 CHECK 仍返回原成功标志");
                peer.Send(CommandPing, PingBody);
                Bytes(peer.Expect(1, CommandPing).Body, [1, 6, 7, 8, 9], "同一连接恢复正常 PING");
            }
        }

        await fixture.StopAsync();
        await TakeoverAsync(source, root, resources);
        var events = fixture.Events();
        bool IsKeepaliveOpcode(int opcode) => opcode is CommandCheckUserConnection or CommandPing;
        var details = events.Select(row => (Kind: row.GetProperty("Kind").GetString(), Detail: row.GetProperty("Detail"))).ToArray();

        That(!details.Any(row => row.Kind == "unimplemented" && IsKeepaliveOpcode(row.Detail.GetProperty("Opcode").GetInt32())),
            "CHECK_USER_CONNECTION/PING 不再记 unimplemented");
        That(!details.Any(row => row.Kind is "recv" or "send" && IsKeepaliveOpcode(row.Detail.GetProperty("Opcode").GetInt32())),
            "保活包不逐条记 recv/send，避免日志每 10 秒刷屏");
        var summaries = details.Where(row => row.Kind == "keepalive").ToArray();
        That(summaries.Length == 1, "同一连接只汇总一条 keepalive（每连接 60 秒节流）");
        // 首包立即登记，窗口计数为写入时的快照。
        That(summaries[0].Detail.GetProperty("Connection").GetInt32() == 1 &&
             summaries[0].Detail.GetProperty("CheckConnections").GetInt32() == 1 &&
             summaries[0].Detail.GetProperty("Pings").GetInt32() == 0,
            "keepalive 在首包登记，窗口内其余包不重复刷屏");
        var rejectedLengths = details.Where(row => row.Kind == "keepalive_rejected" &&
                row.Detail.GetProperty("Opcode").GetInt32() == CommandPing &&
                row.Detail.GetProperty("Reason").GetString() == "invalid_ping_body")
            .Select(row => row.Detail.GetProperty("Length").GetInt32());
        That(rejectedLengths.SequenceEqual(invalidLengths), "异常 PING 逐条记录实际长度、原因且不断线");
    }

    static async Task TakeoverAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "ping-takeover"), resources: resources);
        await fixture.StartAsync();
        for (int i = 0; i < 12; i++)
        {
            using var old = Open(fixture, "pingrace");
            old.Send(CommandPing, PingBody);
            old.Send(CommandCheckUserConnection);
            using var next = Open(fixture, "pingrace");
            next.Send(CommandCheckUserConnection);
            Bytes(next.Expect(1, CommandCheckUserConnection).Body, [1], "接管后新租约仍能保活");
            next.Send(CommandPing, PingBody);
            Bytes(next.Expect(1, CommandPing).Body, [1, 6, 7, 8, 9], "新租约时间戳正确");
        }
        await fixture.StopAsync();
        foreach (var row in fixture.Events())
            That(row.GetProperty("Kind").GetString() != "disconnect_cleanup_failed" &&
                !row.ToString().Contains("Stale account generation", StringComparison.Ordinal), "接管不产生代际异常或清理失败");
    }
}
