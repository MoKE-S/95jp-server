// 定级：一级（实际 NOTI11 / CMD968 和 Native 战斗写出链路）。
using System.Buffers.Binary;
using System.Net;
using DfoServer.Network;
using DfoServer.Network.Management;
using DfoServer.Network.Parsers;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static async Task RunAutoRelayAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await FormalDungeonPublicationTests.RunPartyRosterSnapshotAsync(resources);
        await FormalDungeonPublicationTests.RunPartyLeaderPublicationAsync(resources);
        await FormalDungeonPublicationTests.RunPartyLateEndpointPublicationAsync(resources);
        var options = source with { PartyRelayEnabled = true, PartyRelayAuto = true, PartyRelayPorts = "auto",
            PartyRelayAddress = "127.0.0.10" };
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "party-relay-auto-wire"), gm: true, resources: resources);
        await fixture.StartAsync();
        using var first = PartyUdpRelayTests.OpenClient();
        using var second = PartyUdpRelayTests.OpenClient(IPAddress.Parse("127.0.0.2"));
        ushort[] reported = [PartyUdpRelayTests.ClientPort(first), PartyUdpRelayTests.ClientPort(second)];
        using var team = new Coop(fixture, resources, "auto", new(38, 2, 1085, 249), [3145], 95, 2,
            localAddresses: ["127.0.0.1", "127.0.0.2"]);
        var a = team.Peers[0];
        var d = team.Peers[1];
        team.Join(reported);
        AssertRoutes(team.LastPackets, false);

        byte[] report = Build(writer =>
        {
            writer.Write((byte)2);
            writer.Write(12000u);
            for (int i = 0; i < 4; i++) writer.Write(0u);
            writer.Write(d.Id);
        });
        d.Send(13); team.All(d);
        team.Join(reported);
        a.Send(968, report); team.All();
        await NativeChannelTcpTests.Seen(fixture, "party_p2p_punch_result", 1);
        d.Send(13); team.All(d);
        team.Join(reported);
        AssertRoutes(team.LastPackets, false);

        uint sourceToken = U32(a.LoginEndpoint, 5), targetToken = U32(d.LoginEndpoint, 5);
        int nativePort = checked((int)U32(a.LoginEndpoint, 13 + checked((int)U32(a.LoginEndpoint, 9))));
        using var aNative = await NativeChannelTcpTests.Connect(nativePort);
        using var dNative = await NativeChannelTcpTests.Connect(nativePort, "127.0.0.2");
        await NativeChannelTcpTests.Send(aNative, sourceToken);
        await NativeChannelTcpTests.Send(dNative, targetToken);
        await NativeChannelTcpTests.Seen(fixture, "native_associated", 2);
        team.Enter(3, 0); team.Load();
        var damage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        uint crc = GameFrame.Crc(damage);
        NativeGameplayRecords.Transform(damage, true);
        byte[] wire = Build(writer =>
        {
            writer.Write((byte)2);
            writer.Write(57u);
            writer.Write((ushort)(7 + damage.Length));
            writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((byte)0); writer.Write((ushort)UdpPacketType.HP_DAMAGE);
            writer.Write(crc); writer.Write(damage);
        });
        That(NativeGameplayRecords.IsCombatEvidence(NativeGameplayRecords.Read(wire).Single()) &&
            !NativeGameplayRecords.IsCombatEvidence(NativeGameplayRecords.Read(Convert.FromHexString("0000000000000080")).Single()),
            "只有明确伤害业务能作 Native 失败证据，可靠确认位图不能");
        await aNative.GetStream().WriteAsync(Outer(sourceToken, targetToken, wire));
        Bytes(await ReadFrame(dNative), Outer(sourceToken, targetToken, wire), "实际 Native 战斗记录由目标写泵写出");
        await NativeChannelTcpTests.Seen(fixture, "party_relay_auto_native", 1);
        CompleteAndReturn(expectHint: true);
        team.Enter(3, 0); team.Load();
        CompleteAndReturn(expectHint: false);
        d.Send(13); team.All(d);
        team.Join(reported);
        ushort[] relayPorts = AssertRoutes(team.LastPackets, true);
        await PartyUdpRelayTests.ExchangeAsync(first, second, relayPorts[0], relayPorts[1]);
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "party-relay off", out string mode) && mode == "OK Off",
            "运行时 GM 可把新组队选路切回 Off");
        a.Send(2, Build(writer =>
        {
            writer.Write((byte)5); writer.Write(0x0100007fu); writer.Write(0x0100007fu);
            writer.Write(reported[0]); writer.Write(512u);
        }));
        var refreshed = team.All();
        That(refreshed.Any(batch => batch.Any(packet => packet is { Kind: 0, Opcode: 11 } &&
            packet.Body.AsSpan().IndexOf(new byte[] { 127, 0, 0, 10 }) >= 0)), "切换后存量 Auto 端点保持中继");
        await PartyUdpRelayTests.ExchangeAsync(first, second, relayPorts[0], relayPorts[1], 32);
        d.Send(13); team.All(d);
        team.Join(reported);
        AssertRoutes(team.LastPackets, false);

        void CompleteAndReturn(bool expectHint)
        {
            var maze = resources.Dungeons.Get(3).Mazes.Single(m => m.SourceOrdinal == team.Information[7]);
            var route = QuestStoryRouteTests.Path(maze.StaticTopology, new(team.Map[0], team.Map[1]),
                new(team.Information[8], team.Information[9]));
            foreach (var point in route.Skip(1))
            {
                ClearRoom();
                team.Move((byte)point.X, (byte)point.Y);
                team.Load();
            }
            ClearRoom();
            var result = DungeonSettlementProtocolTests.Report(team.Peers.Select(p => (p.Id, (byte)99)).ToArray());
            a.Send(46, result); team.All();
            d.Send(46, result); team.All(d);
            foreach (var peer in team.Peers)
            {
                peer.Send(69); team.All(peer);
                peer.Send(70); team.All(peer);
                peer.Send(71, [0, 0]); team.All(peer);
            }
            a.Send(72, [1, 2]);
            var returned = team.All();
            That(returned.All(rows => rows.Any(p => p is { Kind: 1, Opcode: 72, Body: [1, 1, 2] }) &&
                rows.Any(p => p is { Kind: 0, Opcode: 24 })), "正常结算沿 ResultReturn 回城");
            byte[] hint = Network.Builders.ServerNoticePackets.Chat("检测到队伍内直连不稳定。重新组队后可尝试 UDP 中继。");
            That(returned[0].Count(p => p is { Kind: 0, Opcode: (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE } &&
                p.Body.SequenceEqual(hint)) == (expectHint ? 1 : 0) &&
                returned[1].All(p => p.Opcode != (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE || !p.Body.SequenceEqual(hint)),
                "普通副本回城由队长收一次重组提示，同一代次第二次回城不重复");
        }

        void ClearRoom()
        {
            var map = team.Map;
            foreach (int offset in Enumerable.Range(0, map[18]).Select(i => 19 + 22 * i)
                .Where(i => map[i + 13] != 9 && map[i + 14] == 0).OrderBy(i => map[i + 13] == 3))
            {
                ushort key = U16(map, offset + 6);
                a.Send(39, FormalDungeonTcpTests.Death(key, a.Id, map[offset + 12]));
                var rows = team.All();
                That(rows.All(batch => batch.Any(p => p is { Kind: 0, Opcode: 38 } && U16(p.Body) == key)), "回城夹具击杀同步");
                if (rows.All(batch => batch.Any(p => p is { Kind: 0, Opcode: 31 }))) break;
            }
        }

        ushort[] AssertRoutes(WirePacket[][] batches, bool useRelay)
        {
            ushort[] assigned = new ushort[2];
            for (int i = 0; i < 2; i++)
            {
                var endpointFrames = batches[i].Where(p => p is { Kind: 0, Opcode: 11 }).ToArray();
                That(endpointFrames.Length >= 2, "名册前后都有端点通知");
                foreach (var packet in endpointFrames)
                {
                    var body = packet.Body;
                    for (int n = 0; n < body[0]; n++)
                    {
                        var row = body.AsSpan(1 + n * 22, 22);
                        int index = BinaryPrimitives.ReadUInt16LittleEndian(row) == a.Id ? 0 : 1;
                        bool rewrite = index != i && useRelay;
                        uint ip = rewrite ? 0x0a00007fu : 0x0100007fu;
                        ushort port = BinaryPrimitives.ReadUInt16BigEndian(row[10..]);
                        That(BinaryPrimitives.ReadUInt32LittleEndian(row[2..]) == ip && BinaryPrimitives.ReadUInt32LittleEndian(row[6..]) == ip && row[16] == 5,
                            "Auto 仅改写命中边的对端行并保留 Nat");
                        if (rewrite)
                        {
                            That(assigned[index] is 0 || assigned[index] == port, "两次端点投影读取同一决定");
                            assigned[index] = port;
                        }
                        else That(port == reported[index], "L1 保留原始上报端口");
                    }
                }
            }
            return assigned;
        }
    }
}
