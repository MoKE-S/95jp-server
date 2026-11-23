using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FormalDungeonTcpTests
{
    public static async Task RunDazzlementAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.Parse("2026-10-26T12:00:00+08:00"));
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "dungeon-dazzlement"), resources: resources, clock: clock);
        await fixture.StartAsync();
        var dungeonCatalog = SelfTestCatalogs.Dungeons(resources.Archive);
        var tower = dungeonCatalog.DazzlementTower ?? throw new InvalidDataException("TCP 眩惑夹具缺少专表");
        foreach (int dungeon in tower.DungeonsById.Keys)
        {
            var candidate = dungeonCatalog.Get(dungeon);
            That(candidate.IsDazzlementTower && candidate.Mazes.Any(maze =>
                dungeonCatalog.ResolveOrdinaryMaze(candidate, maze, _ => 0).StaticTopology.Supported),
                $"眩惑候选副本 {dungeon} 有可用地图");
        }
        byte[] peerDungeonInfo = [];
        var area = resources.Towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            resources.Towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 7601));
        var done = area.Quests.Concat(area.AnyQuests.Take(1)).Concat(area.Default.Bounds.SelectMany(row => row.Quests))
            .Concat(area.Default.DungeonGates.SelectMany(row => row.Quests)).Distinct().ToArray();
        var bounds = area.Map(done.ToHashSet()).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new DfoServer.GameWorld.Towns.Location(area.Town, area.Area,
            checked((ushort)(bounds.X + bounds.Width / 2)), checked((ushort)(bounds.Y + bounds.Height / 2)));
        Character created;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var candidate = CharacterCreation.Prepare("DazzleTcp", resources.Characters.Get(0), position, position, resources.Learning.Get);
            created = new CharacterRepository(fixture.Database).Create(owner, candidate with
            {
                Level = 95, AcceptedStoryLevel = 95, CompletedQuests = done,
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning)
            });
        }
        using (var peer = Open(fixture))
        {
            peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);
            That(peer.DazzlementState[6] == 0, "首次选角1608→1605恢复1/1，无旧角色状态");
            SelectTowerMap(peer);
            That(peer.DazzlementBindings is [0], "首次选图1608明确清空旧角色遗留名单");
            var (actualDungeon, map) = Enter(peer);
            That(Attempts() == 1 && Bindings() == 1, "首次入场与绑定/日资格一次提交");
            var definition = dungeonCatalog.Get(actualDungeon);
            var maze = dungeonCatalog.ResolveOrdinaryMaze(definition,
                definition.Mazes.Single(row => row.SourceOrdinal == peerDungeonInfo[7]), _ => 0);
            That(maze.StaticTopology.Supported, "眩惑专表抽中路线可解析");
            var route = QuestStoryRouteTests.Path(maze.StaticTopology, new(map[0], map[1]), new(peerDungeonInfo[8], peerDungeonInfo[9]));
            for (int room = 0; room < route.Length; room++)
            {
                Load(peer);
                That(map[0] == route[room].X && map[1] == route[room].Y, "眩惑使用实际抽中部署地图的路线");
                // 末房Boss位于中间行；先清同房普通演员，避免清图后的残留39被当作新死亡。
                foreach (int actor in Enumerable.Range(0, map[18]).OrderBy(index => map[19 + index * 22 + 13] == 3))
                {
                    int at = 19 + actor * 22;
                    if (map[at + 21] != 0) continue;
                    peer.Send(39, Death(U16(map, at + 6), peer.Id, map[at + 12]));
                    var packets = Drain(peer);
                    That(packets.Any(p => p.Opcode == 38), "眩惑真实房间演员的合成击杀得到确认");
                }
                if (room + 1 < route.Length)
                {
                    byte[] move = new byte[100];
                    move[0] = checked((byte)route[room + 1].X); move[1] = checked((byte)route[room + 1].Y);
                    peer.Send(45, move); peer.Expect(1, 45, [1]);
                    map = peer.Expect(0, 29).Body; Drain(peer);
                }
            }
            peer.Send(46, DungeonSettlementProtocolTests.Report(peer.Id, 90));
            var result = Drain(peer);
            var clear = result.Single(packet => packet is { Kind: 0, Opcode: 1607 }).Body;
            That(U32(clear, 4) == 1 && U32(clear, 9) == tower.BasicRewardItemId &&
                !result.Any(packet => packet is { Kind: 0, Opcode: 34 or 35 }),
                "真实 TCP 清图只发眩惑专用首层结果与奖励预告");
            That(result.Any(packet => packet is { Kind: 0, Opcode: 1605 } && packet.Body[0] == 3 && U32(packet.Body, 1) == 1 && packet.Body[6] == 1) &&
                fixture.Query("SELECT count(*) FROM character_dazzlement_tower_clears WHERE character_id=$p0 AND dungeon_id=$p1", created.Id, actualDungeon) is [[1L]],
                "首层储物箱、日次数与实际地图同一通关入账");
            peer.Send(46, DungeonSettlementProtocolTests.Report(peer.Id, 90)); Drain(peer);
            That(fixture.Query("SELECT cleared_floors FROM character_dazzlement_tower_progress WHERE character_id=$p0", created.Id) is [[1L]],
                "重复通关报告不重复推进楼层");
            ReturnTown(peer);
            SelectTowerMap(peer);
            That(peer.DazzlementBindings[0] == 1, "通关回城后名单包含当前角色，供原生绑定确认判定使用");
            Reject(peer);
            var alternate = Request(); BinaryPrimitives.WriteUInt32LittleEndian(alternate, 7602);
            peer.Send(16, alternate); peer.Expect(1, 16, [0, 9, 0, 0]); peer.Barrier();
            var practice = Request(); practice[8] = 1;
            peer.Send(16, practice); peer.Expect(1, 16, [0, 9, 0, 0]); peer.Barrier();
            That(Attempts() == 1, "换报眩惑其它DGN或练习不能绕过当前角色当日资格");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);
            That(peer.DazzlementState[6] == 1, "重登初始化1605从日账本恢复0/1");
            SelectTowerMap(peer); Reject(peer);
            That(Attempts() == 1 && Bindings() == 1, "重连仍拒绝当天重入，未另开实例或重复绑定");
            await ResetAt(DateTimeOffset.Parse("2026-10-27T06:00:00+08:00"));
            SelectTowerMap(peer); Enter(peer); Load(peer); ReturnTown(peer);
            That(Attempts() == 2 && Bindings() == 1, "次日06:00允许原绑定角色进入，未消耗新绑定名额");
            SelectTowerMap(peer); Reject(peer);
            await ResetAt(DateTimeOffset.Parse("2026-10-29T06:00:00+08:00"));
            SelectTowerMap(peer);
            That(peer.DazzlementBindings is [0], "周四边界的选图不回放旧周名单");
            Reject(peer);
            var claim = Build(writer =>
            {
                writer.Write((byte)4);
                writer.Write(-1); writer.Write(tower.BasicRewardItemId);
                for (int slot = 1; slot < 4; slot++) { writer.Write(-1); writer.Write(0); }
            });
            peer.Send(1592, claim);
            var collected = Drain(peer);
            That(collected.Any(packet => packet is { Kind: 1, Opcode: 1592, Body: [1] }) &&
                fixture.Query("SELECT cleared_floors,basic_reward_count FROM character_dazzlement_tower_progress WHERE character_id=$p0", created.Id) is [[0L, 0L]],
                "上周基础奖励到账后当前周进度复位");
            peer.Send(1592, claim); peer.Expect(1, 1592, [0, 19, 0]); peer.Barrier();
            Enter(peer); Load(peer); ReturnTown(peer);
            That(Attempts() == 3 && Bindings() == 1, "新周首次入场原子替换旧绑定周期");

            async Task ResetAt(DateTimeOffset at)
            {
                // 跨多日仍先等待当前已注册的下一次东八区06:00，不依赖其他活动定时器总数。
                var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
                var nextReset = new DateTimeOffset(local.AddHours(-6).Date.AddDays(1).AddHours(6), local.Offset);
                await clock.WaitForOneShotTimerAsync(nextReset);
                clock.Advance(at - clock.GetUtcNow());
                int chunks = 0;
                bool tower = false;
                while (!tower || chunks < peer.InitialDailyBoosterPackets.Length)
                {
                    var packet = peer.Read();
                    if (packet is { Kind: 0, Opcode: 1608 } && !tower)
                    {
                        peer.ExpectDazzlementBindings(packet);
                        That(peer.DazzlementState[6] == 0, "06:00自动刷新1605恢复1/1，不要求再次选图或保活");
                        tower = true;
                    }
                    else if (packet is { Kind: 0, Opcode: 541 })
                    {
                        That(chunks < peer.InitialDailyBoosterPackets.Length, "礼盒日界分片不能重复");
                        Bytes(packet.Body, peer.InitialDailyBoosterPackets[chunks++], "礼盒日界完整零名册保持原序");
                    }
                    else peer.ValidateServiceDayNotice(packet);
                }
                // 礼盒和服务日继续注册下一日；周四眩惑解绑后仍保留两者的正常日界。
                await clock.WaitForOneShotTimerAsync(at.AddDays(1));
                foreach (var packet in PartyDungeonTcpTests.Drain(peer)) peer.ValidateServiceDayNotice(packet);
            }
        }
        await clock.WaitForOneShotTimersAsync(0);

        long Attempts() => (long)fixture.Query("SELECT last_attempt FROM character_dungeon_state WHERE character_id=$p0", created.Id).Single()[0];
        long Bindings() => (long)fixture.Query("SELECT count(*) FROM account_dazzlement_tower_bindings").Single()[0];
        byte[] Request() { byte[] body = new byte[25]; BinaryPrimitives.WriteUInt32LittleEndian(body, 7601); body[9] = 255; body[10] = 255; return body; }
        (int Dungeon, byte[] Map) Enter(TcpPeer peer)
        {
            peer.Send(16, Request()); peer.ExpectDazzlementBindings();
            That(peer.DazzlementState[6] == 1, "入场成功在28之前1605投影已提交日消耗");
            peerDungeonInfo = peer.Expect(0, 28).Body;
            int dungeon = checked((int)U32(peerDungeonInfo, 0));
            That(tower.DungeonsById.ContainsKey(dungeon), "28通知抽中的专表副本");
            var map = peer.Expect(0, 29).Body; Drain(peer); return (dungeon, map);
        }
        void Reject(TcpPeer peer) { peer.Send(16, Request()); peer.Expect(1, 16, [0, 9, 0, 0]); peer.Barrier(); }
        void ReturnTown(TcpPeer peer)
        {
            peer.Send(42); peer.Expect(1, 42, [1]); peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 0]);
            peer.Expect(0, 24); peer.ExpectDazzlementBindings();
            That(peer.DazzlementState[6] == 1, "回城24之后刷新0/1，放弃不返还资格");
            RefreshedQuests(peer); peer.Barrier();
        }
        List<WirePacket> Drain(TcpPeer peer)
        {
            peer.SendBarrier(); var packets = new List<WirePacket>();
            for (int i = 0; i < 100; i++)
            {
                var packet = peer.Read();
                if (packet is { Kind: 1, Opcode: 1347 }) { Bytes(packet.Body, [1], "眩惑命令屏障"); return packets; }
                That(packet.Kind == 0 || packet is { Kind: 1, Opcode: 1002, Body.Length: 13 } ||
                    packet is { Kind: 1, Opcode: 1592 }, "眩惑请求后的通知保持完整包序"); packets.Add(packet);
            }
            throw new InvalidOperationException("眩惑响应超过预算");
        }
    }

}
