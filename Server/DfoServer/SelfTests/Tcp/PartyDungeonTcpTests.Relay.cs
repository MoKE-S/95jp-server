using DfoServer.GameWorld.Towns;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static async Task RunRelayAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var enabled = source with { PartyRelayEnabled = true, PartyRelayPorts = "auto", PartyRelayAddress = "127.0.0.2" };
        await CheckPartyAsync(source with { PartyRelayEnabled = false, PartyRelayPorts = "invalid" }, "off");
        await CheckPartyAsync(enabled, "on");
        await PvpArenaTcpTests.RunRelayAsync(enabled, root, resources);
        await PvpArenaTcpTests.RunRelayAsync(enabled with { PartyRelayAuto = true }, root, resources);

        async Task CheckPartyAsync(ServerOptions options, string label)
        {
            await using var fixture = new TcpTestFixture(options, Path.Combine(root, "party-relay-" + label), resources: resources);
            await fixture.StartAsync();
            using var first = PartyUdpRelayTests.OpenClient();
            using var second = PartyUdpRelayTests.OpenClient();
            using var party = new Coop(fixture, resources, "relay" + label, new Location(38, 2, 1085, 249),
                [3145], 95, 2);
            ushort[] reported = [PartyUdpRelayTests.ClientPort(first), PartyUdpRelayTests.ClientPort(second)];
            party.Join(reported);
            Dictionary<ushort, ushort> ports = [];
            foreach (var packets in party.LastPackets)
            {
                var rows = PartyUdpRelayTests.ReadPorts(packets.Last(packet => packet is { Kind: 0, Opcode: 11 }).Body,
                    fixture, options.PartyRelayEnabled);
                if (ports.Count == 0) ports = rows;
                else That(rows.All(row => ports[row.Key] == row.Value), "队友收到同一份端点分配");
            }
            if (!options.PartyRelayEnabled)
            {
                That(party.Peers.Select(peer => ports[peer.Id]).SequenceEqual(reported), "关闭时保留原始 P2P 端口");
                return;
            }

            await PartyUdpRelayTests.ExchangeAsync(first, second, ports[party.Peers[0].Id], ports[party.Peers[1].Id]);
            party.Open();
            party.Peers[0].Send(16, Coop.Selection(3, 0));
            var entered = party.All();
            bool sawDungeonEndpoints = false;
            foreach (var packet in entered.SelectMany(packets => packets).Where(packet => packet is { Kind: 0, Opcode: 11 }))
            {
                sawDungeonEndpoints = true;
                That(PartyUdpRelayTests.ReadPorts(packet.Body, fixture, true).All(row => ports[row.Key] == row.Value),
                    "进副本重发端点时维持同一中继分配");
            }
            That(sawDungeonEndpoints, "副本入场覆盖端点重发");
            party.Peers[1].Dispose();
            That(SpinWait.SpinUntil(() => Drain(party.Peers[0]).Any(packet => packet is { Kind: 0, Opcode: 9 }),
                TimeSpan.FromSeconds(3)), "断线后剩余队员收到名册更新");
            PartyUdpRelayTests.Send(first, ports[party.Peers[1].Id], 90);
            await PartyUdpRelayTests.ExpectNoPacketAsync(second);
        }
    }
}
