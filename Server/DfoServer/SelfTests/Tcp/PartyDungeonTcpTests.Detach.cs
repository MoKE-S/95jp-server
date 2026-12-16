using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Handlers;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static async Task RunDetachStressAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var rooms = DungeonRoomCatalog.Load(resources.Archive, resources.Towns.Geometry);
        rooms.TestRoomTransform = room =>
        {
            if (room.Monsters.FirstOrDefault(m => m.RankKind == "[normal]") is not { } white) return room;
            var monsters = room.Monsters.Concat(Enumerable.Repeat(white with { Team = 100 }, 3)).ToArray();
            var teams = room.MonsterTeams is not { } original ? null : room.Monsters.Select((m, i) =>
                i < original.Count ? original[i] : m.Team ?? 100).Concat(Enumerable.Repeat(100, 3)).ToArray();
            return room with { Monsters = monsters, MonsterTeams = teams };
        };
        await using var fixture = new TcpTestFixture(source with { DungeonKillWaveEnabled = true },
            Path.Combine(root, "detach"), resources: resources) { DungeonRooms = rooms };
        var instances = new System.Collections.Concurrent.ConcurrentQueue<(PartyDungeonInstance Dungeon, PartySnapshot Party)>();
        var previous = DungeonHandler.KillInterleave.Value;
        DungeonHandler.KillInterleave.Value = (session, _) =>
        {
            instances.Enqueue((session.PartyDungeon!, session.CurrentParty!()!));
            return Task.CompletedTask;
        };
        try { await fixture.StartAsync(); }
        finally { DungeonHandler.KillInterleave.Value = previous; }
        int total = 0;
        foreach (int count in new[] { 1, 25 })
        {
            var teams = new List<Coop>();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var team = new Coop(fixture, resources, $"dt{count:D2}{i:D2}", new Location(38, 2, 1085, 249), [3145], 94, 4);
                    teams.Add(team);
                    team.Join(); team.Enter(3, 0); team.Load();
                    var map = team.Map;
                    var offsets = Enumerable.Range(0, map[18]).Select(j => 19 + j * 22)
                        .Where(j => map[j + 13] <= 1 && map[j + 14] == 0).Take(2).ToArray();
                    That(offsets.Length == 2, "集中断线前需两只普通怪");
                    var leader = team.Peers[0];
                    leader.SendDeathBurst(offsets.Select(j => FormalDungeonTcpTests.Death(U16(map, j + 6), leader.Id, map[j + 12])));
                    foreach (var peer in team.Peers)
                        foreach (int j in offsets)
                        {
                            WirePacket packet;
                            do { packet = peer.Read(); } while (packet is not { Kind: 0, Opcode: 38 });
                            That(U16(packet.Body, 0) == U16(map, j + 6), "断线前四人按序收到真实死亡波次");
                        }
                }
            }
            finally { foreach (var team in teams) team.Dispose(); }
            total += count * 4;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (fixture.Events().Count(row => row.GetProperty("Kind").GetString() == "disconnected") < total)
                await Task.Delay(50, timeout.Token);
            That(instances.Count == count, "每队捕获一个真实实例");
            while (instances.TryDequeue(out var captured))
            {
                That(!captured.Dungeon.Members.Any() && captured.Party.Members.Length == 4 &&
                    captured.Party.Members.All(m => m.Actor.Session.PartyDungeon is null && !m.Actor.Owner.IsCurrent),
                    "全队断线后副本名册为空，原四人已解除实例与租约");
                That(!captured.Party.TownIdentity.IsCurrent, "最后成员离开使原队伍生命周期失效");
            }
            That(!fixture.Events().Any(row => row.GetProperty("Kind").GetString() == "disconnect_cleanup_failed"),
                "四人及百人集中下线各清理阶段均无异常");
        }
    }
}
