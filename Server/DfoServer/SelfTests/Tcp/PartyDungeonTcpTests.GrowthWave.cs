using System.Diagnostics;
using System.Buffers.Binary;
using DfoServer.GameWorld.Towns;
using DfoServer.GameWorld.Dungeons;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static async Task RunGrowthWaveAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var rooms = DungeonRoomCatalog.Load(resources.Archive, resources.Towns.Geometry);
        rooms.TestRoomTransform = room =>
        {
            if (room.Monsters.FirstOrDefault(monster => monster.RankKind == "[normal]") is not { } normal) return room;
            // 合成普通怪仅进入本轮测试目录，保持原生入场、地图、掉落与队伍链路。
            const int extra = 18;
            var monsters = room.Monsters.Concat(Enumerable.Repeat(normal with { Team = 100 }, extra)).ToArray();
            var teams = room.MonsterTeams is not { } original ? null : room.Monsters.Select((monster, index) =>
                index < original.Count ? original[index] : monster.Team ?? 100).Concat(Enumerable.Repeat(100, extra)).ToArray();
            return room with { Monsters = monsters, MonsterTeams = teams };
        };
        const int kills = 16;
        var serial = await MeasureAsync(false);
        var wave = await MeasureAsync(true);
        Console.WriteLine($"DEATH_WAVE_WIRE deaths={kills} members=2 baseline_first_ms={serial.First:F3} baseline_last_ms={serial.Last:F3} wave_first_ms={wave.First:F3} wave_last_ms={wave.Last:F3}");

        async Task<(double First, double Last)> MeasureAsync(bool coalesce)
        {
            await using var fixture = new TcpTestFixture(source with { DungeonKillWaveEnabled = coalesce },
                Path.Combine(root, coalesce ? "party-wave" : "party-serial"), resources: resources) { DungeonRooms = rooms };
            await fixture.StartAsync();
            using var party = new Coop(fixture, resources, coalesce ? "wave" : "serial", new Location(38, 2, 1085, 249), [3145], 94, 2);
            party.Join();
            party.Enter(3, 0);
            party.Load();
            var map = party.Map;
            int[] offsets = Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                .Where(i => map[i + 13] <= 1 && map[i + 14] == 0).Take(kills + 5).ToArray();
            That(offsets.Length >= kills + 2, "夹具包含足够普通怪供波次与断线用例");
            var leader = party.Peers[0];
            byte[] Report(int offset) => FormalDungeonTcpTests.Death(U16(map, offset + 6), leader.Id, map[offset + 12]);
            var expected = offsets.Take(kills).Select(offset => U16(map, offset + 6)).ToArray();
            long started = Stopwatch.GetTimestamp();
            leader.SendDeathBurst(offsets.Take(kills).Select(Report));
            var leaderDeaths = ReadVisuals(leader, expected, started, out var expDuringVisuals);
            _ = ReadVisuals(party.Peers[1], expected, started, out _);
            var replies = party.All();
            That(replies[0].Count(packet => packet is { Kind: 0, Opcode: 37 }) + expDuringVisuals == (coalesce ? 1 : kills),
                "逐只模式逐怪同步经验，合批模式只同步一次");
            That(CountReceipts() == 2L * kills, "每个队员持有逐怪成长回执");

            if (coalesce)
            {
                using var held = new SqliteConnection($"Data Source={fixture.Database};Pooling=False");
                held.Open();
                var tail = offsets.Skip(kills).Take(2).ToArray();
                var tailKeys = tail.Select(offset => U16(map, offset + 6)).ToArray();
                using (var blocker = held.BeginTransaction(deferred: false))
                {
                    leader.SendDeathBurst(tail.Select(Report));
                    foreach (var peer in party.Peers)
                        ReadVisuals(peer, tailKeys, started, out _);
                    That(CountReceipts() == 2L * kills, "写锁未释放时双方已收到全部死亡通知，数据库未新增回执");
                    // 另一队员断线， leader 同时送入取物、进门和结果请求。
                    var pickupBody = new byte[20];
                    BinaryPrimitives.WriteUInt32LittleEndian(pickupBody, uint.MaxValue);
                    leader.Send(43, pickupBody);
                    leader.Send(45, new byte[100]);
                    leader.Send(46, DungeonSettlementProtocolTests.Report((leader.Id, 20), (party.Peers[1].Id, 20)));
                    party.Peers[1].Dispose();
                    blocker.Rollback();
                }
                var after = Drain(leader);
                That(CountReceipts() == 2L * (kills + tail.Length), "断线及后继命令前，两名成员的波尾全部持久化");
                var exp = Array.FindIndex(after, packet => packet is { Kind: 0, Opcode: 37 });
                var pickup = Array.FindIndex(after, packet => packet is { Kind: 1, Opcode: 43 });
                var move = Array.FindIndex(after, packet => packet is { Kind: 1, Opcode: 45 });
                That(exp >= 0 && pickup > exp && move > exp, "波尾经验同步先于取物与进门应答");
            }
            return leaderDeaths;

            long CountReceipts() => Convert.ToInt64(fixture.Query("SELECT COUNT(*) FROM character_dungeon_growth_receipts")[0][0]);
        }

        static (double First, double Last) ReadVisuals(TcpPeer peer, ushort[] keys, long started, out int growth)
        {
            double first = 0;
            int next = 0;
            growth = 0;
            while (next < keys.Length)
            {
                var packet = peer.Read();
                if (packet is { Kind: 0, Opcode: 37 }) growth++;
                if (packet is not { Kind: 0, Opcode: 38 }) continue;
                That(U16(packet.Body, 0) == keys[next], "连续死亡按客户端发送顺序确认");
                if (next++ == 0) first = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            return (first, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}
