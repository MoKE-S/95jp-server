using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DfoServer.Game.Party;
using DfoServer.Network.Relay;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class PartyUdpRelayTests
{
    internal static async Task RunAsync()
    {
        var arguments = new Dictionary<string, string>
        {
            ["--party-relay"] = "Off", ["--party-relay-ports"] = "invalid", ["--party-relay-ip"] = "invalid"
        };
        That(!ServerOptions.Load(arguments).PartyRelayEnabled, "关闭时忽略端口及通告地址");
        arguments["--party-relay"] = "On";
        arguments.Remove("--party-relay-ip");
        arguments["--party-relay-ports"] = "20000-20003";
        var options = ServerOptions.Load(arguments);
        That(options.ReadPartyRelay().Ports.SequenceEqual([20000, 20001, 20002, 20003]) &&
            options.ReadPartyRelay().Address.Equals(IPAddress.Loopback), "区间及默认通告地址");
        arguments["--party-relay-ports"] = "30001,30003,30006,30008";
        That(ServerOptions.Load(arguments).ReadPartyRelay().Ports.SequenceEqual([30001, 30003, 30006, 30008]), "离散固定端口");
        arguments["--party-relay-ports"] = "20000-20002";
        try
        {
            ServerOptions.Load(arguments);
            That(false, "三个端口不能启用");
        }
        catch (InvalidDataException error) { That(error.Message.Contains("4..16", StringComparison.Ordinal), "启动说明端口数不足"); }

        await SameAddressSharedReportAsync(sourceMatchesReport: false);
        await SameAddressSharedReportAsync(sourceMatchesReport: true);

        var clock = new TestClock();
        await using var relay = new PartyUdpRelay(IPAddress.Loopback, IPAddress.Loopback, new int[4], clock);
        relay.Start();
        var clients = Enumerable.Range(0, 8).Select(_ => OpenClient()).ToArray();
        try
        {
            var first = UdpRelayGroup.Party(1);
            var second = UdpRelayGroup.Arena(Guid.NewGuid());
            Guid match = Guid.NewGuid();
            var participants = clients.Select((client, index) =>
            {
                var session = new object();
                relay.Observe(session, IPAddress.Loopback, ClientPort(client));
                return new UdpRelayParticipant(session, (ushort)(index + 1), 1, () => true);
            }).ToArray();
            relay.SetRoster(first, default, participants[..4]);
            relay.SetRoster(second, match, participants[4..]);
            var rows = clients.Select((client, index) =>
                new PartyEndpointRow((ushort)(index + 1), new(5, 0x0100007f, 0x0100007f, ClientPort(client), 512), 0)).ToArray();
            var ports = relay.Rewrite(first, rows[..4]).Concat(relay.Rewrite(second, rows[4..], match))
                .Select(row => row.Endpoint.Port).ToArray();
            That(ports[..4].Distinct().Count() == 4 && ports[..4].Order().SequenceEqual(ports[4..].Order()) &&
                ports[..4].Order().SequenceEqual(relay.PortNumbers.Order()), "两个四人组共用四个端口，各组成员端口唯一");

            await Task.WhenAll(Enumerable.Range(0, 4).Select(pair => ExchangeAsync(clients[2 * pair], clients[2 * pair + 1],
                ports[2 * pair], ports[2 * pair + 1], (byte)(16 * pair))));
            Send(clients[0], ports[5], 79);
            await ExpectNoPacketAsync(clients[5]);

            // 组内两个候选同 IP 时，TCP 端点提示或已验证的另一条 UDP 路由可以消歧。
            using var moved = OpenClient();
            relay.Observe(participants[0].Session, IPAddress.Loopback, ClientPort(moved));
            clock.Advance(TimeSpan.FromSeconds(3));
            await ExchangeAsync(moved, clients[1], ports[0], ports[1], 64);
            Send(clients[0], ports[1], 80);
            await ExpectNoPacketAsync(clients[1]);

            relay.SetRoster(first, default, participants[1..4]);
            Send(moved, ports[1], 81);
            await ExpectNoPacketAsync(clients[1]);
            relay.SetRoster(first, default, participants[..4]);
            var rejoined = relay.Rewrite(first, rows[..4]).Select(row => row.Endpoint.Port).ToArray();
            Send(clients[1], rejoined[0], 82);
            await ExpectNoPacketAsync(moved);
            clock.Advance(TimeSpan.FromSeconds(3));
            await ExchangeAsync(moved, clients[1], rejoined[0], rejoined[1], 72);
            relay.Forget(participants[0].Session);
            Send(clients[1], rejoined[0], 83);
            await ExpectNoPacketAsync(moved);
            relay.SetRoster(second, match, []);
            Send(clients[4], ports[5], 84);
            await ExpectNoPacketAsync(clients[5]);

            // 源端口不可预测时，唯一的同 IP 候选可在没有新 TCP 上报的情况下静默重绑。
            using var otherIp = OpenClient(IPAddress.Parse("127.0.0.2"));
            using var firstIp = OpenClient();
            using var movedAgain = OpenClient();
            var solo = UdpRelayGroup.Party(3);
            relay.SetRoster(first, default, []);
            foreach (var participant in participants) relay.Forget(participant.Session);
            relay.Observe(participants[0].Session, IPAddress.Loopback, ClientPort(firstIp));
            relay.Observe(participants[1].Session, IPAddress.Parse("127.0.0.2"), ClientPort(otherIp));
            relay.SetRoster(solo, default, participants[..2]);
            var soloPorts = relay.Rewrite(solo, rows[..2]).Select(row => row.Endpoint.Port).ToArray();
            await ExchangeAsync(firstIp, otherIp, soloPorts[0], soloPorts[1], 96);
            clock.Advance(TimeSpan.FromSeconds(3));
            await ExchangeAsync(movedAgain, otherIp, soloPorts[0], soloPorts[1], 112);

            await using var wider = new PartyUdpRelay(IPAddress.Loopback, IPAddress.Loopback, new int[8]);
            wider.Start();
            for (int i = 0; i < clients.Length; i++)
                wider.Observe(participants[i].Session, IPAddress.Loopback, ClientPort(clients[i]));
            wider.SetRoster(first, default, participants[..4]);
            wider.SetRoster(second, match, participants[4..]);
            var firstPorts = wider.Rewrite(first, rows[..4]).Select(row => row.Endpoint.Port);
            var secondPorts = wider.Rewrite(second, rows[4..], match).Select(row => row.Endpoint.Port);
            That(firstPorts.Concat(secondPorts).Distinct().Count() == 8, "八端口池优先错开同 IP 的两支四人队");
        }
        finally { foreach (var client in clients) client.Dispose(); }
    }

    static async Task SameAddressSharedReportAsync(bool sourceMatchesReport)
    {
        using var first = OpenClient();
        using var second = OpenClient();
        await using var relay = new PartyUdpRelay(IPAddress.Loopback, IPAddress.Loopback, new int[4]);
        relay.Start();
        ushort reported = sourceMatchesReport ? ClientPort(first) : (ushort)31720;
        var group = UdpRelayGroup.Party(1);
        var players = new UdpRelayParticipant[] { new(new object(), 1, 1, () => true), new(new object(), 2, 1, () => true) };
        foreach (var player in players) relay.Observe(player.Session, IPAddress.Loopback, reported);
        // 同公网 IP 的其他已上报会话不参与当前名册。
        relay.Observe(new object(), IPAddress.Loopback, reported);
        relay.SetRoster(group, default, players);
        var rows = players.Select(player => new PartyEndpointRow(player.Actor,
            new(5, 0x0100007f, 0x0100007f, reported, 512), 0)).ToArray();
        var ports = relay.Rewrite(group, rows).Select(row => row.Endpoint.Port).ToArray();
        That(ports.SequenceEqual(relay.PortNumbers.Take(2)), "同 IP 同上报端口的两个成员获得独立中继端口");
        await ExchangeAsync(first, second, ports[0], ports[1]);

        // 公网 NAT 下真实源端口与上报端口不同：退队释放后 30 秒内立刻重连仍应能正常学习并转发。
        relay.SetRoster(group, default, []);
        relay.SetRoster(group, default, players);
        var rejoinedPorts = relay.Rewrite(group, rows).Select(row => row.Endpoint.Port).ToArray();
        await ExchangeAsync(first, second, rejoinedPorts[0], rejoinedPorts[1], tag: 32);
    }

    sealed class TestClock : TimeProvider
    {
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
    }

    internal static UdpClient OpenClient(IPAddress? address = null) => new(new IPEndPoint(address ?? IPAddress.Loopback, 0));
    internal static ushort ClientPort(UdpClient client) => checked((ushort)((IPEndPoint)client.Client.LocalEndPoint!).Port);

    internal static void Report(TcpPeer peer, UdpClient udp)
    {
        peer.Send(2, TcpPeer.Build(writer =>
        {
            writer.Write((byte)5);
            writer.Write(0x0100007fu);
            writer.Write(0x0100007fu);
            writer.Write(ClientPort(udp));
            writer.Write(512u);
        }));
        peer.Barrier();
    }

    internal static ushort[] ReadPoolPorts(TcpTestFixture fixture)
    {
        using var ready = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Options.LogDirectory, "ready.json")));
        return ready.RootElement.GetProperty("PartyRelayPorts").EnumerateArray().Select(row => row.GetUInt16()).ToArray();
    }

    internal static Dictionary<ushort, ushort> ReadPorts(byte[] body, TcpTestFixture fixture, bool enabled, bool? listener = null)
    {
        var pool = ReadPoolPorts(fixture);
        That(pool.Length == ((listener ?? enabled) ? 4 : 0), "就绪文件反映中继 UDP 监听数量");
        int count = body[0];
        That(count >= 2 && body.Length == 1 + count * 22, "NOTI11 行数及 wire 长度");
        var ports = new Dictionary<ushort, ushort>();
        uint advertised = enabled ? 0x0200007fu : 0x0100007fu;
        for (int i = 0; i < count; i++)
        {
            var row = body.AsSpan(1 + i * 22, 22);
            That(BinaryPrimitives.ReadUInt32LittleEndian(row[2..]) == advertised &&
                BinaryPrimitives.ReadUInt32LittleEndian(row[6..]) == advertised && row[16] == 5 &&
                BinaryPrimitives.ReadUInt32LittleEndian(row[17..]) == 512, "NOTI11 改写地址并保留 NAT、MTU");
            ushort port = BinaryPrimitives.ReadUInt16BigEndian(row[10..]);
            That(!enabled || pool.Contains(port), "端口来自固定池");
            ports.Add(BinaryPrimitives.ReadUInt16LittleEndian(row), port);
        }
        That(ports.Values.Distinct().Count() == count, "同组每个端点端口唯一");
        return ports;
    }

    internal static void Send(UdpClient client, ushort port, byte tag) =>
        client.Send(new byte[] { tag }, new IPEndPoint(IPAddress.Loopback, port));

    internal static async Task ExchangeAsync(UdpClient first, UdpClient second, ushort firstPort, ushort secondPort, byte tag = 16)
    {
        Send(first, secondPort, (byte)(tag + 1));
        Send(second, firstPort, (byte)(tag + 2));
        await ReceiveAsync(first, firstPort: secondPort, (byte)(tag + 2), second, firstPort);
        await ReceiveAsync(second, firstPort, (byte)(tag + 1), first, secondPort);
    }

    static async Task ReceiveAsync(UdpClient receiver, ushort firstPort, byte tag, UdpClient sender, ushort destination)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (true)
        {
            Send(sender, destination, tag);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attempt.CancelAfter(50);
            try
            {
                var result = await receiver.ReceiveAsync(attempt.Token);
                That(result.Buffer.Length == 1 && result.RemoteEndPoint.Port == firstPort,
                    "UDP 数据保留原长度，转发包使用实际发送成员获分配的源端口");
                // 启动和重绑的探测会重传，示例只等待本轮的新标记。
                if (result.Buffer[0] == tag) return;
            }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
        }
    }

    internal static async Task ExpectNoPacketAsync(UdpClient client)
    {
        // 清除上一轮重试产生的重复包，单独核对测试标记。
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try
        {
            while (true)
            {
                var result = await client.ReceiveAsync(deadline.Token);
                That(result.Buffer.Length != 1 || result.Buffer[0] is < 79 or > 91, "UDP 不向错误、离队或已结束成员串包");
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
    }
}
