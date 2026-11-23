using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class RevisedBeastTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var f = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DfoServer.Development.Dungeons.DungeonEntryProbeMode.Disabled }, Path.Combine(root, "revised-beast"), resources: resources);
        const string account = "beast-tcp";
        Character[] roles;
        using (var owner = new AccountOwners().Acquire(account, () => { }))
        {
            var repository = new CharacterRepository(f.Database, resources.Quests);
            roles = Enumerable.Range(0, 4).Select(index =>
            {
                byte level = index == 1 ? (byte)95 : index == 2 ? (byte)89 : (byte)90;
                var seed = CharacterCreation.Prepare("BeastTcp" + (char)('A' + index), resources.Characters.Get(0),
                    resources.Towns.Room, resources.Towns.InitialReturn, resources.Learning.Get);
                var role = repository.Create(owner, seed with
                {
                    Level = level, AcceptedStoryLevel = level, CompletedQuests = index == 3 ? [] : [5927],
                    ActiveMainQuests = index == 1 ? [new(0, 5970, 0) { AcceptanceId = Guid.NewGuid() }] : [],
                    InitialLearning = SkillPointLedger.Synchronize(0, 0, level, seed.InitialLearning with
                        { Experience = resources.Growth.GetLevelStartExperience(level) }, resources.Learning)
                });
                var inventory = new InventoryService(resources.ItemResources.Items, resources.ItemResources.GoldLimits,
                    resources.ItemResources.EpicPieces);
                return InventoryService.Commit(repository, owner, role, inventory.Grant(role, [new(10303752, 20)]));
            }).ToArray();
        }
        await f.StartAsync();
        foreach (var role in roles.Skip(2))
        {
            string before = f.Snapshot("SELECT * FROM characters WHERE id=$p0", role.Id);
            using var peer = Open(f, account, gamePort: ChannelTcpTests.Endpoints(f)[49], channelNumber: 49);
            peer.Send(8, [255, 255, 2]); // 原生首次名册确认只消费请求，不重复下发登录名册。
            peer.Send(4, Build(writer => writer.Write(role.Slot)));
            peer.Expect(1, 4, [0, 96, 0]);
            // 拒绝后仍在选角阶段，使用该阶段可用的只读名册请求核对连接。
            peer.Send(8, [255, 255, 2]);
            peer.Expect(0, 2);
            That(f.Snapshot("SELECT * FROM characters WHERE id=$p0", role.Id) == before,
                "89级已完成5927及90级未完成5927均拒绝选角，连接继续且完整角色不变");
        }
        foreach (var role in roles.Take(2))
        {
            string ReturnSnapshot() => f.Snapshot("SELECT return_town,return_area,return_x,return_y,return_direction FROM characters WHERE id=$p0", role.Id);
            string ordinaryReturn = ReturnSnapshot();
            using (var peer = Open(f, account, gamePort: ChannelTcpTests.Endpoints(f)[49], channelNumber: 49))
            {
                That(peer.LoginEndpoint[3] == 40, "魔兽49号入口登录投影真实type40");
                peer.Select(role.Slot, prepared: true, nativeSwitch: true);
                peer.Barrier();
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[38L, 1L]] && ReturnSnapshot() == ordinaryReturn,
                    "魔兽选角进入共享赛丽亚房间38/1，完整普通返回地区保持不变");
                var done = new HashSet<int> { 5927 };
                var street = ChannelAreaLanding.DecideArea(resources.Towns, 51, 1, 95, done).Spot!;
                // bottom发送空body1426，沿真实频道出房规则解析落点，不用普通36模拟出房。
                peer.Travel(51, 1, street.X, street.Y, 38, 1, bottom: true);
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[51L, 1L]] && ReturnSnapshot() == ordinaryReturn,
                    "1426以23/24直达魔兽街道51/1，不覆盖普通返回地区");
                var waiting = resources.Towns.Entrance(street, new Location(51, 2, 0, 0), done)!;
                peer.Travel(51, 2, waiting.X, waiting.Y, 51, 1);
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[51L, 2L]] && ReturnSnapshot() == ordinaryReturn,
                    "进入魔兽候战区51/2仍保留完整普通返回地区");
                string active = f.Snapshot("SELECT * FROM character_active_main_quests WHERE character_id=$p0", role.Id);
                peer.Send(15, new byte[4]);
                peer.Expect(1, 15, [1]);
                peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 1]);
                peer.Expect(0, 1444, [0,0,0,0,0,0,0,0,2,4,2,4]);
                byte[] selection = peer.Expect(0, 27).Body;
                int dungeon = RevisedBeastSelection.DailyDungeon(f.UtcNow);
                That(selection.Length == 46 && selection[41] == 1 && U32(selection, 42) == dungeon,
                    "真实选图只发布业务日唯一魔兽图");
                byte[] entry = new byte[25];
                BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)dungeon);
                entry[4] = checked((byte)role.Slot); entry[9] = entry[10] = 255;
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(16), role.Slot == 0 ? 0u : 5970u);
                peer.Send(16, entry);
                peer.Expect(0, 1444, [1,0,0,0,1,0,0,0,2,4,2,4]);
                var info = peer.Expect(0, 28).Body;
                That(U32(info) == dungeon && info[4] == role.Slot, "0和5970上下文均进入真实对应难度实例");
                var map = peer.Expect(0, 29).Body;
                // 正式装配在入场后发布实际记次，任务记录不得因兼容入口被改写。
                peer.Barrier(packet => That(packet.Opcode is 1444 or 14 or 36 or 550,
                    $"入场仅接收费用和次数投影，实际{packet.Opcode}: {Convert.ToHexString(packet.Body)}"));
                That(f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=5335", role.Id)
                    is [[1L, 1L]], "五图入场提交共享5335账本");
                That(f.Snapshot("SELECT * FROM character_active_main_quests WHERE character_id=$p0", role.Id) == active,
                    "5970接取身份与材料进度不因入图被清除或自动完成");
                // 合成击杀走真实TCP死亡、阶段奖励及终局提交，结果菜单不能借普通翻牌资格。
                peer.Send(72, [1, 1]); peer.Barrier();
                That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id=$p0", role.Id) is [[0L]],
                    "未终局不能借选择其他地下城产生奖励或退场");
                FormalDungeonTcpTests.Load(peer); peer.Barrier();
                var move = new byte[100]; move[0] = 1;
                peer.Send(45, move);
                map = PartyDungeonTcpTests.Drain(peer).Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
                FormalDungeonTcpTests.Load(peer); peer.Barrier();
                var beast = SelfTestCatalogs.Rooms(resources.Archive).RevisedBeastEncounter(checked((byte)role.Slot))!;
                var bosses = Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                    .OrderBy(at => U32(map, at + 8) == beast.AnneId ? 0 : 1).ToArray();
                That(bosses.Length == 2, "改版遭遇房同时部署两名领主");
                foreach (int at in bosses)
                {
                    peer.Send(39, FormalDungeonTcpTests.Death(U16(map, at + 6), peer.Id, map[at + 12]));
                    bool anne = U32(map, at + 8) == beast.AnneId;
                    if (anne) peer.Expect(1, 39, [0,0,0,map[at + 6],map[at + 7]]);
                    else
                    {
                        var death = peer.Expect(0, 38).Body;
                        That(U16(death) == U16(map, at + 6), "领主真实死亡广播保持对象键");
                    }
                    int results = 0;
                    peer.Barrier(packet =>
                    {
                        That(packet.Opcode is 14 or 1409 or 1410 or 1444, "魔兽死亡只发布资产、阶段/终局及次数");
                        if (packet.Opcode == 1409) results++;
                    });
                    That(results == (anne ? 0 : 1), "仅歇罗死亡发布一次终局结果");
                }
                That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id=$p0", role.Id) is [[1L]],
                    "真实双领主死亡提交专用终局");
                string settled = f.Snapshot();
                byte option = role.Slot == 0 ? (byte)1 : (byte)2;
                peer.Send(72, [2, option]); peer.Expect(1, 72, [1, 2, option]); peer.Barrier();
                That(f.Snapshot() == settled, "结果焦点请求只确认菜单，不退场或再次发奖");
                peer.Send(72, [1, option]); peer.Expect(1, 72, [1, 1, option]);
                if (option == 1)
                {
                    peer.Expect(1, 15, [1]);
                    peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 1]);
                    peer.Expect(0, 1444, [1,0,0,0,1,0,0,0,1,3,1,3]);
                    selection = peer.Expect(0, 27).Body;
                    That(selection.Length == 46 && selection[41] == 1 && U32(selection, 42) == dungeon,
                        "选择其他地下城发布完整魔兽选图与真实入场/领奖次数");
                    peer.Barrier();
                    peer.Send(72, [1, 1]); peer.Barrier();
                    That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id=$p0", role.Id) is [[1L]],
                        "重复旧结果请求不能再次退场、扣次或发奖");
                    peer.Send(132); peer.Expect(1, 132, [1]);
                }
                peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 0]);
                if (option == 1)
                    That(U16(peer.Expect(0, 23).Body) == peer.Id, "取消重选同步本人候场区位置");
                peer.Expect(0, 24);
                if (option == 2) peer.Expect(0, 21);
                if (option == 2) peer.Expect(0, 356);
                peer.Barrier();
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[51L, 2L]] && ReturnSnapshot() == ordinaryReturn,
                    "副本退场恢复魔兽候场区并保留普通返回地区，仍可继续使用频道");
            }
            using var ordinary = Open(f, account);
            ordinary.Select(role.Slot, prepared: true, nativeSwitch: true);
            ordinary.Barrier();
            That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[38L, 1L]] && ReturnSnapshot() == ordinaryReturn,
                "离开魔兽频道回普通共享房间及原返回地区，不复用51号快照");
        }
        await RunPartyResultAsync(source, root, resources);
    }

    static async Task RunPartyResultAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow);
        await using var f = new TcpTestFixture(source, Path.Combine(root, "revised-beast-party"), resources: resources, clock: clock);
        var repo = new CharacterRepository(f.Database, resources.Quests);
        string[] accounts = ["beast-duo-a", "beast-duo-b"];
        foreach (string account in accounts)
        {
            using var owner = new AccountOwners().Acquire(account, () => { });
            var seed = CharacterCreation.Prepare(account.Replace("-", ""), resources.Characters.Get(0),
                resources.Towns.Room, resources.Towns.InitialReturn, resources.Learning.Get);
            var role = repo.Create(owner, seed with
            {
                Level = 95, AcceptedStoryLevel = 95, CompletedQuests = [5927],
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 95, seed.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning)
            });
            var items = resources.ItemResources;
            var inventory = new InventoryService(items.Items, items.GoldLimits, items.EpicPieces);
            InventoryService.Commit(repo, owner, role, inventory.Grant(role, [new(10303752, 20)]));
        }
        await f.StartAsync();
        int port = ChannelTcpTests.Endpoints(f)[49];
        using var leader = Open(f, accounts[0], gamePort: port, channelNumber: 49);
        using var member = Open(f, accounts[1], gamePort: port, channelNumber: 49);
        foreach (var peer in new[] { leader, member })
        {
            peer.Select(prepared: true, nativeSwitch: true);
            peer.Barrier();
            var done = new HashSet<int> { 5927 };
            var street = ChannelAreaLanding.DecideArea(resources.Towns, 51, 1, 95, done).Spot!;
            peer.Travel(51, 1, street.X, street.Y, 38, 1, bottom: true);
            var waiting = resources.Towns.Entrance(street, new Location(51, 2, 0, 0), done)!;
            peer.Send(36, Area(51, 2, waiting.X, waiting.Y, 51, 1));
            That(Drain(peer).Any(packet => packet is { Kind: 0, Opcode: 24 }), "双人夹具到达魔兽候战区");
        }
        leader.Send(10, Build(w => { w.Write(member.Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); }));
        Both();
        member.Send(11, Build(w => { w.Write(leader.Id); w.Write((byte)0); w.Write(0u); }));
        Drain(member); Drain(leader);
        leader.Send(15, new byte[4]);
        int dungeon = RevisedBeastSelection.DailyDungeon(f.UtcNow);
        That(Both().All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 27, Body.Length: 46 } && U32(packet.Body, 42) == dungeon)),
            "魔兽两人都收到当日地图和选图界面");
        byte[] entry = new byte[25]; BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)dungeon);
        entry[9] = entry[10] = 255;
        leader.Send(16, entry);
        var entered = Both();
        That(entered.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 29 })), "魔兽两人成功进入同一局");
        foreach (var peer in new[] { leader, member }) { peer.Send(37, new byte[8]); Drain(peer); }
        Both();
        var move = new byte[100]; move[0] = 1;
        leader.Send(45, move);
        var map = Both()[0].Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
        foreach (var peer in new[] { leader, member }) { peer.Send(37, new byte[8]); Drain(peer); }
        Both();
        var encounter = SelfTestCatalogs.Rooms(resources.Archive).RevisedBeastEncounter(0);
        foreach (int at in Enumerable.Range(0, map[18]).Select(index => 19 + 22 * index)
                     .OrderBy(at => U32(map, at + 8) == encounter.AnneId ? 0 : 1))
        {
            leader.Send(39, FormalDungeonTcpTests.Death(U16(map, at + 6), leader.Id, map[at + 12]));
            Both();
        }
        That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id IN ($p0,$p1)", leader.Id, member.Id)
            is [[2L]], "组队终局按两名原成员独立提交");
        member.Send(72, [1, 2]);
        That(Drain(member).All(packet => packet is not { Kind: 0, Opcode: 24 }), "非队长不能替全队回城");
        leader.Send(72, [1, 2]);
        That(Both().All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 24 }) &&
            rows.Any(packet => packet is { Kind: 1, Opcode: 72, Body: [1, 1, 2] })), "队长的结果回城同时释放双端");

        leader.Send(15, new byte[4]); Both();
        leader.Send(16, entry); Both();
        foreach (var peer in new[] { leader, member }) { peer.Send(37, new byte[8]); Drain(peer); }
        Both();
        leader.Send(45, move);
        map = Both()[0].Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
        foreach (var peer in new[] { leader, member }) { peer.Send(37, new byte[8]); Drain(peer); }
        Both();
        int anne = Enumerable.Range(0, map[18]).Select(index => 19 + 22 * index).Single(at => U32(map, at + 8) == encounter.AnneId);
        leader.Send(39, FormalDungeonTcpTests.Death(U16(map, anne + 6), leader.Id, map[anne + 12]));
        Both();
        var delay = TimeSpan.FromMilliseconds(encounter.CoinTimeoutMilliseconds);
        leader.Send(40, [0x74, 0, 4, 1, 0, 0]); Both();
        clock.Advance(TimeSpan.FromSeconds(1));
        member.Send(40, [0x74, 0, 4, 1, 0, 0]); Drain(member); Drain(leader);
        await clock.WaitForOneShotTimerAsync(clock.GetUtcNow() + delay);
        clock.Advance(delay - TimeSpan.FromMilliseconds(1));
        That(Both().All(rows => rows.All(packet => packet.Opcode is not (1409 or 24))),
            "先倒地成员到期时队伍仍留在场内，等待最后一人的复活窗口");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        foreach (var peer in new[] { leader, member })
        {
            var result = peer.Expect(0, 1409).Body;
            That(result[4] == 0, "全员超时后每人收到失败结果");
            Drain(peer);
        }
        leader.Send(72, [1, 2]);
        That(Both().All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 24 })),
            "魔兽失败结果也可全队回城");

        WirePacket[][] Both() => [Drain(leader), Drain(member)];
        static WirePacket[] Drain(TcpPeer peer)
        {
            peer.SendBarrier();
            var rows = new List<WirePacket>();
            for (int i = 0; i < 200; i++)
            {
                var packet = peer.Read();
                if (packet is { Kind: 1, Opcode: 1347 })
                {
                    Bytes(packet.Body, [1], "魔兽双人命令屏障");
                    return rows.ToArray();
                }
                That(packet.Kind == 0 || packet.Opcode is 10 or 11 or 15 or 16 or 37 or 39 or 45 or 72 or 1002,
                    $"魔兽双人仅允许组队和副本应答，实际 {packet.Kind}/{packet.Opcode}");
                rows.Add(packet);
            }
            throw new InvalidOperationException("魔兽双人应答超过预算");
        }
    }
}
