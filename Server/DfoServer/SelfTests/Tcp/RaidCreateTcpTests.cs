using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

// C2S664 CREATE_RAID：魔界大战频道 41（type 0x36，客户端按 01DC69B0 落到团本类型 6，raid.lst 没有 6）不按团本建队，
// ACK664 一律失败 0x13；1361 查类型 6 无记录回失败；667 类型 6 静默不处理；666 无记录仍回失败。
// 魔界大战开战走 67/2 芮兹的 C2S 1652 START_EVILDOM_WAR；无队伍须明确失败，合法开战由专属TCP组覆盖。
// 普雷频道42请求类型3时建立一人攻坚名册，不创建普通Party；590/591后回复664成功key。
// 类型与频道不符回失败；LEAVE_RAID(665) 删队回 01 00，再退无回包；RAID_ENTRY_COST_INFO(658) 回 01。
// 本组角色缺少普雷前置与门票，666始终拒绝；合法开战由prey-team系列覆盖。667队长拒绝，无队登记成功、重复回0x12。
// MODIFY_RAID_INFO(670) 队长同类型改名：NOTI 0x24F op2 后 ACK 01，类型不符/无队回 0x13。全程不写库。
internal static class RaidCreateTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        // 本次改动请求归属：复用原聚合/跨频道/旧owner/期限规则，避免为非零字段放宽身份。
        RaidMemberTests.RunCore();
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "raid-create"), resources: resources);
        await fixture.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        using (var peer = Open(fixture, "raidevildom", gamePort: endpoints[41], channelNumber: 41))
        {
            // 魔界大战不是团本：建队走 67/1 伊奇的 SET_PARTY_INFO(kind=5)，raid.lst 没有类型 6，
            // 攻坚队页签发来的 CREATE_RAID 一律拒绝；开战是 67/2 芮兹的 C2S 1652。
            peer.Create("Raid41");
            peer.Select();
            string saved = fixture.Snapshot();
            peer.Send(664, Convert.FromHexString("060300000031323300000007"));
            peer.Expect(1, 664, [0, 0x13, 0]);
            // 类型 6 没有记录可查：1361 回失败体 00 + 错误 21 + mode + key。
            peer.Send(1361, Build(writer => { writer.Write((byte)1); writer.Write(0u); }));
            var info = peer.Expect(1, 1361).Body;
            That(info.Length == 8 && info[0] == 0 && U16(info, 1) == 21 && info[3] == 1 && U32(info, 4) == 0,
                "evildom 1361 类型 6 无记录：00 + 21 + mode + key");
            // 类型 6 的候战登记没有目录定义，静默不处理。
            peer.Send(667, [0, 6]);
            peer.Barrier();
            // 没有攻坚队记录，START_RAID 仍然明确拒绝。
            peer.Send(666, []);
            peer.Expect(1, 666, [0, 0x13, 0]);
            // 此角色没有队伍，芮兹开战与重复请求都必须拒绝，不能伪造成功。
            for (int attempt = 0; attempt < 2; attempt++)
            {
                peer.Send(1652, []);
                peer.Expect(1, 1652, [0, 0, 0]);
                peer.Expect(0, 1709, Network.Builders.ServerNoticePackets.Build("魔界大战", "请由队长发起挑战。"));
            }
            peer.Barrier();
            That(fixture.Snapshot() == saved, "evildom 664/1361/667/666 与无队1652拒绝均不写库");
        }
        using (var peer = Open(fixture, "raidprey", gamePort: endpoints[42], channelNumber: 42))
        {
            peer.Create("Raid42");
            var selected = peer.Select();
            Bytes(peer.RaidSearchSnapshot, new byte[12], "普雷选角主动返回一次空756");
            ushort id = U16(selected.First(packet => packet.Kind == 1 && packet.Opcode == 4).Body, 9);
            using var guest = Open(fixture, "raidpreyguest", gamePort: endpoints[42], channelNumber: 42);
            guest.Create("Raid42Guest"); guest.Select();
            static void RejectPeer(TcpPeer sender, ushort target, byte code)
            {
                sender.Send(10, AntonRaidTcpTests.Peer(target, 63, true));
                Bytes(AntonRaidTcpTests.Until(sender, 1, 10).Body, [0, code, 0, 10], $"攻坚邀请/申请失败码 {code}");
            }
            AntonRaidTcpTests.Drain(peer); AntonRaidTcpTests.Drain(guest);
            RejectPeer(peer, ushort.MaxValue, 3);
            RejectPeer(guest, guest.Id, 19);
            peer.Send(664, Convert.FromHexString("070300000031323300000007"));
            peer.Expect(1, 664, [0, 19, 0]);
            peer.Send(664, Convert.FromHexString("000300000031323300000007"));
            peer.Expect(1, 664, [0, 0x13, 0]);
            peer.Send(664, Convert.FromHexString("030300000031323300000007"));
            var list = peer.Expect(0, 590).Body;
            uint key = U32(list, 4);
            That(U32(list) == 1 && (key >> 16 & 0xFF) == 42 && (key & 0xFFFF) == 1 && U32(list, 8) == 3 &&
                list.AsSpan(12, 3).SequenceEqual("123"u8) && list[15] == 3 && U16(list, 31) == id && list[^1] == 0,
                "0x24E：key 频道 42/low16 1、标题 123、+0x24 类型 3、队长角色号、尾 0");
            var open = peer.Expect(0, 591).Body;
            That(U32(open) == key && U32(open, 4) == 3 && open[8] == 1 && U16(open, 9) == id && U32(open, 12) == (uint)NameWidth("Raid42"),
                "0x24F op3 M=1：队长成员块（角色号 + 名字）");
            int initialName = checked((int)U32(open, 12));
            That(open.Length == 62 + initialName + 8 * U32(open, 49 + initialName) && open[18 + initialName] == 1 && open[42 + initialName] == 11,
                "建团首份完整591直接携带创建者第1队第1格，无需先发送669");
            var ack = peer.Expect(1, 664).Body;
            That(ack.Length == 5 && ack[0] == 1 && U32(ack, 1) == key, "ACK664 成功 = 01 + 同一 key");
            var search = new byte[17];
            search[8] = 1; search[9] = 7;
            peer.Send(833, search);
            var found = AntonRaidTcpTests.Until(peer, 0, 756).Body;
            That(U32(found) == 1 && U32(found, 8) == 1 && U32(found, 12) == key && found[23] == 3 &&
                found[24] == 0 && U16(found, 39) == id && found[39 + 33 + initialName] == 11,
                "普雷664类型3建团后833类型7返回实际招募团、队长与普雷位置");
            using var outsider = Open(fixture, "raidchatother", gamePort: endpoints[42], channelNumber: 42);
            outsider.Create("Raid42Other"); outsider.Select();
            Bytes(outsider.RaidSearchSnapshot, found, "新进频道的自动快照与主动搜索一致");
            string saved = fixture.Snapshot();
            byte server = checked((byte)(key >> 24));
            void CheckPeer(TcpPeer requester, TcpPeer target, uint expectedKey, ushort leader, byte members)
            {
                // 03996130→01DC6A70实收是channel/character/server，与821的顺序不同。
                requester.Send(891, [42, (byte)target.Id, (byte)(target.Id >> 8), server]);
                Bytes(AntonRaidTcpTests.Until(requester, 1, 891).Body,
                    Build(w => { w.Write((byte)1); w.Write(expectedKey); w.Write(leader); w.Write(members); w.Write(new byte[3]); }),
                    "普雷原生菜单查询准确返回对方当前团或未入团，保持真实服频道身份");
            }
            CheckPeer(peer, guest, 0, 0, 0);
            // 普雷现场CMD10的连接数据63，原生接受CMD11为0；该字段不是请求ID回显。
            peer.Send(10, Build(w => { w.Write(guest.Id); w.Write((byte)10); w.Write(63u);
                w.Write((ushort)4584); w.Write(0u); }));
            Bytes(AntonRaidTcpTests.Until(peer, 1, 10).Body, [1], "现场非零数据的普雷邀请已登记");
            That(U32(AntonRaidTcpTests.Until(guest, 0, 7).Body, 3) == 63, "邀请通知保留发起方数据63");
            guest.Send(11, Build(w => { w.Write(peer.Id); w.Write((byte)10); w.Write(0u); }));
            Bytes(AntonRaidTcpTests.Until(guest, 1, 11).Body,
                Build(w => { w.Write((byte)1); w.Write(peer.Id); w.Write((byte)10); }),
                "普雷接受连接数据0可匹配原63邀请，不误报对方退出游戏");
            That(U32(AntonRaidTcpTests.Until(peer, 0, 8).Body, 3) == 0, "接受通知携带回应方数据0");
            CheckPeer(peer, guest, key, id, 2);
            peer.Send(669, Build(w => { w.Write(2u); w.Write((uint)guest.Id); w.Write(21u); }));
            Bytes(AntonRaidTcpTests.Until(peer, 1, 669).Body, [1], "将团员编入第二分队");
            AntonRaidTcpTests.Drain(peer); AntonRaidTcpTests.Drain(guest);
            {
                static void WriteText(BinaryWriter writer, string value)
                {
                    var bytes = DfoServer.Game.Characters.CharacterName.Encoding.GetBytes(value);
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                }
                outsider.Send(664, Convert.FromHexString("030300000031323300000007"));
                That(AntonRaidTcpTests.Until(outsider, 1, 664).Body[0] == 1, "旁观角色拥有独立攻坚团");
                RejectPeer(peer, outsider.Id, 18);
                RejectPeer(outsider, id, 18);
                AntonRaidTcpTests.Drain(peer); AntonRaidTcpTests.Drain(guest); AntonRaidTcpTests.Drain(outsider);
                foreach (byte type in new byte[] { 55, 56 })
                {
                    peer.Send(17, Build(w => { w.Write(type); w.Write((ushort)0); w.Write(0u); WriteText(w, "跨分队"); }));
                    byte[] body = Build(w => { w.Write(type); w.Write(id); w.Write((byte)2); WriteText(w, "跨分队"); WriteText(w, "Raid42"); });
                    Bytes(AntonRaidTcpTests.Until(peer, 0, 12).Body, body, "攻坚聊天向本人保留原生显示类型");
                    Bytes(AntonRaidTcpTests.Until(guest, 0, 12).Body, body, "攻坚聊天到达第二分队");
                    outsider.NoFrame(100, "不同攻坚团不收聊天", (0, 12));
                }
            }
            guest.Send(665, Build(w => w.Write(guest.Id)));
            Bytes(AntonRaidTcpTests.Until(guest, 1, 665).Body, [1, 0], "现场向量后正常退出原攻坚队");
            AntonRaidTcpTests.Drain(peer); AntonRaidTcpTests.Drain(guest);
            CheckPeer(guest, peer, key, id, 1);
            peer.Send(891, [server, (byte)guest.Id, (byte)(guest.Id >> 8), 42]);
            That(AntonRaidTcpTests.Until(peer, 1, 891).Body is [0, ..], "倒置的服频道不能被宽松兼容成合法目标");
            CheckPeer(peer, guest, 0, 0, 0);
            peer.Send(666);
            var unavailable = AntonTcpProbe.Barrier(peer, "raid-create prey prerequisites missing");
            Bytes(unavailable.Single(packet => packet is { Kind: 1, Opcode: 666 }).Body, [0, 0x13, 0],
                "创建者已有默认标记时，缺少普雷前置和门票仍明确拒绝666");
            That(unavailable.All(packet => packet.Opcode is not (9 or 587 or 594 or 1595)) && fixture.Snapshot() == saved &&
                fixture.Query("SELECT count(*) FROM character_raid_runs WHERE raid_type=3") is [[0L]],
                "前置和门票拒绝保留资产和角色，不创建生命周期或普通Party");
            peer.Send(658, [1]);
            peer.Expect(0, 598, Build(writer =>
            { writer.Write(1); writer.Write(id); writer.Write((byte)0); writer.Write((short)0); }));
            peer.Expect(1, 658, [1]);
            peer.Send(669, Build(writer => { writer.Write(2u); writer.Write((uint)id); writer.Write(11u); }));
            var assigned = AntonTcpProbe.Barrier(peer, "raid-create prey marker");
            Bytes(assigned.Single(packet => packet is { Kind: 1, Opcode: 669 }).Body, [1],
                "普雷669重复指定创建者默认位置沿原幂等逻辑确认成功");
            var marked = assigned.Single(packet => packet is { Kind: 0, Opcode: 591 } && U32(packet.Body, 4) == 3).Body;
            int name = checked((int)U32(marked, 12));
            That(U32(marked) == key && marked[8] == 1 && U16(marked, 9) == id && marked.Length == 62 + name + 8 * U32(marked, 49 + name) &&
                marked[18 + name] == 1 && marked[42 + name] == 11 &&
                assigned.All(packet => packet is not { Kind: 0, Opcode: 9 }),
                "完整591成员记录保存逻辑组1与座次11，标记操作不建立普通队伍");
            peer.Send(666, []);
            peer.Expect(1, 666, [0, 0x13, 0]);
            peer.Send(667, [0, 3]);
            peer.Expect(1, 667, [0, 0x13, 0]);
            peer.Send(666, []);
            peer.Expect(1, 666, [0, 0x13, 0]);
            peer.Send(670, Convert.FromHexString("030300000061626305"));
            var modified = peer.Expect(0, 591).Body;
            That(U32(modified) == key && U32(modified, 4) == 2 && U32(modified, 8) == key && U32(modified, 12) == 3 &&
                modified.AsSpan(16, 3).SequenceEqual("abc"u8) && modified[19] == 3,
                "MODIFY_RAID_INFO：NOTI 0x24F op2 = key + 2 + 整条记录（新标题 abc、类型 3）");
            peer.Expect(1, 670, [1]);
            peer.Send(670, Convert.FromHexString("020300000061626305"));
            peer.Expect(1, 670, [0, 0x13, 0]);
            peer.Send(665, [(byte)id, (byte)(id >> 8)]);
            peer.Expect(1, 665, [1, 0]);
            peer.Send(665, [(byte)id, (byte)(id >> 8)]);
            peer.Send(666, []);
            peer.Expect(1, 666, [0, 0x13, 0]);
            peer.Send(670, Convert.FromHexString("030300000061626305"));
            peer.Expect(1, 670, [0, 0x13, 0]);
            peer.Send(667, [0, 3]);
            peer.Expect(1, 667, [1]);
            peer.Barrier(packet => That(packet.Kind == 0 && packet.Opcode is 590 or 592 or 593,
                "待机成功发布已证招募和候战列表，不冒充正式开战"));
            peer.Send(667, [0, 3]);
            peer.Expect(1, 667, [0, 0x12, 0]);
            peer.Barrier();
            That(fixture.Snapshot() == saved, "频道 42 建队/退队不写库，重复退出无回包");
            AntonRaidTcpTests.Drain(guest);
            void Reserve()
            {
                peer.Send(10, AntonRaidTcpTests.Peer(guest.Id, 63, true));
                Bytes(AntonRaidTcpTests.Until(peer, 1, 10).Body, [1], "双方无团时右键邀请预留成功");
                That(U16(AntonRaidTcpTests.Until(guest, 0, 7).Body) == id, "被邀请者收到发起者身份");
                peer.Send(833, Build(w => { w.Write((byte)0); w.Write(0u); w.Write(0u); w.Write(7u); w.Write(Name("Raid42")); }));
                Bytes(AntonRaidTcpTests.Until(peer, 0, 756).Body, new byte[12], "同意前全量搜索也找不到静默团");
                CheckPeer(guest, peer, 0, 0, 0);
            }
            Reserve();
            guest.Send(11, [.. AntonRaidTcpTests.Peer(id, 0, false), 133, 0]);
            Bytes(AntonRaidTcpTests.Until(peer, 1, 11).Body, [0, 133, 0, 10], "静默邀请允许普通拒绝");
            Reserve();
            guest.Send(11, AntonRaidTcpTests.Peer(id, 0, false));
            That(AntonRaidTcpTests.Until(guest, 1, 11).Body[0] == 1, "被邀请者同意成功");
            var installed = AntonRaidTcpTests.Until(peer, 1, 664).Body;
            That(installed is [1, ..] && U32(installed, 1) != key, "同意后发起者才收到新团号");
            CheckPeer(guest, peer, U32(installed, 1), id, 2);
            CheckPeer(peer, guest, U32(installed, 1), id, 2);
            peer.Send(833, Build(w => { w.Write((byte)0); w.Write(0u); w.Write(0u); w.Write(7u); w.Write(Name("Raid42")); }));
            var published = AntonRaidTcpTests.Until(peer, 0, 756).Body;
            That(U32(published) == 1 && U32(published, 12) == U32(installed, 1) && published[^3] == 2,
                "同意后目录仅出现一条对应团号的双人团");
            That(fixture.Snapshot() == saved, "预留与同意均不写玩家库");
        }
        foreach (var (raidType, channel) in new[] { ((byte)0, (byte)19), ((byte)1, (byte)20), ((byte)2, (byte)39), ((byte)3, (byte)42) })
        {
            // 四团的入频道前置不同；使用已有频道回归的Lv95/真实完成集合，不放宽服务端准入。
            void Seed(string account)
            {
                using var owner = new DfoServer.Game.Accounts.AccountOwners().Acquire(account, () => { });
                var repository = new DfoServer.Persistence.CharacterRepository(fixture.Database);
                var point = new DfoServer.GameWorld.Towns.Location(38, 0, 629, 196);
                var candidate = DfoServer.Game.Characters.CharacterCreation.Prepare(account.Replace("raidcheck", "rc"), resources.Characters.Get(0), point, point, resources.Learning.Get);
                var learning = DfoServer.Game.Skills.SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
                repository.Create(owner, candidate with { Level = 95, AcceptedStoryLevel = 95,
                    CompletedQuests = [12829, 3779, 2903, 4872, 8935, 8672], InitialLearning = learning });
            }
            Seed("raidchecklead" + raidType); Seed("raidcheckjoin" + raidType);
            using var captain = Open(fixture, "raidchecklead" + raidType, gamePort: endpoints[channel], channelNumber: channel);
            using var recruit = Open(fixture, "raidcheckjoin" + raidType, gamePort: endpoints[channel], channelNumber: channel);
            captain.Select(); recruit.Select();
            AntonRaidTcpTests.Drain(captain); AntonRaidTcpTests.Drain(recruit);
            string saved = fixture.Snapshot();
            captain.Send(664, Build(w => { w.Write(raidType); w.Write(Name("Recruit")); w.Write(new byte[] { 0, 0, 0, 7 }); }));
            byte[] created = AntonRaidTcpTests.Until(captain, 1, 664).Body;
            That(created is [1, ..], "四团分别创建真实招募记录：" + raidType);
            uint key = U32(created, 1); byte server = checked((byte)(key >> 24));
            // 实机“寻找攻坚队”先登记候战，接受邀请后向双方移除；完整消费原生593公共文本尾部。
            recruit.Send(667, [0, raidType]);
            Bytes(AntonRaidTcpTests.Until(recruit, 1, 667).Body, [1], "四团候战登记先正常确认：" + raidType);
            var waiting = RaidPanelTests.ReadWaitingChange(AntonRaidTcpTests.Until(recruit, 0, 593).Body);
            That(waiting == (true, recruit.Id, (byte?)raidType, 0), "四团本人收到完整候战添加：" + raidType);
            bool captainSawWaiting = false;
            AntonRaidTcpTests.Drain(captain, packet =>
            {
                if (packet is { Kind: 0, Opcode: 593 })
                    captainSawWaiting |= RaidPanelTests.ReadWaitingChange(packet.Body) == (true, recruit.Id, (byte?)raidType, 0);
            });
            That(captainSawWaiting, "四团团长收到相同完整候战添加：" + raidType);
            void Check(TcpPeer requester, TcpPeer target, uint expectedKey, ushort leader, byte members)
            {
                requester.Send(891, [channel, (byte)target.Id, (byte)(target.Id >> 8), server]);
                Bytes(AntonRaidTcpTests.Until(requester, 1, 891).Body, Build(w =>
                    { w.Write((byte)1); w.Write(expectedKey); w.Write(leader); w.Write(members); w.Write(new byte[3]); }),
                    "四团原生菜单查询返回准确的服频道、团长和人数：" + raidType);
            }
            Check(captain, recruit, 0, 0, 0);
            Check(recruit, captain, key, captain.Id, 1);
            captain.Send(891, [server, (byte)recruit.Id, (byte)(recruit.Id >> 8), channel]);
            That(AntonRaidTcpTests.Until(captain, 1, 891).Body is [0, ..], "四团倒置的服频道均拒绝：" + raidType);
            Check(captain, recruit, 0, 0, 0);
            captain.Send(10, Build(w => { w.Write(recruit.Id); w.Write((byte)10); w.Write(63u); w.Write((ushort)4584); w.Write(0u); }));
            Bytes(AntonRaidTcpTests.Until(captain, 1, 10).Body, [1], "四团非零邀请先走普通拒绝：" + raidType);
            That(U32(AntonRaidTcpTests.Until(recruit, 0, 7).Body, 3) == 63, "四团邀请保留发起方非零数据：" + raidType);
            recruit.Send(11, Build(w => { w.Write(captain.Id); w.Write((byte)10); w.Write(0u); w.Write((ushort)0x85); }));
            Bytes(AntonRaidTcpTests.Until(captain, 1, 11).Body, [0, 133, 0, 10], "四团自然拒绝可处理非零邀请：" + raidType);
            Check(captain, recruit, 0, 0, 0);
            captain.Send(10, Build(w => { w.Write(recruit.Id); w.Write((byte)10); w.Write(63u); w.Write((ushort)4584); w.Write(0u); }));
            Bytes(AntonRaidTcpTests.Until(captain, 1, 10).Body, [1], "四团查询后仍通过原10邀请：" + raidType);
            That(AntonRaidTcpTests.Until(recruit, 0, 7).Body is [_, _, 10, ..], "四团收到真实mode10邀请：" + raidType);
            recruit.Send(11, Build(w => { w.Write(captain.Id); w.Write((byte)10); w.Write(0u); }));
            That(AntonRaidTcpTests.Until(recruit, 1, 11).Body is [1, _, _, 10], "四团通过原11接受邀请：" + raidType);
            That(AntonRaidTcpTests.Until(captain, 0, 8).Body is [_, _, 10, ..], "四团团长收到接受通知：" + raidType);
            That(RaidPanelTests.ReadWaitingChange(AntonRaidTcpTests.Until(captain, 0, 593).Body) ==
                (false, recruit.Id, (byte?)null, 0), "四团团长收到完整候战移除，后续成员包不会被当作尾部：" + raidType);
            That(RaidPanelTests.ReadWaitingChange(AntonRaidTcpTests.Until(recruit, 0, 593).Body) ==
                (false, recruit.Id, (byte?)null, 0), "四团入团者收到完整候战移除：" + raidType);
            Check(captain, recruit, key, captain.Id, 2);
            Check(recruit, captain, key, captain.Id, 2);
            recruit.Send(665, Build(w => w.Write(recruit.Id)));
            Bytes(AntonRaidTcpTests.Until(recruit, 1, 665).Body, [1, 0], "四团正常离团后允许反向申请：" + raidType);
            AntonRaidTcpTests.Drain(captain); AntonRaidTcpTests.Drain(recruit);
            recruit.Send(10, Build(w => { w.Write(captain.Id); w.Write((byte)10); w.Write(17u); w.Write((ushort)0); w.Write(0u); }));
            Bytes(AntonRaidTcpTests.Until(recruit, 1, 10).Body, [1], "四团散人非零数据向团长申请：" + raidType);
            That(U32(AntonRaidTcpTests.Until(captain, 0, 7).Body, 3) == 17, "申请通知保留申请者数据：" + raidType);
            captain.Send(11, Build(w => { w.Write(recruit.Id); w.Write((byte)10); w.Write(9u); }));
            Bytes(AntonRaidTcpTests.Until(captain, 1, 11).Body,
                Build(w => { w.Write((byte)1); w.Write(recruit.Id); w.Write((byte)10); }),
                "四团不同回应数据仍只接受原申请者：" + raidType);
            That(U32(AntonRaidTcpTests.Until(recruit, 0, 8).Body, 3) == 9, "接受申请通知保留回应方数据：" + raidType);
            Check(captain, recruit, key, captain.Id, 2);
            That(fixture.Snapshot() == saved, "四团查询、错误定位恢复及招募不写玩家资产：" + raidType);
        }
        RaidPanelTests.RunWaitingWire();
    }
}
