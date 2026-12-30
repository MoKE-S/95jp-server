using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Skills;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Marriage;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using DfoServer.Testing.Inventory;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class FatigueDailyResetTcpTests
{
    internal static void CheckEntryPanels(IEnumerable<WirePacket> packets)
    {
        var frames = packets.Where(p => p.Kind == 0 && (p.Opcode is 1545 or 815 || p.Opcode == 550 && U32(p.Body) == 530)).ToArray();
        That(frames is [{ Opcode: 1545 }, { Opcode: 550 }, { Opcode: 815 }], "专包顺序固定、各一次且无晚到覆盖");
        byte[] daybreak = new byte[268];
        daybreak[0] = 2; daybreak[4] = 4; daybreak[5] = 1; daybreak[12] = 0x12; daybreak[13] = 2;
        Bytes(frames[0].Body, daybreak, "黎明总额度2、映射区域260B、530已用0、余项全零");
        Bytes(frames[1].Body, [0x12, 2, 0, 0, 2, 0], "黎明日剩余2无周上限");
        Bytes(frames[2].Body, [0,0,0,0,0,0,0,0,2], "异界基本已入0、追加剩余0、隐藏周剩余2");
    }

    // 东八区周四 06:00，独立于本机疲劳日界。推进后不再发请求或屏障。
    static async Task SpecialChannelResetAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var boundary = new DateTimeOffset(2026, 11, 18, 22, 0, 0, TimeSpan.Zero);
        var clock = new DailyBoosterTestClock(boundary.AddSeconds(-1), TimeZoneInfo.Utc);
        await using var f = new TcpTestFixture(source with { EvildomWarUnlimited = false },
            Path.Combine(root, "special-channel-week"), resources: resources, clock: clock);
        var repo = new CharacterRepository(f.Database, resources.Quests);
        var waiting = GameWorld.Dungeons.EvildomWarCatalog.Load(resources.Archive, SelfTestCatalogs.Dungeons(resources.Archive)).WaitingArea;
        Character Prepare(string account, bool war)
        {
            using var owner = new AccountOwners().Acquire(account, () => { });
            var seed = CharacterCreation.Prepare(account, resources.Characters.Get(0), war ? waiting : resources.Towns.Room,
                war ? waiting : resources.Towns.InitialReturn, resources.Learning.Get);
            return repo.Create(owner, seed with { Level = 95, AcceptedStoryLevel = 95, CompletedQuests = [5927],
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 95, seed.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning) });
        }
        var war = Prepare("weekwar", true);
        var beast = Prepare("weekbeast", false);
        var period = DungeonIncountPolicy.Period(clock.GetUtcNow());
        f.Sql("INSERT INTO character_dungeon_incount VALUES($p0,$p1,5428,$p2,1,$p3,2)", war.Id, "weekwar", period.Day, period.Week);
        await f.StartAsync();
        var ports = ChannelTcpTests.Endpoints(f);
        using var a = Open(f, "weekwar", gamePort: ports[41], channelNumber: 41);
        using var b = Open(f, "weekbeast", gamePort: ports[49], channelNumber: 49);
        a.Select(war.Slot, prepared: true, resumeTown: true, room: false);
        b.Select(beast.Slot, prepared: true, nativeSwitch: true);
        b.Barrier();
        a.Send(2, Build(w => { w.Write((byte)5); w.Write(0x0100007fu); w.Write(0x0100007fu); w.Write((ushort)32000); w.Write(512u); }));
        PartyDungeonTcpTests.Drain(a);
        a.Send(12, Build(w =>
        {
            w.Write((byte)0); w.Write((byte)0); w.Write(3); w.Write("war"u8);
            w.Write((byte)4); w.Write(0u); w.Write((byte)5); w.Write((ushort)0); w.Write((byte)0);
            w.Write((byte)5); w.Write((ushort)0); w.Write((byte)7);
        }));
        var before = PartyDungeonTcpTests.Drain(a).Single(p => p.Opcode == 9 && U16(p.Body, 2) == 9999).Body;
        That(before[^17] == 8 && U32(before, before.Length - 8) == 0 && U32(before, before.Length - 4) == 0,
            "周切前魔界日周次数用尽");
        await clock.WaitForOneShotTimerAsync(boundary, 2);
        clock.Advance(TimeSpan.FromSeconds(1));
        byte[] Until(TcpPeer peer, int opcode)
        {
            for (int i = 0; i < 200; i++)
            {
                var row = peer.Read();
                That(row.Kind == 0 && row.Opcode != 36, "周切不触发本机疲劳重置或意外应答");
                if (row.Opcode == opcode && (opcode != 550 || U32(row.Body) == 5428)) return row.Body;
            }
            throw new InvalidOperationException($"未收到周切通知 {opcode}");
        }
        Bytes(Until(a, 550), [0x34, 0x15, 0, 0, 1, 2], "周切恢复本人5428日周次数");
        var panel = Until(a, 9);
        That(panel[9] == 2 && U16(panel, 13) == war.Id && panel[^17] == 8 && U32(panel, panel.Length - 16) == 1 &&
            U32(panel, panel.Length - 8) == 1 && U32(panel, panel.Length - 4) == 2, "周切同步头像日周剩余");
        Bytes(Until(b, 1444), [0,0,0,0,0,0,0,0,2,4,2,4], "魔兽频道空闲周切重发专用次数");
    }

    public static async Task RunAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        await SpecialChannelResetAsync(options, root, resources);
        await GmFatigueBatteryTcpTests.RunAsync(options, Path.Combine(root, "gm-fill"), resources);
        FatigueBatteryTests.RunResources(resources);
        await FormalDungeonTcpTests.RunFatigueAccelerationExperienceAsync(options, Path.Combine(root, "battery"), resources, false, true);
        ServerItemCycleTests.RunResource(resources.Archive);
        var zone = TimeZoneInfo.Utc;
        var clock = new DailyBoosterTestClock(DateTimeOffset.Parse("2030-05-02T05:59:59Z"), zone);
        var localResetAt = DateTimeOffset.Parse("2030-05-02T06:00:00Z");
        var legacyResetAt = DateTimeOffset.Parse("2030-05-02T22:00:00Z");
        int day = new DateOnly(2030, 5, 1).DayNumber;
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "fatigue-daily"), gm: true, resources: resources, clock: clock);
        var repository = new CharacterRepository(fixture.Database);
        ushort first, second;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var plan = CharacterCreation.Prepare("DailyFirst", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get) with { CompletedQuests = [3145] };
            first = repository.Create(owner, plan).Id;
            repository.Create(owner, plan with { Name = "DailyOffline" });
        }
        using (var owner = new AccountOwners().Acquire("fatigue-other", () => { }))
        {
            var plan = CharacterCreation.Prepare("DailyOther", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            second = repository.Create(owner, plan).Id;
        }
        var supplyOwners = new AccountOwners();
        using (var firstOwner = supplyOwners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        using (var secondOwner = supplyOwners.Acquire("fatigue-other", () => { }))
        {
            var a = repository.LoadCharacter(firstOwner, 0); var b = repository.LoadCharacter(secondOwner, 0);
            var ticket = resources.ItemResources.Items.Get(10002609);
            InventorySnapshot WithTickets(InventorySnapshot inventory, int count) => inventory with
            {
                Items = inventory.Items.Add(new(0, new(InventoryListType.Main, checked((short)ItemSlotBoundService.Range(ticket.Kind, inventory).Start)),
                    new(ticket.Id, ticket.Kind, count))),
                ServerItems = inventory.ServerItems with { RefillDay = day, Refills = [new(ticket.Id, day)] }
            };
            var marriage = MarriageWeddingRules.CreateEngagement(Guid.NewGuid(), 501, a.Id, b.Id, clock.GetUtcNow().ToUnixTimeSeconds()) with
                { State = 4, RingLevel = 0 };
            repository.CommitMarriageTogether(firstOwner, secondOwner, a, b,
                new(a.Inventory, WithTickets(a.Inventory, 2), "marriage_daily_fixture"),
                new(b.Inventory, WithTickets(b.Inventory, 5), "marriage_daily_fixture"), null, marriage);
        }
        fixture.Sql("UPDATE character_fatigue SET used=149,remaining=7,used_maximum=23,context_auxiliary=11,selection_auxiliary=9");
        fixture.Sql("UPDATE character_fatigue_reset_days SET service_day=$p0", day);
        fixture.Sql("UPDATE character_fatigue SET used=155,remaining=1 WHERE character_id=$p0", first);
        int savedQuestDay = DfoServer.Game.Quests.QuestCycle.Day(DateTimeOffset.UtcNow.AddDays(1));
        fixture.Sql("UPDATE characters SET quest_cycle_day=$p0 WHERE id=$p1", savedQuestDay, first);
        await fixture.StartAsync();
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "infinite-fatigue off", out _), "跨日回归关闭无限疲劳，核对真实余额");
        using (var peer = Open(fixture))
        using (var other = Open(fixture, "fatigue-other"))
        {
            peer.Select(); peer.Barrier(); other.Select(); other.Barrier();
            That(Tickets(first) == 2 && Tickets(second) == 5, "本机06:00前不提前补票，也不截断另一账号的超量门票");
            That(fixture.Query("SELECT quest_cycle_day FROM characters WHERE id=$p0", first) is [[long storedDay]] && storedDay == savedQuestDay &&
                fixture.Query("SELECT count(*) FROM character_completed_quests WHERE character_id=$p0 AND quest_id=3145", first) is [[1L]],
                "真实选角允许系统时间早于已存任务服务日，登录不清任务或回退周期");
            FormalDungeonTcpTests.EntryTown(peer);
            byte[] information = [];
            var map = FormalDungeonTcpTests.Enter(peer, information: body => information = body, requestQuestId: 0);
            FormalDungeonTcpTests.Load(peer); PartyDungeonTcpTests.Drain(peer);
            That(Remaining(first) == 0 && Remaining(second) == 7, "06:00前正常首次房间扣至0，不影响另一个账号");
            await clock.WaitForOneShotTimerAsync(localResetAt);
            clock.Advance(TimeSpan.FromSeconds(1));
            await clock.WaitForOneShotTimerAsync(legacyResetAt);
            foreach (var client in new[] { peer, other })
            {
                // 不发送屏障或心跳，直接等定时通知，证明持续在线且没有新请求也会刷新。
                var packet = client.Expect(0,36).Body;
                Bytes(packet, Build(w => { foreach (ushort value in new ushort[] { 0, 156, 23, 0, 11 }) w.Write(value); }),
                    "原生NOTI36即时同步新日疲劳，不改附属字段、不切换客户端状态");
                var notices = PartyDungeonTcpTests.Drain(client);
                That(!notices.Any(row => row is { Kind:0,Opcode:550 }) &&
                    notices.Any(row => row is { Kind:0,Opcode:1536,Body.Length:5 }),
                    "本机六点保留强袭在线推送，不提前刷新东八区日界的副本次数");
            }
            That(Remaining(first) == 156 && Remaining(second) == 156 &&
                fixture.Query("SELECT min(service_day),max(service_day) FROM character_fatigue_reset_days WHERE character_id IN($p0,$p1)", first, second) is [[long min, long max]] && min == day + 1 && max == day + 1,
                "在线副本和城镇两账号各恢复一次且日戳已提交");
            That(Tickets(first) == 3 && Tickets(second) == 5,
                "无客户端请求跨本地06:00，副本中有婚戒的角色由2补到3，另一账号已有5张不扣减");
            peer.Send(37, new byte[8]); PartyDungeonTcpTests.Drain(peer);
            That(Remaining(first) == 156, "跨日不清除已加载房间的疲劳去重记录");
            foreach (int at in Enumerable.Range(0, map[18]).Select(index => 19 + index * 22)
                .Where(at => map[at + 13] <= 3 && map[at + 21] == 0))
            {
                peer.Send(39, FormalDungeonTcpTests.Death(U16(map, at + 6), peer.Id, map[at + 12]));
                PartyDungeonTcpTests.Drain(peer);
            }
            var maze = SelfTestCatalogs.Dungeons(resources.Archive).Get(3).Mazes[information[7]];
            var current = new DfoServer.GameWorld.Dungeons.DungeonPoint(map[0], map[1]);
            var link = maze.StaticTopology.Links!.First(row => row.First == current || row.Second == current);
            var next = link.First == current ? link.Second : link.First;
            var move = new byte[100]; move[0] = checked((byte)next.X); move[1] = checked((byte)next.Y);
            peer.Send(45, move); peer.Expect(1, 45, [1]); peer.Expect(0, 29);
            FormalDungeonTcpTests.Load(peer); PartyDungeonTcpTests.Drain(peer);
            That(Remaining(first) == 155 && Remaining(second) == 156, "原实例跨日后仍可正常过图，新房间实扣1，不影响另一账号");

            await clock.WaitForOneShotTimerAsync(legacyResetAt);
            clock.Advance(TimeSpan.FromHours(16));
            foreach (var client in new[] { peer, other })
            {
                var early = new List<WirePacket>();
                bool received = false;
                for (int count = 0; count < 200; count++)
                {
                    var notice = client.Read();
                    That(notice.Kind == 0 && notice.Opcode is not (36 or 1536), "东八区日界不重复刷新本机疲劳或强袭");
                    early.Add(notice);
                    if (notice.Opcode != 550) continue;
                    That(notice.Body.Length == 6 && U32(notice.Body) > 0, "原生日界在线推送完整副本次数");
                    received = true;
                    break;
                }
                That(received, "无客户端请求时仍在原东八区日界推送副本次数");
                var later = PartyDungeonTcpTests.Drain(client);
                CheckEntryPanels(early.Concat(later));
                client.Barrier(); // 同业务日再驱动一次，不能重发任一专包。
                That(!later.Any(row => row is { Kind:0,Opcode:36 or 1536 }), "原日界刷新不触发本机日切通知");
            }
        }
        await clock.WaitForOneShotTimersAsync(0);
        using (var peer = Open(fixture))
        {
            peer.Select(1); peer.Barrier();
            That(fixture.Query("SELECT remaining FROM character_fatigue WHERE character_id=(SELECT id FROM characters WHERE name='DailyOffline')") is [[156L]],
                "未在线角色在选角时补齐日切，不要求06:00在线");
        }
        await clock.WaitForOneShotTimersAsync(0);
        await fixture.StopAsync();
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "日切后存档完整，退出收尾不遗留时钟任务");
        long Remaining(ushort id) => Convert.ToInt64(fixture.Query("SELECT remaining FROM character_fatigue WHERE character_id=$p0", id).Single()[0]);
        long Tickets(ushort id) => Convert.ToInt64(fixture.Query("""
            SELECT COALESCE(SUM(json_extract(i.item_core,'$.Value')),0)
            FROM character_inventory_items i JOIN character_inventory_slots s ON s.item_uid=i.item_uid
            WHERE i.character_id=$p0 AND s.list_type=0 AND json_extract(i.item_core,'$.ItemId')=10002609
            """, id).Single()[0]);
    }
}
