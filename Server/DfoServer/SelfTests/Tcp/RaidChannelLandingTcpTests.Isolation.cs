using DfoServer.GameWorld.Towns;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class RaidChannelLandingTcpTests
{
    internal static async Task RunSceneIsolationAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "raid-scene"), resources: resources);
        await fixture.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        var quests = RaidQuests.Concat(resources.Towns.SpecialChannelQuests.Values).ToHashSet();
        foreach (var (channel, type, town, area, npc) in new (byte, byte, byte, byte, uint)[]
            { (19,0,19,2,327), (20,1,32,4,462), (39,2,57,2,625), (42,3,59,2,20479), (41,4,67,2,0), (56,4,124,2,0) })
        {
            bool raid = type != 4;
            ushort speed = 137;
            var peers = new List<TcpPeer>();
            List<WirePacket>[] Drain(int sender)
            {
                var rows = new List<WirePacket>[peers.Count];
                foreach (int i in Enumerable.Range(0, peers.Count).OrderBy(i => i != sender))
                    rows[i] = AntonTcpProbe.Barrier(peers[i], $"scope {town}/{area}");
                return rows;
            }
            void CheckScene(bool street)
            {
                var point = resources.Towns.Spawn(peers[0].SavedTownPosition(), quests)!;
                peers[0].Send(35, Build(w => { w.Write(point.X); w.Write(point.Y); w.Write((byte)5); w.Write(speed++); }));
                peers[0].Send(17, Build(w => { w.Write((byte)3); w.Write((ushort)4); w.Write(0u); w.Write(Name("hello")); }));
                var rows = Drain(0);
                for (int i = 1; i < 4; i++)
                {
                    bool visible = street || i == 1;
                    That(rows[i].Any(p => p is { Kind: 0, Opcode: 22 } && U16(p.Body) == peers[0].Id) == visible,
                        $"{town}/{point.Area} 移动仅同屏可见，收件人{i}");
                    That(rows[i].Count(p => p is { Kind: 0, Opcode: 12 } && p.Body[0] == 3) == (visible ? 1 : 0),
                        $"{town}/{point.Area} 白字仅同屏可见，收件人{i}");
                }
            }
            try
            {
                for (int i = 0; i < 4; i++)
                {
                    string name = $"scope{town}p{i}";
                    CreateRaider(fixture, resources, name, account: name);
                    var peer = Open(fixture, name, gamePort: endpoints[channel], channelNumber: channel);
                    peers.Add(peer);
                    peer.Select(room: town != 124); Drain(i);
                    if (resources.Towns.IsRoom(peer.SavedTownPosition(), quests)) { peer.Send(1426); Drain(i); }
                    if (raid)
                    {
                        var recruit = resources.Towns.RaidNpcRoutes.Single(r => r.Type == type).RecruitNpc;
                        var street = resources.Towns.Areas.Values.Single(a => a.Map(quests).Npcs.Any(n => n.Id == recruit));
                        var from = peer.SavedTownPosition();
                        if (from.Area != street.Area)
                        {
                            var gate = resources.Towns.Entrance(from, new(town, street.Area, 0, 0), quests)!;
                            peer.Send(36, Area(town, street.Area, gate.X, gate.Y, town, from.Area)); Drain(i);
                        }
                    }
                }
                foreach (int lead in new[] { 0, 2 })
                {
                    var leader = peers[lead]; var member = peers[lead + 1];
                    if (raid) leader.Send(664, Build(w => { w.Write(type); w.Write(Name("Team" + lead)); w.Write(new byte[] { 0, 0, 0, 7 }); }));
                    else leader.Send(12, Build(w => { w.Write((byte)0); w.Write((byte)0); w.Write(Name("war")); w.Write((byte)4);
                        w.Write(0u); w.Write((byte)5); w.Write((ushort)0); w.Write((byte)0); w.Write((byte)(town == 67 ? 5 : 0));
                        w.Write((ushort)0); w.Write((byte)7); }));
                    Drain(lead);
                    byte[] Peer(ushort id, bool invite) => Build(w => { w.Write(id); w.Write((byte)(raid ? 10 : 0)); w.Write(0u); if (invite) w.Write(new byte[6]); });
                    leader.Send(10, Peer(member.Id, true)); Drain(lead);
                    member.Send(11, Peer(leader.Id, false));
                    That(Drain(lead + 1)[lead + 1].Any(p => p is { Kind: 1, Opcode: 11, Body: [1, ..] }), $"{town} 两人真实组队");
                }
                CheckScene(true);
                for (int i = 0; i < 4; i++)
                {
                    var from = peers[i].SavedTownPosition();
                    var waiting = resources.Towns.Areas[(town, area)].Map(quests).Npcs.FirstOrDefault(n => n.Id == npc);
                    var gate = raid ? new Location(town, area, (ushort)waiting!.X, (ushort)(waiting.Y + 30)) :
                        town == 67 ? new Location(67, 2, 40, 249) : Game.Characters.ChannelAreaLanding.DecideArea(resources.Towns, town, area, 95, quests).Spot!;
                    peers[i].Send(36, Area(town, area, gate.X, gate.Y, town, from.Area, npc: npc));
                    var rows = Drain(i)[i];
                    That(peers[i].SavedTownPosition().Area == area && rows.Any(p => p is { Kind: 0, Opcode: 24 }), $"{town} 成员{i}进等待区");
                    if (town == 67 && i == 0)
                    {
                        peers[0].Send(1652);
                        var denied = Drain(0)[0];
                        That(denied.Any(p => p is { Kind: 1, Opcode: 1652, Body: [0, 0, 0] }) &&
                            denied.All(p => p.Opcode != 1671), "队员未到齐不启动战役");
                        Bytes(denied.Single(p => p.Opcode == 1709).Body, Network.Builders.ServerNoticePackets.Build(
                            "魔界大战", "请确认所有队员已到达等待区并准备就绪。"), "未到齐时提示队长");
                    }
                    if (i % 2 == 1) That(rows.Any(p => p is { Kind: 0, Opcode: 23 } && U16(p.Body) == peers[i - 1].Id), "同队进区装载队长");
                }
                CheckScene(false);
                // 真实写入失败必须保留原成员，不能先广播移除或自动重放踢人。
                fixture.Sql($"CREATE TRIGGER reject_street BEFORE UPDATE OF area ON characters WHEN OLD.id={peers[1].Id} AND NEW.area<>OLD.area BEGIN SELECT RAISE(ABORT,'street save failure'); END");
                try
                {
                    if (raid) peers[0].Send(665, Build(w => w.Write(peers[1].Id)));
                    else peers[0].Send(14, [1]);
                    var rejected = Drain(0);
                    That(peers[1].SavedTownPosition().Area == area && rejected[1].All(p =>
                        p is not { Kind: 0, Opcode: 9 or 10 or 23 or 24 or 591 } and not { Kind: 1, Opcode: 665 }),
                        $"{town} 位置写入失败不发布移除及返街，成员保留原位置");
                    CheckScene(false);
                }
                finally { fixture.Sql("DROP TRIGGER reject_street"); }
                foreach (int i in new[] { 1, 3, 0, 2 })
                {
                    int caller = i == 1 ? 0 : i;
                    if (raid) peers[caller].Send(665, Build(w => w.Write(peers[i].Id)));
                    else if (i == 1) peers[caller].Send(14, [1]);
                    else peers[caller].Send(13);
                    var rows = Drain(caller)[i];
                    byte streetArea = town == 32 ? (byte)3 : (byte)1;
                    That(peers[i].SavedTownPosition() is { } saved && saved.Area == streetArea && saved.Town == town &&
                        rows.Count(p => p is { Kind: 0, Opcode: 23 } && U16(p.Body) == peers[i].Id && p.Body[2] == town && p.Body[3] == streetArea) == 1 &&
                        rows.Count(p => p is { Kind: 0, Opcode: 24 } && p.Body[0] == town && p.Body[1] == streetArea) == 1,
                        $"{town} 踢人、退队及末人解散均回公共街区：{i}");
                }
                CheckScene(true);
            }
            finally { foreach (var peer in peers) peer.Dispose(); }
        }
    }
}
