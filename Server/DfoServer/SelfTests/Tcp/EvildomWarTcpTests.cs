using System.Buffers.Binary;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.PartyDungeonTcpTests;

namespace DfoServer.Testing;

internal static class EvildomWarTcpTests
{
    static bool PanelKind(byte[] body, int count, byte kind)
    {
        int offset = body.Length - (5 + 12 * count);
        return offset > 10 && body[offset - 1] == kind && body[offset] == 8 && U32(body, offset + 1) == count;
    }

    // 不发送保活或屏障推动刷新：两条空闲 TCP 必须分别收到自己的额度和同一份队伍扩展。
    static async Task CheckPanelAsync(TcpTestFixture fixture, List<TcpPeer> peers, int port)
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        async Task Switch(int expectedRevision, bool unlimited)
        {
            var configuration = JsonSerializer.SerializeToElement(new Game.Raids.RaidLimitSnapshot(EvildomWar: unlimited));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/configurations/raid-limits")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { expectedRevision, configuration, confirm = true })
            };
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            That(response.IsSuccessStatusCode, "真实热切换CAS提交");
        }
        void Check(TcpPeer peer, byte daily, byte weekly, bool own, bool raid, bool entries = false)
        {
            var panels = new List<WirePacket>();
            bool gotCount = false, gotRaid = false;
            for (int i = 0; i < 90; i++)
            {
                var p = peer.Read();
                if (entries && p.Kind == 0 && (p.Opcode is 1545 or 815 || p.Opcode == 550 && U32(p.Body) == 530))
                {
                    panels.Add(p);
                    continue;
                }
                That(p.Kind == 0 && p.Opcode is 550 or 1446 or 9, $"空闲连接次数刷新包 {p.Kind}/{p.Opcode}");
                if (p.Opcode == 1446) { gotRaid = RaidPanelTests.ReadWeeklyClears(p.Body).Count == 4; continue; }
                if (p.Opcode == 550)
                {
                    if (U32(p.Body) == 5428)
                    {
                        Bytes(p.Body, peer == peers[0] ? [0x34, 0x15, 0, 0, 1, 2] : [0x34, 0x15, 0, 0, daily, weekly], "5428本人日周剩余");
                        gotCount = true;
                    }
                    continue;
                }
                if (entries) FatigueDailyResetTcpTests.CheckEntryPanels(panels);
                That(gotCount == own && gotRaid == raid && PanelKind(p.Body, 2, 5) && p.Body[9] == 2 &&
                    U16(p.Body, 13) == peers[0].Id && U16(p.Body, 21) == peers[1].Id &&
                    U32(p.Body, p.Body.Length - 20) == 1 && U32(p.Body, p.Body.Length - 16) == 2 &&
                    U32(p.Body, p.Body.Length - 8) == daily && U32(p.Body, p.Body.Length - 4) == weekly,
                    "异额队员按真实槽位刷新；550/1446仅发目标本人");
                return;
            }
            throw new InvalidOperationException("未收到魔界队伍扩展");
        }
        void Weekly(uint daily, uint weekly)
        {
            peers[1].Send(789, [0]);
            peers[1].Expect(0, 718);
            var body = peers[1].Expect(0, 719).Body;
            int block = checked(6 + (int)U32(body, 2));
            That(body[1] == 1 && body.Length == block + 0x51 && U32(body, block + 7 * 4) == weekly &&
                U32(body, block + 0x24 + 7 * 4) == daily, "719第7列周/日已用与开关一致");
        }
        var drinker = peers[1];
        string target = (string)fixture.Query("SELECT account FROM characters WHERE id=$p0", drinker.Id)[0][0];
        void Fatigue(int used)
        {
            drinker.Expect(0, 36, [(byte)used, 0, 156, 0, 0, 0, 0, 0, 0, 0]);
            foreach (var client in peers)
            {
                var body = client.Expect(0, 9).Body;
                That(PanelKind(body, 2, 5) && body[9] == 2 && U16(body, 21) == drinker.Id &&
                    U16(body, body.Length - 24) == 0 && U16(body, body.Length - 12) == used && U16(body, body.Length - 10) == 156,
                    "队伍双方看到恢复药或无限疲劳变化，队长未串值");
                client.Barrier();
            }
            That(fixture.Query("SELECT used,remaining FROM character_fatigue WHERE character_id=$p0", drinker.Id) is [[49L,107L]],
                "恢复药只恢复1点，GM无限疲劳不动账本");
        }
        drinker.Send(515, Build(w => { w.Write((ushort)68); w.Write((byte)0); w.Write(0u); w.Write(58u); w.Write(0u); w.Write(0u); }));
        drinker.Expect(1, 515, [1, 68, 0, 0, 58, 0, 0, 0]);
        Fatigue(49);
        foreach (var flag in new[] { "on", "off" })
        {
            That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, $"account {target} infinite-fatigue {flag}", out var reply) &&
                reply.StartsWith("OK ", StringComparison.Ordinal), "在线切换单账号无限疲劳");
            Fatigue(flag == "on" ? 0 : 49);
        }
        await Switch(0, true);
        foreach (var peer in peers) Check(peer, 1, 2, true, true);
        Weekly(0, 0);
        peers[1].Barrier(); // 共享队伍门禁释放后 719 必须已写完，不能额外应答。
        await Switch(1, false);
        foreach (var peer in peers) Check(peer, 0, 0, true, true);
        Weekly(1, 2);
        var id = peers[1].Id;
        string account = (string)fixture.Query("SELECT account FROM characters WHERE id=$p0", id)[0][0];
        // 已在线成员在新开战前恰好有一张过期席位。只种旧付款事实，不直接调用退票方法。
        string battle = Guid.NewGuid().ToString("N");
        var payment = new EvildomWarPayment(new(id, 0, 1, Guid.NewGuid(), 1), 1, 0, 5428,
            DungeonIncountPolicy.Period(fixture.UtcNow), null, 0, 0);
        fixture.Sql("INSERT INTO evildom_war_battles VALUES($p0,0,1,'{}')", battle);
        fixture.Sql("INSERT INTO character_evildom_war_seats VALUES($p0,$p1,$p2,$p3,1,1,$p4,$p5)",
            id, account, battle, Guid.NewGuid().ToString("N"), JsonSerializer.Serialize(payment), Guid.NewGuid().ToString("N"));
        peers[0].Send(1652);
        WirePacket[] RefundFrames(TcpPeer peer)
        {
            var rows = new List<WirePacket>();
            while (rows.Count < 8)
            {
                var packet = peer.Read();
                That(packet is { Kind: 0, Opcode: 1671 or 9 or 550 } or { Kind: 1, Opcode: 1652 }, "退票与开战仅下发已知通知");
                rows.Add(packet);
                if (rows.Any(p => p.Opcode == 9) && rows.Any(p => p.Opcode == 1671)) return rows.ToArray();
            }
            throw new InvalidOperationException("退票通知未到齐");
        }
        var first = RefundFrames(peers[0]);
        var second = RefundFrames(peers[1]);
        That(first.Any(p => p is { Kind: 1, Opcode: 1652, Body: [1] }) &&
            second.Any(p => p is { Kind: 0, Opcode: 550, Body: [0x34, 0x15, 0, 0, 1, 1] }) &&
            new[] { first, second }.All(rows => rows.Any(p => p is { Kind: 0, Opcode: 9 } && p.Body[9] == 2 &&
                PanelKind(p.Body, 2, 5) && U32(p.Body, p.Body.Length - 4) == 1)) &&
            fixture.Query("SELECT state FROM character_evildom_war_seats WHERE battle_id=$p0", battle) is [[3L]],
            "开战前退票后本人550及同队action2同步");
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, $"account {account} weekly-entry-reset", out var answer) &&
            answer.StartsWith("OK ", StringComparison.Ordinal), "GM在线重置副本次数");
        Check(peers[1], 1, 2, true, true, entries: true);
        Check(peers[0], 1, 2, false, false);
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, $"account {account} reward-limit-reset", out var reward) &&
            reward.StartsWith("OK ", StringComparison.Ordinal), "GM仅重置奖励");
        foreach (var client in peers) client.Barrier();
    }

    public static Task RunAsync(ServerOptions source, string root, TcpTestResources resources) =>
        RunScenariosAsync(source with { EvildomWarUnlimited = false }, root, resources, unlimited: false);

    public static Task RunUnlimitedAsync(ServerOptions source, string root, TcpTestResources resources) =>
        RunScenariosAsync(source with { EvildomWarUnlimited = true }, root, resources, unlimited: true);

    internal static Task RunLoadingTimeoutAsync(ServerOptions source, string root, TcpTestResources resources) =>
        RunScenariosAsync(source with { EvildomWarUnlimited = false }, root, resources, unlimited: false, loadingTimeoutProbe: true);

    static async Task RunScenariosAsync(ServerOptions source, string root, TcpTestResources resources, bool unlimited,
        bool loadingTimeoutProbe = false)
    {
        int before = Count;
        var catalog = EvildomWarCatalog.Load(resources.Archive, SelfTestCatalogs.Dungeons(resources.Archive));
        if (!unlimited && !loadingTimeoutProbe)
        {
            EvildomWarPacketTests.RunCore();
            EvildomWarTransactionTests.Run(resources, catalog, root);
            EvildomWarRewardTransactionTests.Run(resources, catalog, root);
            EvildomWarRewardBatchTests.Run(resources, catalog, root);
            EvildomWarRecoveryTransactionTests.Run(resources, catalog, root);
            EvildomWarHiddenTransactionTests.Run(resources, catalog, root);
            EvildomWarGuideTests.Run(resources, catalog, root);
        }
        That(catalog.Dungeons.Length == 15 && catalog.MemberLimits.OrderBy(row => row.Key).Select(row => row.Value).SequenceEqual([4, 4, 1]) &&
            catalog.IncountDungeon == 5428 && catalog.NeedFatigue == 30 && catalog.DailyLimit == 1 && catalog.WeeklyLimit == 2,
            "魔界大战准入读取自身PVF，不借用400000016、raid成员数或8672任务");
        That(catalog.HiddenDungeons.Select(row => (row.Mode, row.Id, row.RawWeight))
                .SequenceEqual(new[] { ((byte)0, 5421, 1000), ((byte)1, 5427, 1000), ((byte)2, 5441, 1000) }) &&
            catalog.AntiEvilLimits.OrderBy(row => row.Key).Select(row => row.Value).SequenceEqual([5000, 5150, 4000]),
            "隐藏图独立于五图面板，三模式抗魔阈值完整解析而不作为硬禁入条件");
        That(catalog.MovieTime == 74 && catalog.DisconnectWaitTime == 300 && catalog.DisconnectRetryItem == 10310974 &&
            catalog.SwordBuffRate == 15 && catalog.ShieldBuffRate == 15 && catalog.RecruitingArea == new DfoServer.GameWorld.Towns.Location(67, 1, 891, 291),
            "魔界影片、断线、剑盾及招募位置读取实际资源，解析不代表机制已生效");
        That(catalog.Rewards is [_, _, _, _, _, { GroupRaw: 3, TypeRaw: 0, ItemRaw: -1, CountRaw: 0, WeightRaw: 9372 },
                { GroupRaw: 3, TypeRaw: 1, ItemRaw: 10310788, CountRaw: 1, WeightRaw: 500 }] &&
            catalog.HardModeRewards.Length == 5 && catalog.GuideModeRewards.Where(row => row.GroupRaw == 3).Sum(row => row.WeightRaw) == 9922,
            "奖励保留原五元组、哨兵和非满额权重，困难表独立保存而不猜叠加或替代");
        var academy = SelfTestCatalogs.Dungeons(resources.Archive).Get(5424);
        That(academy.Mazes is [var academyMaze] && academyMaze.Width == 3 && academyMaze.Height == 2 &&
            academyMaze.MapSpecification!.Select(map => map.Id).SequenceEqual([500095, 500096, 500097, 500098]),
            "5424顶层完整布局兼容解析，尺寸与四张地图均保持真实资源");
        // 固定本组业务时钟，保留全队1671整包精确断言；实际发送跨秒不应改变同一战况的测试预期。
        var clock = new Inventory.DailyBoosterTestClock(unlimited
            ? new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero) : DateTimeOffset.UtcNow);
        bool skipHidden = false;
        if (!unlimited && !loadingTimeoutProbe)
        {
            using var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            port.Start();
            source = source with { GmWebPort = ((System.Net.IPEndPoint)port.LocalEndpoint).Port };
        }
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, loadingTimeoutProbe ? "evildom-loading-timeout" : unlimited ? "evildom-war-unlimited" : "evildom-war"), resources: resources, gm: true,
            evildomHiddenDraw: bound => skipHidden ? bound - 1 : 0, clock: clock);
        await fixture.StartAsync();
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "infinite-fatigue off", out var fatigueMode) &&
            fatigueMode == "OK {\"infiniteFatigue\":false}", "魔界大战资格与扣费回归显式关闭开发无限疲劳");
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        int sequence = 0;
        int completedBattles = 0;
        var fullRouteCoverage = new HashSet<(byte Mode, int Members, uint Dungeon)>();
        string[] scenarios = loadingTimeoutProbe ? ["normal-duo-full"] : unlimited ? ["guide", "guide"] : ["panel", "training-solo", "normal-solo", "hard-solo", "hard-duo", "hard-chapel-duo", "normal-trio", "guide-overfull", "ticket-solo",
            "no-party", "wrong-kind", "wrong-mode", "not-leader", "fatigue", "daily", "weekly", "rollback", "hard", "normal", "guide", "hard-esc-duo",
            "normal-duo-full", "normal-duo-hidden", "hard-duo-hidden", "guide-no-hidden"];
        foreach (string scenario in scenarios)
        {
            bool escDuo = scenario == "hard-esc-duo";
            bool chapelDuo = scenario == "hard-chapel-duo";
            bool auditRoute = scenario is "normal-duo-full" or "normal-duo-hidden" or "hard-duo-hidden" or "guide-no-hidden" ||
                !unlimited && (chapelDuo || scenario == "guide");
            skipHidden = chapelDuo || escDuo || scenario is "normal-duo-full" or "guide-no-hidden";
            byte mode = scenario.StartsWith("normal", StringComparison.Ordinal) || scenario == "training-solo" ? (byte)0 :
                scenario.StartsWith("guide", StringComparison.Ordinal) ? (byte)2 : (byte)1;
            int count = scenario switch { "normal-solo" or "training-solo" or "hard-solo" or "guide" or "ticket-solo" => 1,
                "guide-no-hidden" => 1, "hard-duo" or "hard-chapel-duo" or "hard-esc-duo" or "guide-overfull" or "normal-duo-full" or "normal-duo-hidden" or "hard-duo-hidden" => 2,
                "panel" => 2, "normal-trio" => 3, _ => 4 };
            var peers = new List<TcpPeer>();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    string account = unlimited ? "warunlimited" : "evil" + sequence++;
                    ushort slot = 0;
                    if (!unlimited || completedBattles == 0)
                    {
                        using var owner = new AccountOwners().Acquire(account, () => { });
                        var candidate = CharacterCreation.Prepare("War" + sequence, resources.Characters.Get(0),
                            catalog.WaitingArea, catalog.WaitingArea, resources.Learning.Get);
                        var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                        { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
                        var role = new CharacterRepository(fixture.Database).Create(owner, candidate with
                        { Level = 95, AcceptedStoryLevel = 95, InitialLearning = learning,
                            Inventory = scenario == "panel" && i == 1 ? candidate.Inventory with { Items = candidate.Inventory.Items.Add(
                                new(0, new(InventoryListType.Main, 68), new(490001834, ItemKind.Consumable, 1))) } : scenario is "training-solo" or "hard-duo" or "rollback" ? GuildTrainingEntryTcpTests.Coins(candidate.Inventory, resources) : scenario == "ticket-solo" ? candidate.Inventory with { Items = candidate.Inventory.Items.Add(
                                new(0, new(InventoryListType.Main, 65), new(10310974, ItemKind.Consumable, 1) { ExpireTime = 2145852000 })) } : candidate.Inventory });
                        slot = role.Slot;
                        if (scenario is "training-solo" or "hard-duo" or "rollback") GuildTrainingEntryTcpTests.SelectTraining(fixture, role.Id);
                        if (i == 1 && scenario == "panel")
                            fixture.Sql("UPDATE character_fatigue SET remaining=106,used=50 WHERE character_id=$p0", role.Id);
                        if (i == count - 1 && scenario == "fatigue")
                            fixture.Sql("UPDATE character_fatigue SET remaining=29,used=maximum-29 WHERE character_id=$p0", role.Id);
                        if (unlimited || i == count - 1 && scenario is "daily" or "weekly" or "ticket-solo" or "panel")
                        {
                            var period = DungeonIncountPolicy.Period(fixture.UtcNow);
                            fixture.Sql("INSERT INTO character_dungeon_incount VALUES($p0,$p1,5428,$p2,$p3,$p4,$p5)",
                                role.Id, account, period.Day, unlimited || scenario is "daily" or "ticket-solo" or "panel" ? 1 : 0,
                                period.Week, unlimited || scenario is "weekly" or "ticket-solo" or "panel" ? 2 : 0);
                        }
                    }
                    var peer = Open(fixture, account, gamePort: endpoints[41], channelNumber: 41);
                    peers.Add(peer);
                    peer.Select(slot, prepared: true, resumeTown: true, room: false);
                    That(peer.LoginEndpoint[3] == 54 && fixture.Query("SELECT town,area FROM characters WHERE id=$p0", peer.Id) is [[67L, 2L]],
                        "真实type54频道恢复67/2等待区");
                    peer.Send(2, Build(writer =>
                    {
                        writer.Write((byte)5); writer.Write(0x0100007fu); writer.Write(0x0100007fu);
                        writer.Write((ushort)(32000 + i)); writer.Write(512u);
                    }));
                    Drain(peer);
                }
                WirePacket[][] All(TcpPeer? caller = null)
                {
                    caller ??= peers[0];
                    var packets = new WirePacket[peers.Count][];
                    packets[peers.IndexOf(caller)] = Drain(caller);
                    foreach (var peer in peers.Where(peer => peer != caller)) packets[peers.IndexOf(peer)] = Drain(peer);
                    return packets;
                }
                All();
                var leader = peers[0];
                if (scenario != "no-party")
                {
                    leader.Send(12, Build(writer =>
                    {
                        writer.Write((byte)0); writer.Write((byte)0); writer.Write(3); writer.Write("war"u8);
                        writer.Write((byte)4); writer.Write(0u); writer.Write((byte)5); writer.Write((ushort)0); writer.Write((byte)0);
                        writer.Write(scenario == "wrong-kind" ? (byte)0 : (byte)5);
                        writer.Write(scenario == "wrong-mode" ? (ushort)3 : (ushort)mode); writer.Write((byte)7);
                    }));
                    byte partyKind = scenario == "wrong-kind" ? (byte)0 : (byte)5;
                    ushort partyMode = scenario == "wrong-mode" ? (ushort)3 : mode;
                    var created = All()[0].Last(packet => packet is { Kind: 0, Opcode: 9 } && U16(packet.Body, 2) == 9999).Body;
                    That(created.Length == 79 && created[30] == partyKind && U16(created, 31) == partyMode &&
                        created[61] == partyKind && created[62] == 8 && U32(created, 63) == 1 &&
                        U16(created, 67) == completedBattles * 30 && U16(created, 69) == 156 &&
                        U32(created, 71) == (scenario == "ticket-solo" ? 0 : 1) && U32(created, 75) == (scenario == "ticket-solo" ? 0 : 2),
                        "CMD12名册的设置与最终类型均为原请求值，不能在芮兹菜单前清成普通队伍");
                    foreach (var peer in peers.Skip(1))
                    {
                        leader.Send(10, Build(writer => { writer.Write(peer.Id); writer.Write((byte)0); writer.Write(0u); writer.Write(new byte[6]); }));
                        All();
                        peer.Send(11, Build(writer => { writer.Write(leader.Id); writer.Write((byte)0); writer.Write(0u); }));
                        That(All(peer).Take(peers.IndexOf(peer) + 1).All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 9 } &&
                            U16(packet.Body, 2) == 9999 && PanelKind(packet.Body, peers.IndexOf(peer) + 1, partyKind))),
                            "所有队员加入时最终安装同一Party类型，不能把魔界队伍覆盖为0");
                    }
                    if (scenario == "hard")
                    {
                        leader.Send(121, [1]);
                        leader.Expect(1, 121, [1]);
                        That(All().All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 9 } &&
                            packet.Body[9] == 2 && PanelKind(packet.Body, count, 5) && packet.Body[^(12 * count + 12)] == 1)),
                            "委任后的成员增量保持魔界类型5及新队长，开始菜单资格随真实队长转移");
                        peers[1].Send(121, [0]);
                        peers[1].Expect(1, 121, [1]);
                        That(All(peers[1]).All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 9 } &&
                            packet.Body[9] == 2 && PanelKind(packet.Body, count, 5) && packet.Body[^(12 * count + 12)] == 0)),
                            "重新委任原队长不清除魔界类型，继续使用同一模式开战");
                    }
                }
                if (scenario == "panel")
                {
                    await CheckPanelAsync(fixture, peers, source.GmWebPort);
                    continue;
                }
                if (scenario == "ticket-solo")
                {
                    leader.Send(1652);
                    That(All()[0].Any(packet => packet is { Kind: 1, Opcode: 1652, Body: [0, 0, 0] }), "日周耗尽时魔界开战拒绝");
                    leader.Send(515, Build(w => { w.Write((ushort)65); w.Write((byte)0); w.Write(0u); w.Write(214u); w.Write(0u); w.Write(0u); }));
                    leader.Expect(1, 515, Convert.FromHexString("01410000D6000000"));
                    leader.Expect(0, 550, Convert.FromHexString("341500000101")); All();
                }
                string assets = fixture.Snapshot();
                leader.Send(15, BitConverter.GetBytes(5426u));
                That(All()[0].Any(packet => packet is { Kind: 1, Opcode: 15 } && packet.Body[0] == 0) && fixture.Snapshot() == assets,
                    "开战前的15不能绕过专用准入");
                var requester = scenario == "not-leader" ? peers[1] : leader;
                var battleStartedAt = clock.GetUtcNow();
                requester.Send(1652);
                var started = All(requester);
                bool accepted = auditRoute || escDuo || scenario is "rollback" or "hard" or "normal" or "guide" or "training-solo" or
                    "normal-solo" or "hard-solo" or "hard-duo" or "hard-chapel-duo" or "normal-trio" or "ticket-solo";
                That(started[peers.IndexOf(requester)].Any(packet => packet is { Kind: 1, Opcode: 1652 } && packet.Body.SequenceEqual(accepted ? new byte[] { 1 } : new byte[] { 0, 0, 0 })) &&
                    fixture.Snapshot() == assets, "1652资格拒绝或冻结战役，首次进图前不提前扣费: " + scenario);
                if (!accepted)
                {
                    var tip = started[peers.IndexOf(requester)].Single(p => p is { Kind: 0, Opcode: 1709 });
                    if (scenario is "fatigue" or "daily" or "weekly")
                        Bytes(tip.Body, DfoServer.Network.Builders.ServerNoticePackets.Build("魔界大战", scenario == "fatigue"
                            ? "有队员的疲劳值不足。" : "有队员的每日或每周入场次数已用尽。"), "1652按实际拒绝原因提示");
                    That(started.All(rows => !rows.Any(packet => packet.Opcode is 1671 or 28 or 29)), "拒绝不发布战斗状态或进图成功");
                    continue;
                }
                int dungeon = mode == 0 ? 5420 : mode == 1 ? 5426 : 5440;
                That(started.All(rows => rows.Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body is { Length: 45 } body &&
                    body[0] == 2 && body[1] == mode && U32(body, 2) == catalog.LimitTime &&
                    U32(body, 6) == 5 && U32(body, 10) == dungeon), "1671先安装本模式五个真实PVF副本，客户端右侧面板可选");
                var info = started[0].Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body;
                int[] stageOrder = scenario == "hard-solo"
                    ? [..Enumerable.Range(0, 4).Where(index => info[15 + index * 7] < 2), 4]
                    : [0, 1, 2, 3, 4];
                if (chapelDuo || escDuo)
                    stageOrder = stageOrder.OrderByDescending(index => U32(info, 10 + index * 7) == 5423).ToArray();
                That(Enumerable.Range(0, 4).Select(i => info[15 + i * 7]).Order().SequenceEqual(new byte[] { 0, 1, 2, 3 }) && info[44] == 3 &&
                    started.All(rows => rows.Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body.AsSpan(6).SequenceEqual(info.AsSpan(6))),
                    "四图属性只抽一次且全队一致，王座开局封锁");
                leader.Send(15, BitConverter.GetBytes((uint)(mode == 0 ? 5416 : mode == 1 ? 5422 : 5436)));
                That(All()[0].Any(packet => packet is { Kind: 1, Opcode: 15 } && packet.Body[0] == 0), "不能直接绕过两层结界进入王座");
                leader.Send(1652);
                That(All()[0].Any(packet => packet is { Kind: 1, Opcode: 1652, Body: [0, 0, 0] }), "重复开战不刷新截止时间或产生第二次计费");
                dungeon = checked((int)U32(info, 10 + stageOrder[0] * 7));
                leader.Send(15, BitConverter.GetBytes((uint)dungeon));
                That(All().All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 27 })), "专用面板15为全队建立原生选图场景");
                var selection = Convert.FromHexString("030000000200000000FFFF0000000000000000000000000000");
                BinaryPrimitives.WriteUInt32LittleEndian(selection, (uint)dungeon);
                if (scenario == "rollback")
                    fixture.Sql("CREATE TRIGGER reject_war BEFORE UPDATE ON character_dungeon_state WHEN NEW.character_id=" + peers[^1].Id +
                        " BEGIN SELECT RAISE(ABORT,'war entry rollback'); END");
                assets = fixture.Snapshot();
                leader.Send(16, selection);
                if (scenario == "rollback")
                {
                    FormalDungeonTcpTests.ExpectEntryRefusal(leader);
                    foreach (var member in peers.Skip(1)) FormalDungeonTcpTests.ExpectEntryRefusal(member, leader: false);
                    That(peers.Skip(1).All(peer => !Drain(peer).Any(packet => packet.Opcode is 28 or 29)) && fixture.Snapshot() == assets,
                        "后续队员SQL失败，全队次数、疲劳和尝试号原子回滚");
                    foreach (var peer in peers) GuildTrainingEntryTcpTests.CheckCoins(fixture, peer.Id, 20);
                    fixture.Sql("DROP TRIGGER reject_war");
                    continue;
                }
                var entered = All();
                if (unlimited)
                    That(entered[0].Any(packet => packet is { Kind: 0, Opcode: 550 } &&
                        packet.Body.AsSpan().SequenceEqual(new byte[] { 0x34, 0x15, 0, 0, 1, 2 })),
                        "不限模式首次入场继续发送5428正值日周额度");
                That(entered.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 1671 } &&
                    packet.Body[0] == 2 && packet.Body[16 + stageOrder[0] * 7] == 1)),
                    "全员入场事务完成后同步战役state2，将选中前置图置为战斗中");
                That(entered.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 28 }) && rows.Any(packet => packet is { Kind: 0, Opcode: 29 })) &&
                    entered.All(rows => Array.FindIndex(rows, packet => packet.Opcode == 28) < Array.FindIndex(rows, packet => packet.Opcode == 29)),
                    "普通/困难/引导均沿正式28→29创建真实地图和怪物: " + scenario);
                long entries = completedBattles + 1;
                long quotaBefore = unlimited || scenario == "ticket-solo" ? 1 : 0;
                bool HasBattleCharge(TcpPeer peer) =>
                    fixture.Query("SELECT used FROM character_fatigue WHERE character_id=$p0", peer.Id) is [[long fatigue]] && fatigue == 30 * entries &&
                    fixture.Query("SELECT COALESCE((SELECT used FROM character_weekly_dungeon WHERE character_id=$p0 AND slot=7),0)", peer.Id) is [[long weekly]] && weekly == (unlimited ? 0 : entries) &&
                    fixture.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=5428", peer.Id)
                        is [[long day, long week]] && day == (unlimited ? quotaBefore : entries + quotaBefore) && week == (unlimited ? quotaBefore * 2 : entries + quotaBefore * 2);
                That(peers.All(HasBattleCharge), "每场每人扣30疲劳；不限次时保持原5428日周及冒险团额度，正常模式计次");
                That(entered.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 9 } && packet.Body[9] == 2 &&
                    PanelKind(packet.Body, count, 5) && Enumerable.Range(0, count).All(i =>
                    {
                        int at = packet.Body.Length - (count - i) * 12;
                        return U16(packet.Body, at) == 30 * entries && U16(packet.Body, at + 2) == 156 &&
                            U32(packet.Body, at + 4) == (unlimited ? 1 : 0) &&
                            U32(packet.Body, at + 8) == (unlimited ? 2 : scenario == "ticket-solo" ? 0 : 1);
                    }))), "首次入场后全队action2逐槽复核真实疲劳、日周剩余: " + scenario);
                leader.Send(16, selection);
                All();
                foreach (var peer in peers) { peer.Send(37, new byte[8]); All(peer); }
                if (scenario is "training-solo" or "hard-duo")
                    foreach (var peer in peers) GuildTrainingEntryTcpTests.CheckCoins(fixture, peer.Id, 19);
                That(fixture.Snapshot() != assets && peers.All(HasBattleCharge),
                    "重复16和加载不再次收费，不按房间扣魔界大战疲劳");
                if (scenario == "hard-duo")
                {
                    // 真实双人付款后回等待区。只让第二人重连期限过期，保留原支付回执和队长未结束的战役。
                    leader.Send(72, [1, 2]);
                    That(All().All(group => group.Any(p => p.Opcode == 24)), "两人已付费回城");
                    var mate = peers[1];
                    fixture.Sql("UPDATE character_evildom_war_seats SET reconnect_until=1 WHERE character_id=$p0", mate.Id);
                    leader.Send(1652);
                    // 退票从另一条连接的日界循环唤醒，不能拿队长自己的屏障当作两端已下发。
                    var rejected = peers.Select(client =>
                    {
                        var frames = new List<WirePacket>();
                        while (frames.Count < 8 && (!frames.Any(p => p.Opcode == 9) ||
                            client == leader && !frames.Any(p => p.Opcode == 1652)))
                        {
                            var p = client.Read();
                            That(p is { Kind: 0, Opcode: 36 or 550 or 1709 or 9 } or { Kind: 1, Opcode: 1652 }, "过期退款无额外业务帧");
                            frames.Add(p);
                        }
                        frames.AddRange(Drain(client));
                        return frames.ToArray();
                    }).ToArray();
                    That(rejected[0].Any(p => p is { Kind: 1, Opcode: 1652, Body: [0,0,0] }) &&
                        rejected[0].All(p => p.Opcode is not (36 or 550)) && HasBattleCharge(leader), "队长仍在战役，拒绝重开且不退队长费用");
                    foreach (var group in rejected)
                    {
                        var tail = group.Last(p => p.Opcode == 9).Body;
                        That(tail[9] == 2 && PanelKind(tail, 2, 5) && U16(tail, tail.Length - 24) == 30 &&
                            U16(tail, tail.Length - 12) == 0 && U32(tail, tail.Length - 8) == 1 && U32(tail, tail.Length - 4) == 2,
                            "拒绝重开不吞已退费成员的最终头像");
                    }
                    Bytes(rejected[1].Single(p => p.Opcode == 36).Body, [0,0,156,0,0,0,0,0,0,0], "退回同日30点疲劳");
                    Bytes(rejected[1].Single(p => p.Opcode == 550).Body, [52,21,0,0,1,2], "席位退款恢复5428");
                    That(fixture.Query("SELECT used,remaining FROM character_fatigue WHERE character_id=$p0", mate.Id) is [[0L,156L]] &&
                        fixture.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=5428", mate.Id) is [[0L,0L]] &&
                        fixture.Query("SELECT state FROM character_evildom_war_seats WHERE character_id=$p0", mate.Id) is [[3L]], "退款已落库且对应真实支付席位");
                }
                WirePacket[][] RetreatAndReenter(int stage)
                {
                    string checkpointSql = "SELECT battle_id,deadline,checkpoint_json FROM evildom_war_battles WHERE battle_id=" +
                        "(SELECT battle_id FROM character_evildom_war_seats WHERE character_id=$p0)";
                    var saved = JsonSerializer.Deserialize<EvildomWarCheckpoint>((string)fixture.Query(checkpointSql, leader.Id)[0][2])!;
                    string beforeRetreat = fixture.Snapshot();
                    string beforeCheckpoint = fixture.Snapshot(checkpointSql, leader.Id);
                    leader.Send(72, [2, 2]);
                    leader.Send(72, [1, 0]);
                    if (peers.Count > 1) peers[1].Send(72, [1, 2]);
                    That(All(peers.Count > 1 ? peers[1] : leader).All(rows => !rows.Any(packet => packet.Opcode is 24 or 28 or 29 or 72)) &&
                        fixture.Snapshot() == beforeRetreat && fixture.Snapshot(checkpointSql, leader.Id) == beforeCheckpoint,
                        "战斗菜单焦点、非撤退选项及非队长不能结束原副本或修改战况");
                    leader.Send(72, [1, 2]);
                    var returned = All();
                    That(returned.All(rows => rows.Any(packet => packet is { Kind: 1, Opcode: 72, Body: [1, 1, 2] }) &&
                            rows.Any(packet => packet is { Kind: 0, Opcode: 3 }) && rows.Any(packet => packet is { Kind: 0, Opcode: 24 }) &&
                            Array.FindIndex(rows, packet => packet.Opcode == 72) < Array.FindIndex(rows, packet => packet.Opcode == 24) &&
                            !rows.Any(packet => packet.Opcode is 34 or 35 or 1673)),
                        "未通关魔界Ins撤退按ACK72和城镇场景返回全队，不伪造结算或奖励: " + scenario);
                    var reopened = JsonSerializer.Deserialize<EvildomWarCheckpoint>((string)fixture.Query(checkpointSql, leader.Id)[0][2])!;
                    That(reopened.View.BattleId == saved.View.BattleId && reopened.View.Deadline == saved.View.Deadline &&
                        reopened.View.Hidden == saved.View.Hidden &&
                        reopened.View.Dungeons.Select(row => row.State).SequenceEqual(saved.View.Dungeons.Select(row => row.State == 1 ? (byte)0 : row.State)) &&
                        returned.All(rows => rows.Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body[16 + stage * 7] == 0),
                        "撤退只重开当前未完成图，保留原战役期限、已完成进度和王座封锁");
                    string returnedCheckpoint = fixture.Snapshot(checkpointSql, leader.Id);
                    leader.Send(72, [1, 2]);
                    That(All().All(rows => !rows.Any(packet => packet.Opcode is 24 or 72 or 1671)) &&
                        fixture.Snapshot(checkpointSql, leader.Id) == returnedCheckpoint,
                        "等待区重复撤退不重复退场或推进战况版本");
                    uint target = U32(info, 10 + stage * 7);
                    leader.Send(15, BitConverter.GetBytes(target));
                    That(All().All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 27 })),
                        "撤退保留完整队伍，全员可以直接重选原图");
                    var retrySelection = (byte[])selection.Clone();
                    BinaryPrimitives.WriteUInt32LittleEndian(retrySelection, target);
                    leader.Send(16, retrySelection);
                    var retry = All();
                    That(retry.All(rows => rows.Any(packet => packet.Opcode == 28) && rows.Any(packet => packet.Opcode == 29)) &&
                         peers.All(HasBattleCharge),
                        "撤退重进创建全队新Run，不重复扣疲劳、日周次数或冒险团周统计");
                    foreach (var peer in peers) { peer.Send(37, new byte[8]); All(peer); }
                    return retry;
                }
                if (scenario is "hard-solo" or "guide") entered = RetreatAndReenter(stageOrder[0]);
                ItemCore[] ReadRewardBag(ushort character) => fixture.Query("""
                    SELECT i.item_core FROM character_inventory_slots s
                    JOIN character_inventory_items i ON i.item_uid=s.item_uid
                    WHERE s.character_id=$p0 AND s.list_type IN (0,46) ORDER BY s.list_type,s.slot_index
                    """, character).Select(row => JsonSerializer.Deserialize<ItemCore>((string)row[0])!).ToArray();
                if (auditRoute || escDuo || scenario is "hard" or "guide" or "normal-solo" or "hard-solo")
                {
                    bool laboratoryCleared = false;
                    for (int step = 0; step < stageOrder.Length; step++)
                    {
                        int stage = stageOrder[step];
                        var beforeReward = unlimited && stage == 4 ? peers.ToDictionary(peer => peer.Id, peer => ReadRewardBag(peer.Id)) : null;
                        if (step == 1 && scenario is "hard" or "normal-solo")
                        {
                            foreach (var peer in peers) { peer.Send(37, new byte[8]); All(peer); }
                            entered = RetreatAndReenter(stage);
                        }
                        uint stageDungeon = U32(info, 10 + stage * 7);
                        var stageEntry = entered[0].Single(packet => packet is { Kind: 0, Opcode: 28 }).Body;
                        byte[] map = entered[0].Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
                        uint actualDungeon = U32(stageEntry, 0);
                        var definition = SelfTestCatalogs.Dungeons(resources.Archive).Get(checked((int)actualDungeon));
                        var maze = definition.Mazes[stageEntry[7]];
                        bool individualParty = definition.IndividualMapMovement && peers.Count > 1;
                        var memberSlots = new byte[peers.Count];
                        if (peers.Count > 1)
                        {
                            var roster = entered[0].Last(packet => packet is { Kind: 0, Opcode: 9 }).Body;
                            That(PanelKind(roster, peers.Count, 5), "魔界名册带完整扩展");
                            int countAt = roster.Length - 11 - peers.Count * 8 - (4 + 12 * peers.Count);
                            That(roster[countAt] == peers.Count, "成员同步回归从真实PARTY_INFO尾部读取槽位，不以连接数组下标替代");
                            for (int member = 0; member < peers.Count; member++)
                            {
                                int at = countAt + 1 + member * 8;
                                int recipient = peers.FindIndex(peer => peer.Id == U16(roster, at + 1));
                                That(recipient >= 0 && roster[at] <= 7, "PARTY_INFO中槽与Actor属于当前真实组队成员");
                                memberSlots[recipient] = roster[at];
                            }
                        }
                        bool chapel = actualDungeon is 5417 or 5423 or 5437;
                        bool traceRetreat = auditRoute && peers.Count == 2 && actualDungeon is 5419 or 5421 or 5423 or 5424 or 5427;
                        void TraceRetreat(string point, WirePacket[][] packets)
                        {
                            if (!traceRetreat) return;
                            var stages = packets.Select(rows => string.Join(',', rows
                                .Where(packet => packet is { Opcode: 3 or 9 or 24 or 31 or 34 or 35 or 46 or 72 or 115 or 261 or 1671 })
                                .Select(packet => $"{packet.Kind}:{packet.Opcode}/{packet.Body.Length}")));
                            Console.WriteLine($"evildom retreat scenario={scenario} dungeon={actualDungeon} {point} p1/p2={string.Join('|', stages)}");
                        }
                        if (auditRoute)
                            That(entered.All(rows => U32(rows.Single(packet => packet is { Kind: 0, Opcode: 28 }).Body, 0) == actualDungeon),
                                "全员NOTI28安装同一个实际副本: " + scenario + "/" + actualDungeon);
                        if ((chapelDuo || escDuo) && step == 0)
                            That(peers.Count == 2 && actualDungeon == 5423, "双人困难回归真实进入礼拜堂5423，不能被实验室替换");
                        That(actualDungeon == stageDungeon || stage < 4 && actualDungeon == catalog.HiddenDungeons.Single(row => row.Mode == mode).Id,
                            "28按冻结路线进入本模式真实副本，面板仍保留五图");
                        var visited = new HashSet<DungeonPoint>();
                        byte[]? completed = null;
                        byte[]? lastDeath = null;
                        int rewardNotices = 0;
                        for (int room = 0; room < 64 && completed is null; room++)
                        {
                            if (room > 0 || step > 0)
                                foreach (var peer in peers)
                                {
                                    if (loadingTimeoutProbe && individualParty && room > 0 && ReferenceEquals(peer, peers[^1]))
                                    {
                                        var deadline = clock.GetUtcNow().AddMilliseconds(source.PartyLoadingTimeoutMilliseconds);
                                        await clock.WaitForOneShotTimerAsync(deadline);
                                        PartyDungeonTcpTests.NoLoadingRelease(All().SelectMany(rows => rows));
                                        int beforeTimeout = PartyDungeonTcpTests.TimeoutCount(fixture);
                                        clock.Advance(deadline - clock.GetUtcNow());
                                        await PartyDungeonTcpTests.CheckTimedOutLoadingAsync(fixture, peers[0], memberSlots[0], beforeTimeout);
                                        return;
                                    }
                                    peer.Send(37, new byte[8]);
                                    var loadedRoom = All(peer);
                                    if (room > 0 && ReferenceEquals(peer, peers[^1]))
                                        for (int recipient = 0; recipient < peers.Count; recipient++)
                                        {
                                            var rows = loadedRoom[recipient];
                                            var updates = rows.Where(p => p is { Kind: 0, Opcode: 29 }).ToArray();
                                            That(updates.Length == (individualParty ? peers.Count - 1 : 0),
                                                "仅独立移动多人过房在全员加载屏障释放后补齐队友，不改变普通/单人副本");
                                            var slots = memberSlots.Where(slot => slot != memberSlots[recipient]).Order().ToArray();
                                            for (int index = 0; index < updates.Length; index++)
                                                That(updates[index].Body is { Length: 16 } body && body[0] == map[0] && body[1] == map[1] &&
                                                    body[2] == 0 && body[13] == 0 && body[14] == 0 && body[15] == slots[index] &&
                                                    U32(body, 3) == U32(map, 3) && Array.IndexOf(rows, updates[index]) >
                                                    Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 30 }),
                                                    "Loaded后按实际名册槽发送Current/Cached队友包，不重建地图演员或重复切本人画面");
                                        }
                                    else if (room > 0)
                                        That(loadedRoom.All(rows => !rows.Any(p => p is { Kind: 0, Opcode: 29 or 30 })),
                                            "最后一人37前不发送队友过房或提前释放屏障");
                                }
                            // 本回归推进战斗时钟，先完成房间加载，避免跨过独立的加载期限。
                            if (stage == 4 && room == 0) clock.Advance(TimeSpan.FromMilliseconds(256780));
                            var point = new DungeonPoint(map[0], map[1]);
                            visited.Add(point);
                            foreach (int offset in Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                                .Where(i => map[i + 13] != 9 && map[i + 14] == 0).OrderBy(i => map[i + 13] == 3))
                            {
                                lastDeath = FormalDungeonTcpTests.Death(U16(map, offset + 6), leader.Id, map[offset + 12]);
                                leader.Send(39, lastDeath);
                                var killed = All();
                                foreach (var rows in killed)
                                {
                                    var announcements = rows.Where(packet => packet is { Kind: 0, Opcode: 502 }).ToArray();
                                    That(announcements.Length == (rows.Any(packet => packet is { Kind: 0, Opcode: 1673 }) ? 1 : 0),
                                        "魔界战役仅终局持久发奖时向原成员公告一次，小图不公告");
                                    foreach (var announcement in announcements)
                                        RaidClearAnnouncementTests.CheckChat(announcement.Body, "魔界大战");
                                }
                                if (killed.Any(rows => rows.Any(packet => packet.Opcode == 1673)))
                                {
                                    rewardNotices++;
                                    That(stage == 4 && killed.All(rows => rows.Count(packet => packet is { Kind: 0, Opcode: 1673 }) == 1),
                                        "仅王座真实完成后向每位成员发布一次1673");
                                    That(killed.All(rows => rows.Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body[0] == 3 &&
                                        Array.FindIndex(rows, packet => packet is { Kind: 0, Opcode: 1671 }) <
                                        Array.FindIndex(rows, packet => packet is { Kind: 0, Opcode: 1673 })),
                                        "三模式全员先收到1671成功态3，再收到1673，沿原窗口收尾而不改变奖励包序");
                                    var teamRewards = peers.Select(peer =>
                                    {
                                        string json = (string)fixture.Query("SELECT reward_json FROM character_evildom_war_rewards WHERE character_id=$p0 AND delivered=1 ORDER BY created_at DESC LIMIT 1", peer.Id)[0][0];
                                        var saved = JsonSerializer.Deserialize<EvildomWarRewardSnapshot>(json)!;
                                        string paymentJson = (string)fixture.Query("SELECT payment_json FROM character_evildom_war_seats WHERE character_id=$p0 AND battle_id=$p1",
                                            peer.Id, saved.Completion.BattleId.ToString("N"))[0][0];
                                        var payment = JsonSerializer.Deserialize<EvildomWarPayment>(paymentJson)!;
                                        return (Peer: peer, Slot: payment.Slot, Saved: saved);
                                    }).OrderBy(row => row.Slot).ToArray();
                                    That(teamRewards.Select(row => row.Slot).Distinct().Count() == peers.Count,
                                        "奖励外层槽位来自实际付费席位，重连后仍唯一且不借用peers索引");
                                    byte[] expected = Build(writer =>
                                    {
                                        writer.Write(256780u); writer.Write((byte)teamRewards.Length);
                                        foreach (var member in teamRewards)
                                        {
                                            writer.Write(member.Slot); writer.Write((byte)member.Saved.Reward.Items.Length);
                                            foreach (var row in member.Saved.Reward.Items)
                                            {
                                                writer.Write(row.Group); writer.Write(row.ItemId); writer.Write((uint)row.Count);
                                            }
                                        }
                                    });
                                    foreach (var member in teamRewards)
                                    {
                                        var peer = member.Peer;
                                        var peerPackets = killed[peers.IndexOf(peer)];
                                        That(fixture.Query("SELECT count(*) FROM character_evildom_war_rewards WHERE character_id=$p0", peer.Id)
                                                is [[long rewardCount]] && rewardCount == entries &&
                                            fixture.Query("SELECT count(*) FROM mailbox_messages WHERE recipient_id=$p0 AND delivery_key LIKE 'evildom-war%'", peer.Id) is [[0L]] &&
                                            peerPackets.Any(packet => packet is { Kind: 0, Opcode: 14 }),
                                            "显示奖励之前每人独立回执已提交，翻牌奖励直接入包并下发14背包增量");
                                        var saved = member.Saved;
                                        That(saved.Completion.ElapsedMilliseconds == 256780 &&
                                            saved.Completion.Created == battleStartedAt.AddMilliseconds(256780),
                                            "三模式真实结算冻结同一开战起点与非整数秒用时，逐成员奖励快照均保留毫秒");
                                        That(saved.Rule == EvildomWarRewardPolicy.Rule &&
                                            saved.Reward.Items.All(row => row.Group != 2) &&
                                            saved.Reward.Items.Where(row => row.Group == 0 && resources.ItemResources.Items.Get(row.ItemId).Kind == ItemKind.Talisman).All(row => row.Count == 1) &&
                                            (laboratoryCleared ? saved.Reward.Items.Where(row => row.Group == 1)
                                                .SequenceEqual([new EvildomWarRewardItem(1, 10310786, mode == 1 ? 15 : 9)]) :
                                                saved.Reward.Items.All(row => row.Group != 1)),
                                            "王座结算按是否通关实验室合并第1组符文原石（普通/引导9，困难15），不含第2组且护石逐格独立");
                                        That(peerPackets.Single(packet => packet.Opcode == 1673).Body.SequenceEqual(expected),
                                            "全员1673逐字节等于同一完整团队表，每槽每卡种物品数量均来自对应成员已提交奖励");
                                        var bagItems = ReadRewardBag(peer.Id);
                                        if (beforeReward is null)
                                        {
                                            foreach (var expectedCore in saved.Items.Select(item => item.Core))
                                                That(bagItems.Contains(expectedCore),
                                                    "直接入包持久化全部完整核心含护石孔色与符文原石，与冻结奖励逐件一致");
                                        }
                                        else
                                        {
                                            // 重复战役的原石可以叠入旧堆，按完整核心（叠堆数除外）比较本场真实增量。
                                            static ItemCore CoreKey(ItemCore core) => core.IsStackable ? core with { Value = 1 } : core;
                                            static int Units(ItemCore core) => core.IsStackable ? core.Count : 1;
                                            foreach (var grant in saved.Items.Select(item => item.Core).GroupBy(CoreKey))
                                                That(bagItems.Where(core => CoreKey(core) == grant.Key).Sum(Units) -
                                                    beforeReward[peer.Id].Where(core => CoreKey(core) == grant.Key).Sum(Units) == grant.Sum(Units),
                                                    "连续战役背包增量等于本场奖励，叠堆不漏发，独立护石保留原核心");
                                        }
                                    }
                                }
                                That(killed.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 38 })), "魔界正式怪物死亡逐成员提交后才广播");
                                foreach (var rows in killed)
                                {
                                    var deathBody = rows.Last(packet => packet is { Kind: 0, Opcode: 38 }).Body;
                                    ushort dropCount = U16(deathBody, 2);
                                    if (stage == 4 && map[offset + 13] == 3)
                                    {
                                        That(BinaryPrimitives.ReadInt32LittleEndian(deathBody.AsSpan(10)) == 490014022 &&
                                            BinaryPrimitives.ReadInt32LittleEndian(deathBody.AsSpan(14)) == 1 &&
                                            mode switch
                                            {
                                                2 => dropCount is 13 or 14,
                                                0 => dropCount == 22,
                                                1 => dropCount is 23 or 26 or 27,
                                                _ => false
                                            },
                                            "螺旋王座领主夏勒·弗兹按模式掉落不稳定的护石碎片与随机符文/耀眼的符文原石");
                                    }
                                    else
                                    {
                                        That(dropCount == 0, "魔界大战除螺旋王座领主外其他任何领主、精英与小怪均无地面掉落");
                                    }
                                }
                                var changed = killed.Select(rows => rows.LastOrDefault(packet => packet is { Kind: 0, Opcode: 1671 })?.Body).ToArray();
                                if (changed[0] is not null)
                                {
                                    completed = changed[0]!;
                                    TraceRetreat("clear", killed);
                                    bool sealsCleared = stageOrder.Take(step + 1).Count(index => index < 4 && info[15 + index * 7] < 2) == 2;
                                    That(changed.All(body => body is not null && body.AsSpan().SequenceEqual(completed)) &&
                                        completed[0] == (stage == 4 ? 3 : 2) && completed[1] == mode && U32(completed, 6) == 5 &&
                                        U32(completed, 2) == (uint)(catalog.LimitTime - (stage == 4 ? 257 : 0)) &&
                                        completed[16 + stage * 7] == 2 && completed[44] == (stage == 4 ? 2 : sealsCleared ? 0 : 3),
                                        "前置小图保留战役state2，王座完成才用3；全队保留真实非零剩余秒数、五图与结界状态");
                                }
                            }
                            if ((chapel || actualDungeon != stageDungeon) && point == new DungeonPoint(stageEntry[8], stageEntry[9]))
                            {
                                That(completed is null && maze.ClearConditions is [{ Type: "destroy object", Count: 1 }],
                                    "礼拜堂和隐藏图杀怪不冒充物件终末");
                                byte[] passive = new byte[52];
                                var target = checked((uint)maze.ClearConditions.Single().TargetId);
                                BinaryPrimitives.WriteUInt32LittleEndian(passive, target);
                                BinaryPrimitives.WriteUInt16LittleEndian(passive.AsSpan(4), ushort.MaxValue);
                                passive[37] = 1; BinaryPrimitives.WriteUInt32LittleEndian(passive.AsSpan(42), 1);
                                FormalDungeonTcpTests.SealDeath(passive);
                                const string checkpointSql = "SELECT revision,checkpoint_json FROM evildom_war_battles WHERE battle_id=" +
                                    "(SELECT battle_id FROM character_evildom_war_seats WHERE character_id=$p0)";
                                if (chapel)
                                {
                                    string checkpoint = fixture.Snapshot(checkpointSql, leader.Id);
                                    leader.Send(46, DungeonSettlementProtocolTests.Report(peers.Select(member => (member.Id, (byte)99)).ToArray()));
                                    That(All().All(rows => !rows.Any(packet => packet is { Kind: 0, Opcode: 31 or 34 or 35 })) &&
                                        fixture.Snapshot(checkpointSql, leader.Id) == checkpoint,
                                        "礼拜堂Boss已死、物件未确认时结算请求不生效");
                                    if (chapelDuo)
                                    {
                                        var wrong = (byte[])passive.Clone();
                                        BinaryPrimitives.WriteUInt32LittleEndian(wrong, 109049759);
                                        FormalDungeonTcpTests.SealDeath(wrong);
                                        leader.Send(39, wrong);
                                        That(All().All(rows => !rows.Any(packet => packet is { Kind: 0, Opcode: 31 or 1671 })) &&
                                            fixture.Snapshot(checkpointSql, leader.Id) == checkpoint,
                                            "礼拜堂不能用实验室的终末模板换取清图");
                                    }
                                }
                                leader.Send(39, passive);
                                var cleared = All();
                                TraceRetreat("clear", cleared);
                                completed = cleared[0].Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body;
                                laboratoryCleared |= actualDungeon != stageDungeon;
                                That(cleared.All(rows => rows.Count(packet => packet is { Kind: 0, Opcode: 1671 }) == 1 &&
                                        !rows.Any(packet => packet.Opcode is 99 or 1673)) && completed[16 + stage * 7] == 2 &&
                                    peers.All(peer => fixture.Query("SELECT count(*) FROM mailbox_messages WHERE recipient_id=$p0 AND delivery_key LIKE 'evildom-war%'", peer.Id) is [[0L]]),
                                    "真实物件持久通关推进本阶段，前置图不发实验室邮件或王座奖");
                                if (chapel)
                                    That(cleared.All(rows => rows.Count(packet => packet is { Kind: 0, Opcode: 31 }) == 1 &&
                                        Array.FindIndex(rows, packet => packet is { Kind: 0, Opcode: 31 }) <
                                        Array.FindIndex(rows, packet => packet is { Kind: 0, Opcode: 1671 })),
                                        "礼拜堂确认实际终末物件后全队各收到一次31，再收到已推进战况");
                                string hiddenAssets = fixture.Snapshot("SELECT * FROM mailbox_messages ORDER BY mail_id");
                                string afterClear = fixture.Snapshot(checkpointSql, leader.Id);
                                leader.Send(39, passive);
                                That(All().All(rows => (chapel ? rows.Count(packet => packet.Opcode == 1671) <= 1 :
                                        rows.Count(packet => packet.Opcode == 1671) == 1) && !rows.Any(packet => packet.Opcode is 31 or 34 or 1673)) &&
                                    fixture.Snapshot(checkpointSql, leader.Id) == afterClear &&
                                    fixture.Snapshot("SELECT * FROM mailbox_messages ORDER BY mail_id") == hiddenAssets,
                                    "重复终末物件不重发清图、结算或奖励，也不改变持久战况");
                            }
                            if (completed is not null) break;
                            var next = maze.StaticTopology.Links!.SelectMany(link => new[] { (link.First, link.Second), (link.Second, link.First) })
                                .Where(edge => edge.Item1 == point).Select(edge => edge.Item2).OrderBy(p => visited.Contains(p)).First();
                            byte[] move = new byte[100]; move[0] = checked((byte)next.X); move[1] = checked((byte)next.Y);
                            leader.Send(45, move);
                            var moved = All();
                            That(moved.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 29 })), "魔界清房后沿真实迷宫连接全队过房");
                            map = moved[0].Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
                            for (int member = 0; member < peers.Count; member++)
                            {
                                var self = moved[member].Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
                                That(self[^1] == (individualParty ? memberSlots[member] : 255) && self.AsSpan(0, self.Length - 1)
                                    .SequenceEqual(map.AsSpan(0, map.Length - 1)) &&
                                    Array.FindIndex(moved[member], packet => packet is { Kind: 1, Opcode: 45 }) <
                                    Array.FindIndex(moved[member], packet => packet is { Kind: 0, Opcode: 29 }),
                                    "Move只发一条原地图payload；独立移动使用本人槽，普通/单人仍FF且ACK45在前");
                            }
                        }
                        That(completed is not null, "真实魔界Run必须在有界路线内产生通关事实");
                        if (scenario == "hard-solo" && stage == 4)
                        {
                            var checkpoint = JsonSerializer.Deserialize<EvildomWarCheckpoint>((string)fixture.Query(
                                "SELECT checkpoint_json FROM evildom_war_battles WHERE battle_id=(SELECT battle_id FROM character_evildom_war_seats WHERE character_id=$p0)", leader.Id)[0][0])!;
                            checkpoint.Validate();
                            That(checkpoint.View.Completed && checkpoint.View.Dungeons.Count(row => row.Kind == 0 && row.State == 0) == 2 &&
                                Enumerable.Range(0, 4).Where(index => info[15 + index * 7] >= 2).All(index => completed![16 + index * 7] == 0),
                                "困难单人真实双结界后直达王座，跳过剑盾仍持久完成并获得奖励");
                        }
                        That(rewardNotices == (stage == 4 ? 1 : 0), "王座必发且仅发一次1673，前置图不发");
                        foreach (var peer in peers)
                            That(fixture.Query("SELECT count(*) FROM character_evildom_war_rewards WHERE character_id=$p0", peer.Id)
                                is [[long rewards]] && rewards == completedBattles + (stage == 4 ? 1 : 0), "前置图不发整场奖励，王座完成必须发奖");
                        if (lastDeath is not null)
                        {
                            string clearedAssets = fixture.Snapshot();
                            string clearedRewards = fixture.Snapshot("SELECT reward_json,mail_ids,delivered FROM character_evildom_war_rewards ORDER BY character_id");
                            string clearedMails = fixture.Snapshot("SELECT * FROM mailbox_messages ORDER BY mail_id");
                            leader.Send(39, lastDeath);
                            That(All().All(rows => !rows.Any(packet => packet.Opcode is 1673 or 502) &&
                                (stage == 4 ? rows.Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body.SequenceEqual(completed!) :
                                    actualDungeon != stageDungeon || !rows.Any(packet => packet.Opcode == 1671))) && fixture.Snapshot() == clearedAssets &&
                                fixture.Snapshot("SELECT reward_json,mail_ids,delivered FROM character_evildom_war_rewards ORDER BY character_id") == clearedRewards &&
                                fixture.Snapshot("SELECT * FROM mailbox_messages ORDER BY mail_id") == clearedMails,
                                "重复王座末怪重同步同一成功态3及真实剩余时间，不重复弹奖或写入资产");
                        }
                        foreach (var peer in peers)
                        {
                            peer.Send(46, DungeonSettlementProtocolTests.Report(peers.Select(member => (member.Id, (byte)99)).ToArray()));
                            var settlement = All(peer);
                            TraceRetreat(peer == leader ? "settled-p1" : "settled-p2", settlement);
                            That(settlement[peers.IndexOf(peer)].Count(packet => packet is { Kind: 0, Opcode: 34 }) == 1,
                                "战役各角色仅收到自己的单次结算: " + scenario + "/" + actualDungeon);
                            // 原著小图没有普通白图翻牌；发35会让客户端开翻牌层，撤退与再选图都被结算阶段挡住。
                            That(settlement.All(rows => rows.All(packet => packet is not { Kind: 0, Opcode: 35 })), "魔界战役不发普通白图通关翻牌35");
                            if (traceRetreat && peer == leader)
                            {
                                leader.Send(72, [2, 2]);
                                var focus = All();
                                TraceRetreat("focus-p1", focus);
                                That(focus[0].Any(packet => packet is { Kind: 1, Opcode: 72, Body: [1, 2, 2] }) &&
                                    focus[1].All(packet => packet is not { Kind: 1, Opcode: 72 }), "仅已结算的队长收到自己的焦点确认");
                                leader.Send(72, [1, 2]);
                                var waiting = All();
                                TraceRetreat("return-before-p2-settled", waiting);
                                That(waiting.All(rows => rows.All(packet => packet.Opcode is not (72 or 24))),
                                    "队员尚未提交结算时不能成功撤回全队，原Run仍能接收队员结算与后续重试");
                            }
                        }
                        if (escDuo)
                        {
                            var remaining = peers[1];
                            const string seatSql = "SELECT battle_id FROM character_evildom_war_seats WHERE character_id=$p0";
                            var original = fixture.Query(seatSql, remaining.Id).Single()[0];
                            leader.Send(42);
                            var left = All();
                            That(left[0].Any(packet => packet is { Kind: 1, Opcode: 42, Body: [1] }) &&
                                left[0].Any(packet => packet is { Kind: 0, Opcode: 24 }) &&
                                left[1].Any(packet => packet is { Kind: 0, Opcode: 9 }) &&
                                left[1].All(packet => packet.Opcode is not (42 or 24)),
                                "双人困难结算后，Esc确认对应的空42只带请求者回城，仍在场的队员收到队伍状态");
                            remaining.Send(42);
                            var back = All(remaining)[1];
                            That(back.Any(packet => packet is { Kind: 1, Opcode: 42, Body: [1] }) &&
                                back.Any(packet => packet is { Kind: 0, Opcode: 24 }) &&
                                Equals(fixture.Query(seatSql, remaining.Id).Single()[0], original),
                                "未断线的剩余队员可自行返城，并保留原战役身份");
                            uint next = U32(info, 10 + stageOrder[step + 1] * 7);
                            remaining.Send(15, BitConverter.GetBytes(next));
                            var opened = All(remaining)[1];
                            That(opened.Any(packet => packet is { Kind: 0, Opcode: 27 }), "剩余队员可继续同一场的下一图");
                            BinaryPrimitives.WriteUInt32LittleEndian(selection, next);
                            remaining.Send(16, selection);
                            var resumed = All(remaining)[1];
                            That(resumed.Any(packet => packet is { Kind: 0, Opcode: 28 } && U32(packet.Body, 0) == next) &&
                                resumed.Any(packet => packet is { Kind: 0, Opcode: 29 }) && HasBattleCharge(remaining),
                                "原战役下一图真实入场且不额外收费");
                            Console.WriteLine("PASS evildom two-player ESC native CMD42 after 5423; remaining peer returned and entered next map");
                            break;
                        }
                        if (traceRetreat)
                        {
                            peers[1].Send(72, [1, 2]);
                            var follower = All(peers[1]);
                            TraceRetreat("follower-return", follower);
                            That(follower.All(rows => rows.All(packet => packet.Opcode is not (72 or 24))), "非队长提交不能撤回全队");
                        }
                        leader.Send(72, [1, 2]);
                        var returned = All();
                        TraceRetreat("leader-return", returned);
                        That(returned.All(rows => rows.Any(p => p is { Kind: 0, Opcode: 9 } && p.Body[9] == 2 &&
                            PanelKind(p.Body, peers.Count, 5) && U16(p.Body, p.Body.Length - 12) == entries * 30)),
                            "魔界回城重发action2且疲劳与已付战役一致");
                        That(returned.All(rows => rows.Any(packet => packet is { Kind: 1, Opcode: 72, Body: [1, 1, 2] }) &&
                            rows.Any(packet => packet is { Kind: 0, Opcode: 24 }) &&
                            Array.FindIndex(rows, packet => packet is { Kind: 1, Opcode: 72 }) <
                            Array.FindIndex(rows, packet => packet is { Kind: 0, Opcode: 24 })), "魔界全队先收到撤退确认，再返回等待区，保留原战役");
                        if (auditRoute)
                        {
                            fullRouteCoverage.Add((mode, peers.Count, actualDungeon));
                            Console.WriteLine($"PASS evildom map scenario={scenario} mode={mode} members={peers.Count} dungeon={actualDungeon}");
                        }
                        if (scenario is "normal-solo" or "hard" && stage == 0)
                        {
                            int reconnectIndex = scenario == "normal-solo" ? 0 : 2;
                            var departing = peers[reconnectIndex];
                            ushort originalId = departing.Id;
                            string account = (string)fixture.Query("SELECT account FROM characters WHERE id=$p0", originalId)[0][0];
                            var checkpoint = fixture.Snapshot("SELECT battle_id,revision,deadline,checkpoint_json FROM evildom_war_battles WHERE battle_id=(SELECT battle_id FROM character_evildom_war_seats WHERE character_id=$p0)", originalId);
                            int disconnected = fixture.Events().Count(row => row.GetProperty("Kind").GetString() == "disconnected");
                            departing.Dispose();
                            for (int wait = 0; wait < 250 && fixture.Events().Count(row => row.GetProperty("Kind").GetString() == "disconnected") <= disconnected; wait++)
                                await Task.Delay(20);
                            That(fixture.Query("SELECT state FROM character_evildom_war_seats WHERE character_id=$p0", originalId) is [[1L]],
                                "真实TCP断开将已付费席位置为300秒可认领状态");
                            var reconnect = Open(fixture, account, gamePort: endpoints[41], channelNumber: 41);
                            peers[reconnectIndex] = reconnect;
                            if (reconnectIndex == 0) leader = reconnect;
                            reconnect.Select(0, prepared: true, resumeTown: true, room: false);
                            var recovered = All(reconnect)[reconnectIndex];
                            That(reconnect.Id == originalId && recovered.Any(packet => packet is { Kind: 0, Opcode: 9 }) &&
                                recovered.Single(packet => packet is { Kind: 0, Opcode: 1671 }).Body[16] == 2 &&
                                fixture.Snapshot("SELECT battle_id,revision,deadline,checkpoint_json FROM evildom_war_battles WHERE battle_id=(SELECT battle_id FROM character_evildom_war_seats WHERE character_id=$p0)", originalId) == checkpoint &&
                                fixture.Query("SELECT state FROM character_evildom_war_seats WHERE character_id=$p0", originalId) is [[0L]],
                                "真实重新登录恢复队伍与已清图1671，原战役、版本、截止和费用均保留");
                        }
                        leader.Send(15, BitConverter.GetBytes(stageDungeon));
                        That(All()[0].Any(packet => packet is { Kind: 1, Opcode: 15 } && packet.Body[0] == 0), "已完成的图不能重新进入或重复扣费");
                        if (step + 1 == stageOrder.Length) continue;
                        uint nextDungeon = U32(info, 10 + stageOrder[step + 1] * 7);
                        leader.Send(15, BitConverter.GetBytes(nextDungeon));
                        That(All().All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 27 })), "战役下一开放图重新建立全队选图场景");
                        BinaryPrimitives.WriteUInt32LittleEndian(selection, nextDungeon);
                        leader.Send(16, selection);
                        entered = All();
                        That(entered.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 28 })), "后续结界及王座仍走正式全员入场");
                        if (chapelDuo)
                        {
                            That(entered.All(rows => rows.Single(packet => packet is { Kind: 0, Opcode: 28 }) is { Body: var body } &&
                                U32(body, 0) == nextDungeon && rows.Any(packet => packet is { Kind: 0, Opcode: 29 })),
                                "双人困难礼拜堂结算撤退后均进入同一战役的下一张真实地图");
                        }
                    }
                    if (auditRoute)
                        That(laboratoryCleared == !skipHidden, "固定抽样的本场是否实际清过隐藏实验室: " + scenario);
                    That(peers.All(HasBattleCharge), "同一战役各图只计一次疲劳、日周次数及冒险团周统计");
                    if (unlimited) completedBattles++;
                }
            }
            finally { foreach (var peer in peers) peer.Dispose(); }
        }
        That(!loadingTimeoutProbe, "超时专项必须触达真实独立移动后续房");
        if (!unlimited)
        {
            var expectedCoverage = catalog.Dungeons.Select(row => (row.Mode, row.Mode == 2 ? 1 : 2, (uint)row.Id))
                .Concat(catalog.HiddenDungeons.Select(row => (row.Mode, row.Mode == 2 ? 1 : 2, (uint)row.Id)));
            That(fullRouteCoverage.SetEquals(expectedCoverage), "三种战役的十八张实际DGN均须通关、结算及撤退，不以面板图号代替隐藏图");
        }
        if (unlimited)
            That(completedBattles == 2 && fixture.Query("SELECT count(DISTINCT battle_id) FROM character_evildom_war_rewards WHERE delivered=1") is [[2L]],
                "同一已耗尽日周额度的角色连续完成两场，产生两份已交付的独立奖励回执");
        else
        {
            GuideBindings(fixture, endpoints[41], resources, catalog);
            GuideDirectory(fixture, endpoints[41], resources, catalog);
            RoomExit(fixture, endpoints[41], resources);
        }
        Console.WriteLine($"PASS evildom war TCP {Count - before}");
    }

    static void GuideDirectory(TcpTestFixture fixture, int port, TcpTestResources resources, EvildomWarCatalog catalog)
    {
        using var leader = Participant("wardirectorylead", "WarDirLead");
        using var observer = Participant("wardirectorywatch", "WarDirWatch");
        Drain(leader); Drain(observer);
        leader.Send(12, Information(0));
        var roster = Drain(leader).Single(packet => packet is { Kind: 0, Opcode: 9 }).Body;
        ushort party = U16(roster, 4);
        Observe(0);
        leader.Send(12, Information(2));
        That(Drain(leader).Any(packet => packet is { Kind: 0, Opcode: 9 }), "切换引导仍发送本人完整名册");
        // 同屏公告也必须移除原普通队伍；仅过滤显式查询会留下旧行。
        Observe(3);
        Query(0, 2, send: true);
        foreach (ushort mode in new ushort[] { 0, 1 })
        {
            leader.Send(12, Information(mode)); Drain(leader);
            Query(1, mode);
        }

        TcpPeer Participant(string account, string name)
        {
            ushort slot;
            using (var owner = new AccountOwners().Acquire(account, () => { }))
            {
                var candidate = CharacterCreation.Prepare(name, resources.Characters.Get(0), catalog.WaitingArea,
                    catalog.WaitingArea, resources.Learning.Get);
                var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
                slot = new CharacterRepository(fixture.Database).Create(owner, candidate with
                    { Level = 95, AcceptedStoryLevel = 95, InitialLearning = learning }).Slot;
            }
            var peer = Open(fixture, account, gamePort: port, channelNumber: 41);
            peer.Select(slot, prepared: true, resumeTown: true, room: false);
            return peer;
        }
        void Observe(byte action)
        {
            for (int i = 0; i < 100; i++)
            {
                var packet = observer.Read();
                if (packet is { Kind: 0, Opcode: 9 } && packet.Body.Length >= 11 && U16(packet.Body, 2) == 9999 &&
                    U16(packet.Body, 4) == party && packet.Body[9] == action) return;
                That(packet.Kind == 0, "队伍同屏目录只包含通知");
            }
            throw new InvalidOperationException("FAIL 队伍目录公告未收敛");
        }
        void Query(ushort count, ushort mode, bool send = false)
        {
            // 1404订阅会随队伍变化主动刷新；模式切换只消费该刷新，不能再遗留一次同形查询。
            if (send)
            {
                byte[] request = new byte[58]; request[2] = 1; request[24] = 5;
                BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(15), observer.Id);
                "GuideDirectory"u8.CopyTo(request.AsSpan(26));
                observer.Send(1404, request);
            }
            for (int i = 0; i < 100; i++)
            {
                var packet = observer.Read();
                if (packet is { Kind: 0, Opcode: 9 } && U16(packet.Body, 2) != 9999)
                {
                    That(U16(packet.Body) == count && U16(packet.Body, 2) == count &&
                        (count == 0 ? packet.Body.Length == 4 : U16(packet.Body, 4) == party),
                        "魔界寻找队伍过滤引导，普通困难仍列出，页数随过滤结果计算");
                    // Directory头4B；固定14B标题的完整info块中KindArgument位于42（action0另有1B标记）。
                    if (count != 0) That(packet.Body.Length >= 44 && U16(packet.Body, 42) == mode && packet.Body[^1] == 0,
                        "目录订阅刷新对应本次切换的普通或困难模式");
                    return;
                }
                That(packet.Kind == 0, "查询等待期间只消费目录和城镇通知");
            }
            throw new InvalidOperationException("FAIL 队伍目录查询未响应");
        }
        static byte[] Information(ushort mode) => Build(writer =>
        {
            writer.Write((byte)0); writer.Write((byte)0); writer.Write(14); writer.Write("GuideDirectory"u8);
            writer.Write((byte)4); writer.Write(0u); writer.Write((byte)5); writer.Write((ushort)0); writer.Write((byte)0);
            writer.Write((byte)5); writer.Write(mode); writer.Write((byte)7);
        });
    }

    static void GuideBindings(TcpTestFixture fixture, int port, TcpTestResources resources, EvildomWarCatalog catalog)
    {
        const string account = "warguidewire";
        var repository = new CharacterRepository(fixture.Database);
        DfoServer.Game.Characters.Character[] roles;
        using (var owner = new AccountOwners().Acquire(account, () => { }))
            roles = Enumerable.Range(0, 3).Select(index =>
            {
                var candidate = CharacterCreation.Prepare("GuideWire" + index, resources.Characters.Get(0),
                    catalog.WaitingArea, catalog.WaitingArea, resources.Learning.Get);
                var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
                return repository.Create(owner, candidate with { Level = 95, AcceptedStoryLevel = 95, InitialLearning = learning });
            }).ToArray();
        foreach (int index in new[] { 0, 1, 2, 0 })
        {
            using var peer = Open(fixture, account, gamePort: port, channelNumber: 41);
            peer.Select(roles[index].Slot, prepared: true, resumeTown: true, room: false);
            Drain(peer);
            peer.Send(12, Information(2));
            var packets = Drain(peer);
            if (index == 2)
            {
                That(packets.Any(packet => packet is { Kind: 1, Opcode: 12 } && packet.Body.SequenceEqual(new byte[] { 0, 21, 0 })) &&
                    !packets.Any(packet => packet is { Kind: 0, Opcode: 9 }) &&
                    fixture.Query("SELECT count(*) FROM account_evildom_war_guides WHERE account=$p0", account) is [[2L]],
                    "真实CMD12第三角色引导失败不造名册或多占名额");
                peer.Send(12, Information(0));
                That(Drain(peer).Any(packet => packet is { Kind: 0, Opcode: 9 }), "引导名额耗尽后仍可创建普通队伍");
                peer.Send(1652, []);
                That(Drain(peer).Any(packet => packet is { Kind: 1, Opcode: 1652 } && packet.Body[0] == 1),
                    "真实普通开战不受引导账号名额限制");
            }
            else
                That(packets.Any(packet => packet is { Kind: 0, Opcode: 9 }) &&
                    fixture.Query("SELECT count(*) FROM account_evildom_war_guides WHERE account=$p0 AND character_id=$p1", account, peer.Id) is [[1L]],
                    "真实CMD12即持久绑定前两个角色，重登原绑定幂等");
        }

        static byte[] Information(ushort mode) => Build(writer =>
        {
            writer.Write((byte)0); writer.Write((byte)0); writer.Write(3); writer.Write("war"u8);
            writer.Write((byte)4); writer.Write(0u); writer.Write((byte)5); writer.Write((ushort)0); writer.Write((byte)0);
            writer.Write((byte)5); writer.Write(mode); writer.Write((byte)7);
        });
    }

    // 线上 2026-10-27 23:34–23:38（Connection 83）三次 CMD1426 全部落房间式 67/0 445,377，客户端随后自己发 CMD36 才到 67/1，
    // 且房间式落点额外发一条取角色 Return（38/54）的 1379。魔界大战频道出门一次就应落到 67/1 广场（Issue #833）。
    static void RoomExit(TcpTestFixture fixture, int port, TcpTestResources resources)
    {
        const string account = "warroomexit";
        ushort slot;
        using (var owner = new AccountOwners().Acquire(account, () => { }))
        {
            var candidate = CharacterCreation.Prepare("WarRoomExit", resources.Characters.Get(0),
                resources.Towns.Room, resources.Towns.InitialReturn, resources.Learning.Get);
            var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
            slot = new CharacterRepository(fixture.Database).Create(owner, candidate with
                { Level = 95, AcceptedStoryLevel = 95, InitialLearning = learning }).Slot;
        }
        using var peer = Open(fixture, account, gamePort: port, channelNumber: 41);
        // 38/1 不在魔界大战落点城镇 67，ClientKeepsTownSnapshot 为假，服务端按新入城重落共享房间而不是恢复快照，
        // 客户端包序等同普通选角（22/23/24/1379/124）；resumeTown:true 会让夹具按恢复顺序期待23后紧跟1379。
        peer.Select(slot, prepared: true, resumeTown: false, room: true);
        That(fixture.Query("SELECT town,area FROM characters WHERE id=$p0", peer.Id) is [[38L, 1L]],
            "夹具角色真实处在共享房间38/1");
        peer.Send(1426);
        var notices = Drain(peer);
        var area = notices.Single(packet => packet is { Kind: 0, Opcode: 23 }).Body;
        That(area.Length == 10 && U16(area) == peer.Id && area[2] == 67 && area[3] == 1 &&
            U16(area, 4) == 656 && U16(area, 6) == 154 && area[8] == 0 && area[9] is 1 or 3 &&
            notices.Any(packet => packet is { Kind: 0, Opcode: 24 }),
            $"魔界大战房间出门一次直接落67/1广场656,154，不需要第二次门: {area[2]}/{area[3]} {U16(area,4)},{U16(area,6)}");
        That(notices.All(packet => !(packet is { Kind: 0, Opcode: 1379 })),
            "广场不是房间式区域，出门后不再发返回城镇取角色Return的1379");
        That(fixture.Query("SELECT town,area,x,y FROM characters WHERE id=$p0", peer.Id) is [[67L, 1L, 656L, 154L]],
            "落点已作为角色位置提交");
        string before = fixture.Snapshot("SELECT * FROM characters WHERE id=$p0", peer.Id);
        byte[] door = Build(writer =>
        {
            writer.Write((byte)67); writer.Write((byte)2); writer.Write((ushort)40); writer.Write((ushort)249);
            writer.Write((byte)5); writer.Write((ushort)67); writer.Write((ushort)1); writer.Write(0u); writer.Write((byte)0);
        });
        peer.Send(36, door);
        peer.Expect(1, 36, [0, 1, 0, 67, 2]); peer.Expect(0, 1709); peer.Barrier();
        That(fixture.Snapshot("SELECT * FROM characters WHERE id=$p0", peer.Id) == before,
            "未组队右门返回失败及提示，不发送23/24、不写角色位置和revision");
        peer.Send(12, Build(writer =>
        {
            writer.Write((byte)0); writer.Write((byte)0); writer.Write(3); writer.Write("war"u8);
            writer.Write((byte)4); writer.Write(0u); writer.Write((byte)5); writer.Write((ushort)0); writer.Write((byte)0);
            writer.Write((byte)5); writer.Write((ushort)0); writer.Write((byte)7);
        })); Drain(peer);
        peer.Send(36, door);
        var entered = Drain(peer);
        That(entered.Any(packet => packet is { Kind: 0, Opcode: 23 } && packet.Body[2] == 67 && packet.Body[3] == 2) &&
            entered.Any(packet => packet is { Kind: 0, Opcode: 24 }) &&
            fixture.Query("SELECT town,area FROM characters WHERE id=$p0", peer.Id) is [[67L, 2L]],
            "真实创建魔界大战队伍后右门可进入等待区");
    }
}
