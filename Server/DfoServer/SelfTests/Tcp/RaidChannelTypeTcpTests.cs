using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Network.Builders;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

// ACK LOGIN第3字节安装已确认的频道类型：团本准入与普通频道冒险团标签共用该上下文。
internal static class RaidChannelTypeTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "raid-channel-type"), resources: resources);
        await fixture.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        byte normal = endpoints.Keys.Min();
        foreach (var (channel, type) in new[] { ((byte)19, (byte)0x17), ((byte)20, (byte)0x20), ((byte)39, (byte)0x2D),
            ((byte)41, (byte)0x36), ((byte)42, (byte)0x32), (normal, (byte)22), ((byte)32, (byte)0), ((byte)43, (byte)0) })
        {
            using var peer = Open(fixture, "chtype" + channel, gamePort: endpoints[channel], channelNumber: channel);
            That(peer.LoginEndpoint.Length > 3 && peer.LoginEndpoint[3] == type,
                $"频道 {channel} ACK LOGIN 第 3 字节 = 0x{type:X2}（实际 0x{(peer.LoginEndpoint.Length > 3 ? peer.LoginEndpoint[3] : -1):X2}）");
        }
        int ticketCase = 0;
        foreach (var (raidType, channel, guide, required, held, box) in new[] {
            (0, 19, false, 10096296, 10096296, 0), (1, 20, false, 10159649, 10159649, 10162065),
            (2, 39, false, 10306760, 10306760, 10306761), (3, 42, false, 10308560, 10308560, 10308561),
            (3, 42, true, 10309342, 10309342, 10309343), (2, 39, false, 10306760, 10309054, 10309055),
            (3, 42, false, 10308560, 10309342, 0), (3, 42, true, 10309342, 10308560, 0) })
        {
            string account = "panelticket" + ticketCase++;
            var point = new DfoServer.GameWorld.Towns.Location(38, 0, 629, 196);
            using (var owner = new DfoServer.Game.Accounts.AccountOwners().Acquire(account, () => { }))
            {
                var repository = new DfoServer.Persistence.CharacterRepository(fixture.Database);
                var candidate = DfoServer.Game.Characters.CharacterCreation.Prepare(account, resources.Characters.Get(0), point, point, resources.Learning.Get);
                var learning = DfoServer.Game.Skills.SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
                var role = repository.Create(owner, candidate with { Level = 95, AcceptedStoryLevel = 95,
                    CompletedQuests = [12829, 3779, 2903, 4872, 8935, 8672], InitialLearning = learning });
                var items = resources.ItemResources;
                DfoServer.Game.Inventory.Services.InventoryService.Commit(repository, owner, role,
                    new DfoServer.Game.Inventory.Services.InventoryService(items.Items, items.GoldLimits, items.EpicPieces)
                        .Grant(role, [new(box == 0 ? held : box, 1)]));
            }
            using var peer = Open(fixture, account, gamePort: endpoints[(byte)channel], channelNumber: (byte)channel);
            peer.Select(); AntonRaidTcpTests.Drain(peer);
            byte recruitRoles = checked((byte)(1 + ticketCase % 7));
            peer.Send(664, Build(writer => { writer.Write((byte)raidType); writer.Write(Name("Ticket"));
                writer.Write(new byte[] { guide ? (byte)1 : (byte)0, 0, 0, recruitRoles }); }));
            var initial = AntonRaidTcpTests.Until(peer, 0, 590).Body;
            That(RaidPanelTests.ReadGuideFlag(initial, 4) == guide, "四团真实建队DC仅取实际模式，不随可开战人数变化");
            That(RaidPanelTests.ReadRecruitRoles(initial, 4) == recruitRoles, "四团普通/引导建队列表回填实际招募对象");
            var created = AntonRaidTcpTests.Until(peer, 1, 664).Body;
            That(created is [1, ..], "四团原生664创建供费用查询的真实攻坚队");
            uint key = U32(created, 1);
            if (ticketCase == 1) PublicStats(fixture, resources, peer, (byte)(key >> 24));
            string changedTitle = "Changed" + ticketCase;
            foreach (byte changedRoles in Enumerable.Range(1, 7).Select(value => (byte)value))
            {
                peer.Send(670, Build(writer => { writer.Write((byte)raidType); writer.Write(Name(changedTitle)); writer.Write(changedRoles); }));
                var changed = AntonRaidTcpTests.Until(peer, 0, 591).Body;
                That(U32(changed, 4) == 2 && RaidPanelTests.ReadRecruitRoles(changed, 8) == changedRoles,
                    "四团七种改名招募组合经真实670和591回填，不被默认7覆盖");
                Bytes(AntonRaidTcpTests.Until(peer, 1, 670).Body, [1], "队长修改标题及招募对象成功");
                foreach (byte mode in new byte[] { 0, 2 })
                {
                    peer.Send(1361, Build(writer => { writer.Write(mode); writer.Write(key); }));
                    That(RaidPanelTests.ReadRecruitRoles(AntonRaidTcpTests.Until(peer, 1, 1361).Body, 6) == changedRoles,
                        "四团重新查询完整记录继续保留真实招募对象");
                }
            }
            foreach (byte invalid in new byte[] { 0, 8, 255 })
            {
                peer.Send(670, Build(writer => { writer.Write((byte)raidType); writer.Write(Name("Invalid")); writer.Write(invalid); }));
                Bytes(AntonRaidTcpTests.Until(peer, 1, 670).Body, [0, 19, 0], "非法招募对象不提交改名");
            }
            peer.Send(833, Build(writer => { writer.Write((byte)0); writer.Write(0u); writer.Write(0x100u);
                writer.Write((uint)raidType); writer.Write(Name(changedTitle)); }));
            var search = AntonRaidTcpTests.Until(peer, 0, 756).Body;
            That(U32(search) >= 1 && U32(search, 8) >= 1 && RaidPanelTests.ReadRecruitRoles(search, 12) == 7,
                "非法修改后搜索仍保留最后合法标题及招募组合");
            if (box != 0)
            {
                peer.Send(658, [0]);
                var unopened = AntonRaidTcpTests.Until(peer, 0, 598).Body;
                That(unopened.Length == 9 && unopened[6] == 0 && U16(unopened, 7) == 0,
                    "只有门票盒时未就绪，不能把盒子当作票据");
                AntonRaidTcpTests.Until(peer, 1, 658);
                peer.Send(160, Build(writer => { writer.Write((short)65); writer.Write(1); }));
                var opened = AntonRaidTcpTests.Until(peer, 1, 160).Body;
                That(opened.Length == 26 && opened[0] == 1 && U32(opened, 2) == box &&
                    U32(opened, 18) == held && U32(opened, 22) == 1, "卢克/漩涡/普雷普通与引导盒真实160产出票据");
                var delta = AntonRaidTcpTests.Until(peer, 0, 14).Body;
                int at = Enumerable.Range(0, U16(delta, 1)).Select(index => 3 + 123 * index)
                    .Single(index => U32(delta, index + 2) == held);
                int expires = resources.ItemResources.Items.Get(held).Expiration.Resolve(DateTimeOffset.UtcNow);
                That(U32(delta, at + 56) == expires && expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    "各票据按自身资源截止生成123B期限字段");
                That(fixture.Query("SELECT json_extract(item_core,'$.ExpireTime') FROM character_inventory_items " +
                    "WHERE character_id=$p0 AND json_extract(item_core,'$.ItemId')=$p1", peer.Id, held) is [[long saved]] && saved == expires,
                    "各票据期限真实持久化，与客户端收到的期限相同");
            }
            string before = fixture.Snapshot("SELECT item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id);
            foreach (byte flag in new byte[] { 0, 1 })
            {
                peer.Send(658, [flag]);
                var body = AntonRaidTcpTests.Until(peer, 0, 598).Body;
                That(body.Length == 9 && U32(body) == 1 && U16(body, 4) == peer.Id &&
                    body[6] == (held == required ? 1 : 0) && U16(body, 7) == (held == required ? 1 : 0),
                    "四团费用查询返回本人真实就绪，普通与引导门票隔离：" + account);
                Bytes(AntonRaidTcpTests.Until(peer, 1, 658).Body, [1], "两种658查询都正确收尾");
            }
            That(before == fixture.Snapshot("SELECT item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id),
                "658的0和1都只查询，不扣票或修改期限");
        }
        // 在名册发布后改库，覆盖直接C2S4权威准入、入城后换频道及新登录先8的936分流。
        foreach (var (channel, label, level, entryQuest, prerequisite) in new[]
            { ((byte)19, "anton", 85, 12829, 3779), ((byte)20, "luke", 90, 2903, 4872) })
        foreach (int scenario in Enumerable.Range(0, 4))
        {
            string account = label + "admission" + scenario;
            var point = new DfoServer.GameWorld.Towns.Location(38, 0, 629, 196);
            DfoServer.Game.Characters.Character role;
            using (var owner = new DfoServer.Game.Accounts.AccountOwners().Acquire(account, () => { }))
            {
                var repository = new DfoServer.Persistence.CharacterRepository(fixture.Database);
                if (scenario < 2)
                    role = repository.Create(owner, new(label + "Gate" + scenario, point, point)
                        { Level = (byte)level, CompletedQuests = [entryQuest, prerequisite] });
                else
                {
                    // 此场景先真实入城，使用与本组票据角色一致的完整剧情、技能和经验前置。
                    var candidate = DfoServer.Game.Characters.CharacterCreation.Prepare(label + "Gate" + scenario,
                        resources.Characters.Get(0), point, point, resources.Learning.Get);
                    var learning = DfoServer.Game.Skills.SkillPointLedger.Synchronize(0, 0, (byte)level,
                        candidate.InitialLearning with { Experience = resources.Growth.GetLevelStartExperience(level) }, resources.Learning);
                    role = repository.Create(owner, candidate with { Level = (byte)level, AcceptedStoryLevel = (byte)level,
                        CompletedQuests = [entryQuest, prerequisite], InitialLearning = learning });
                }
            }
            using var peer = Open(fixture, account, gamePort: endpoints[channel], channelNumber: channel);
            if (scenario == 2)
            {
                // 先真实入城再返回选角，确保后面的过期等级走权威准入，而非新登录选频道门禁。
                peer.Select(nativeSwitch: true);
                peer.Barrier();
                peer.Send(7, []);
                peer.Expect(1, 7, [1]);
                peer.Expect(0, 2);
                peer.Send(8, [255, 255, 2]);
            }
            else if (scenario == 3) peer.Send(8, [255, 255, 2]);
            peer.Send(1278, []); peer.Expect(1, 1278, [1]);
            if (scenario < 2)
                fixture.Sql("DELETE FROM character_completed_quests WHERE character_id=$p0 AND quest_id=$p1",
                    role.Id, scenario == 0 ? entryQuest : prerequisite);
            else if (scenario == 2)
                fixture.Sql("UPDATE characters SET level=$p1 WHERE id=$p0", role.Id, level - 1);
            string before = fixture.Snapshot("SELECT town,area,x,y,return_town,return_area,revision FROM characters WHERE id=$p0", role.Id);
            peer.Send(4, [0, 0]);
            peer.Expect(1, 4, [0, 96, 0]);
            if (scenario == 3) peer.Expect(0, 936, []);
            peer.Send(1278, []); peer.Expect(1, 1278, [1]);
            That(fixture.Snapshot("SELECT town,area,x,y,return_town,return_area,revision FROM characters WHERE id=$p0", role.Id) == before,
                label + "拒绝过期名册、缺前置、等级越界或新登录沿旧团本频道入城，不保存落点/返回地区且连接仍可处理后续请求");
        }
    }
    static void PublicStats(TcpTestFixture fixture, TcpTestResources resources, TcpPeer viewer, byte server)
    {
        const string account = "viewstats";
        var items = resources.ItemResources;
        var charm = InventoryRewardGrantService.Create(items.Items.Get(400360005));
        Character target;
        using (var owner = new Game.Accounts.AccountOwners().Acquire(account, () => { }))
        {
            var repository = new Persistence.CharacterRepository(fixture.Database);
            var role = CharacterCreation.Prepare("ViewStats", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            target = repository.Create(owner, role with { Level = 5,
                InitialLearning = role.InitialLearning with { Experience = resources.Growth.GetLevelStartExperience(5) },
                Inventory = role.Inventory with { Items = role.Inventory.Items.Add(new(0, new(InventoryListType.Main, 3), charm)) } });
            repository.CommitInventory(owner, target, new(target.Inventory, target.Inventory with
                { AccountWallet = target.Inventory.AccountWallet.SetContractExpiry(128, 2_000_000_000) }, "profile_pcroom_fixture"));
        }
        fixture.Sql($"INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix) VALUES(1,'资料公会','profile',{target.Id},1000)");
        fixture.Sql($"INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES(1,{target.Id},1,1000)");
        using var player = Open(fixture, account);
        player.Send(8, [255, 255, 2]); player.Send(4, [0, 0]);
        var entry = AntonTcpProbe.Barrier(player, "公会与网吧角色进入城镇");
        That(entry.Any(p => p is { Kind: 1, Opcode: 4 }) && entry.Any(p => p.Opcode == 487 && U32(p.Body, 1) == 1276),
            "目标选角时本人实际收到守护石福利");
        var stats = new CharacterStatComputer(resources.Characters);
        var basis = stats.Compute(target);
        var bonus = new PublicProfileStatBonus(items.RecoveryConsumables.VariousBuffs, items.Items,
            items.CharacterInvestmentMetadata.ReadPublicStatEffects);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var equipped = bonus.Apply(basis, target, [], 0, now);
        var pc = bonus.Apply(basis, target, [], 1249, now);
        var all = bonus.Apply(basis, target, [new(3, 1276, 0)], 1249, now);
        That(equipped.PhysicalAttack > basis.PhysicalAttack && equipped.PhysicalDefense > basis.PhysicalDefense &&
            equipped.MagicalAttack > basis.MagicalAttack && equipped.MagicalDefense > basis.MagicalDefense &&
            pc.PhysicalAttack > equipped.PhysicalAttack && all.PhysicalAttack > pc.PhysicalAttack,
            $"真实符咒/网吧/守护石逐项增加公开四维：{basis.PhysicalAttack}/{equipped.PhysicalAttack}/{pc.PhysicalAttack}/{all.PhysicalAttack}");
        That(bonus.Apply(basis, target, [new(3, 1276, 0), new(3, 1276, 0), new(3, 1277, now)], 1249, now) == all,
            "相同增益去重，过期增益不算");
        That(bonus.Apply(basis, target with { Level = 4 }, [], 0, now) == basis, "低于5级无快捷栏加成");
        var depleted = InventoryRewardGrantService.Create(items.Items.Get(400360000)) with { Durability = 0 };
        Character WithSlots(params InventoryItem[] slots) => target with { Inventory = new([.. slots]) };
        var active = new InventoryItem(1, new(InventoryListType.Main, 8), charm);
        var empty = new InventoryItem(2, new(InventoryListType.Main, 3), depleted);
        That(bonus.Apply(basis, WithSlots(empty, active with { Position = new(InventoryListType.Main, 9) }), [], 0, now) == basis,
            "有限符咒能量耗尽及非快捷格装备不参与");
        That(bonus.Apply(basis, WithSlots(empty, active, active with { Uid = 3, Position = new(InventoryListType.Main, 5) }), [], 0, now) == equipped,
            "跳过无效物品，只计首件有效快捷栏装备");
        That(bonus.Apply(basis with { PhysicalAttack = 32760 }, target, [], 1249, now).PhysicalAttack == short.MaxValue,
            "公开属性加算不回绕");
        viewer.Send(8, [(byte)target.Id, (byte)(target.Id >> 8), 3]);
        viewer.ExpectOtherPlayerActor(target.Id, 10);
        var detail = viewer.Expect(0, 2).Body;
        Bytes(detail.AsSpan(28, 89), CharacterStatsPackets.Build(all), "普通查看仅在目标的89B属性中补三种来源");
        viewer.Send(821, [server, (byte)target.Id, (byte)(target.Id >> 8), 0, 10]);
        var actor = viewer.ExpectOtherPlayerActor(target.Id, 10).Body;
        var raid = viewer.Expect(0, 757).Body;
        Bytes(raid.AsSpan(actor.Length), detail.AsSpan(3), "757与普通查看的完整公开资料一致");
        That(stats.Compute(target) == basis, "公开资料不改本人基础属性");
    }
}
