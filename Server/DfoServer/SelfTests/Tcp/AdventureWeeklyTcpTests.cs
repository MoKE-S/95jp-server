using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using DfoServer.Network;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class AdventureWeeklyTcpTests
{
    static async Task CancelDeferredAsync(TcpTestResources resources, string root)
    {
        var database = new Persistence.CharacterRepository(Path.Combine(root, "weekly-cancel.db"), resources.Quests);
        foreach (string reason in new[] { "select", "takeover", "stop" })
        {
            var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow);
            var owners = new AccountOwners();
            using var owner = owners.Acquire(reason, () => { });
            var session = new GameSession(database, resources.Towns, owner, timeProvider: clock);
            using var stream = new MemoryStream();
            using var stop = new CancellationTokenSource();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, stop), owner, session, sender, time: clock);
            long epoch = session.SelectionEpoch;
            context.DeferWeekly(new(null, 2, "weekly_cancel", () => true, null, epoch));
            await using var queue = context.WeeklyReplies!;
            var completion = queue.Completion;
            await clock.WaitForOneShotTimerAsync(clock.GetUtcNow().AddMilliseconds(200));
            using var next = reason == "takeover" ? owners.Acquire(reason, () => { }) : null;
            if (reason == "select")
            {
                var seed = Game.Characters.CharacterCreation.Prepare("WeeklyC", resources.Characters.Get(0), resources.Towns.Room,
                    resources.Towns.InitialReturn, resources.Learning.Get);
                var role = database.Create(owner, seed);
                session.Select(role.Slot); session.MarkReady();
                That(session.SelectionEpoch != epoch, "真实选角推进代次");
            }
            if (reason == "stop") stop.Cancel();
            else clock.Advance(TimeSpan.FromMilliseconds(200));
            await completion.WaitAsync(TimeSpan.FromSeconds(5));
            That(clock.ActiveTimers == 0 && stream.Length == 0 && (next is null || next.IsCurrent), reason + "不写旧719且延期任务已退出");
        }
    }

    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        int checks = Count;
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow);
        Persistence.CharacterRepository? database = null;
        await using var fixture = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DfoServer.Development.Dungeons.DungeonEntryProbeMode.Disabled },
            Path.Combine(root, "adventure-weekly"), resources: resources, clock: clock) { ConfigureRepository = repo => database = repo };
        await fixture.StartAsync();
        using (var peer = Open(fixture, "advweekly"))
        {
            peer.Create("WeeklyA");
            peer.Create("WeeklyB");
            // 选角期名册查询：718不依赖已就绪角色。
            peer.Send(789, [0]);
            That(ReadList(peer.Expect(0, 718).Body, out var before) && before == "1:WeeklyA|2:WeeklyB",
                "选角期789返回本账号两个角色及服务器号");
            var infoBefore = peer.Expect(0, 719).Body;
            That(infoBefore.Length >= 2 && infoBefore[0] == 0 && infoBefore[1] == 2,
                "789随后整份回719，key用请求服务器号并带本账号两行");
            var period = Game.Dungeons.DungeonIncountPolicy.Period(fixture.UtcNow);
            fixture.Sql("INSERT INTO character_dungeon_incount SELECT id,account,5428,$p0,1,$p1,1 FROM characters WHERE account='advweekly'", period.Day, period.Week);
            database!.WeeklyFirstUsageRead = () =>
            {
                firstRead.SetResult();
                That(resume.Wait(TimeSpan.FromSeconds(10)), "另一线程切换无限次后继续读取第二行");
            };
            peer.Send(789, [0]);
            try
            {
                await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                database.RaidLimits.Replace(new(EvildomWar: true));
            }
            finally { resume.Set(); }
            void CheckRoster(uint expected)
            {
                peer.Expect(0, 718);
                var data = peer.Expect(0, 719).Body;
                int at = 2;
                That(data[1] == 2, "719两名角色不缺行");
                for (int i = 0; i < 2; i++)
                {
                    at += checked(4 + (int)U32(data, at));
                    That(U32(data, at + 28) == expected && U32(data, at + 64) == expected, "719同一版本的魔界日周已用");
                    at += 0x51;
                }
                That(at == data.Length, "719无额外尾部");
            }
            CheckRoster(0);
            database.RaidLimits.Replace(new());
            peer.Send(789, [0]);
            CheckRoster(1);
            // 直接查看中途切换时那一份仓储结果，避免重读成功掩盖首读混用两个配置。
            using (var owner = new Game.Accounts.AccountOwners().Acquire("advweekly", () => { }))
            {
                database.WeeklyFirstUsageRead = () => database.RaidLimits.Replace(new(EvildomWar: true));
                var frozen = database.ReadAdventureWeeklyRoster(owner, fixture.UtcNow);
                That(frozen.Length == 2 && frozen.All(r => r.UsedAt(7) == 1 && r.DailyUsedAt(7) == 1),
                    "两行之间配置改变不影响同一读事务的旧版整份口径");
                That(database.ReadAdventureWeeklyRoster(owner, fixture.UtcNow).All(r => r.UsedAt(7) == 0 && r.DailyUsedAt(7) == 0),
                    "下一份新配置完全隐藏魔界用量");
                database.RaidLimits.Replace(new());
            }
            peer.Send(790, Build(w =>
            {
                w.Write((byte)3); w.Write((byte)0); w.Write((byte)2);
                w.Write(7); w.Write("WeeklyB"u8); w.Write(7); w.Write("Unknown"u8);
            }));
            var named = peer.Expect(0, 719).Body;
            That(named.Length == 13 + 0x51 && named[0] == 3 && named[1] == 1 && U32(named, 2) == 7 &&
                named.AsSpan(6, 7).SequenceEqual("WeeklyB"u8) && U32(named, 13 + 28) == 1 && U32(named, 13 + 64) == 1,
                "790只回请求角色并保留请求key，跳过未知名字");
            // 每份读取仅在首行变更一次。冻结延期时钟；第三次失效后同连接必须能处理保活。
            int attempts = 0;
            void Invalidate()
            {
                database.RaidLimits.Replace(new(Anton: ++attempts % 2 == 0));
                if (attempts % 3 != 0) database.WeeklyFirstUsageRead = Invalidate;
            }
            foreach (var name in new[] { "WeeklyA", "WeeklyB" })
            {
                database.WeeklyFirstUsageRead = Invalidate;
                peer.Send(790, Build(w =>
                {
                    w.Write((byte)3); w.Write((byte)0); w.Write((byte)1);
                    w.Write(7); w.Write(System.Text.Encoding.ASCII.GetBytes(name));
                }));
                peer.Send(0x04FE);
                peer.Expect(1, 0x04FE, [1]);
                That(attempts == (name == "WeeklyA" ? 3 : 6), "719仅首读、立即重读、合并重读；保活不被延期阻塞");
            }
            await clock.WaitForOneShotTimerAsync(clock.GetUtcNow().AddMilliseconds(200));
            // 后台首轮再失效一次，同一轮两个点名请求共享一次账本读取。
            database.WeeklyFirstUsageRead = () => database.RaidLimits.Replace(new(EvildomWar: true));
            clock.Advance(TimeSpan.FromMilliseconds(200));
            await clock.WaitForOneShotTimerAsync(clock.GetUtcNow().AddMilliseconds(400));
            peer.Send(0x04FE);
            peer.Expect(1, 0x04FE, [1]);
            clock.Advance(TimeSpan.FromMilliseconds(400));
            foreach (var name in new[] { "WeeklyA", "WeeklyB" })
            {
                var data = peer.Expect(0, 719).Body;
                That(data.Length == 13 + 0x51 && data[0] == 3 && data[1] == 1 && U32(data, 2) == 7 &&
                    System.Text.Encoding.ASCII.GetString(data, 6, 7) == name && U32(data, 41) == 0 && U32(data, 77) == 0,
                    "延期仅按各自790点名、使用稳定后的最新额度");
            }
            database.RaidLimits.Replace(new());
            fixture.Sql("DELETE FROM character_dungeon_incount WHERE account='advweekly' AND dungeon=5428");
            // 未就绪时拒绝保存配置，不能用通用成功冒充已保存。
            peer.Send(791, [1, 2, 3, 4, 0xFF]); peer.Expect(1, 791, [0, 3, 0]);
            That(fixture.Query("SELECT count(*) FROM account_adventure_weekly_config") is [[0L]], "选角期拒绝791且不建配置行");
            peer.Select();
            That(peer.WeeklyDungeonConfig.SequenceEqual(new byte[] { 0, 1, 3, 4, 6 }),
                "首次入城无配置行时按PVF首周默认排列[0 1 3 4 6]回放");
            peer.Send(789, [0]);
            That(ReadList(peer.Expect(0, 718).Body, out var ready) && ready == "1:WeeklyA|2:WeeklyB",
                "入城后789仍返回同一名册");
            peer.Expect(0, 719);
            peer.Send(791, [1, 2, 3, 4, 0xFF]); peer.Expect(1, 791, [1]);
            peer.Expect(0, 721, [1, 2, 3, 4, 0xFF]);
            That(fixture.Query("SELECT hex(slots) FROM account_adventure_weekly_config") is [["01020304FF"]],
                "791按客户端提交的5槽位原样保存并回放721");
            peer.Send(791, [0, 1, 2, 3, 0xFF]); peer.Expect(1, 791, [1]);
            peer.Expect(0, 721, [0, 1, 2, 3, 0xFF]);
            That(fixture.Query("SELECT hex(slots) FROM account_adventure_weekly_config") is [["00010203FF"]] &&
                fixture.Query("SELECT count(*) FROM account_adventure_weekly_config") is [[1L]] &&
                fixture.Query("SELECT revision FROM account_adventures") is [[0L]],
                "重复保存覆盖同一账号行，不推进账号revision");
            peer.Barrier();
        }
        await fixture.StopAsync();
        await CancelDeferredAsync(resources, root);
        Persistence.SqliteDatabaseBootstrap.ReleaseRuntimePool();
        await fixture.StartAsync("weekly-restarted", isolatedProcess: true, reopenGroup: "adventure-weekly");
        using (var peer = Open(fixture, "advweekly"))
        {
            peer.Select();
            That(peer.WeeklyDungeonConfig.SequenceEqual(new byte[] { 0, 1, 2, 3, 0xFF }),
                "跨进程重启后就绪阶段回放已保存排列");
            peer.Send(789, [0]);
            That(ReadList(peer.Expect(0, 718).Body, out var restarted) && restarted == "1:WeeklyA|2:WeeklyB",
                "跨进程重启后718仍按名册槽位返回");
            peer.Expect(0, 719);
            That(fixture.Query("SELECT hex(slots) FROM account_adventure_weekly_config") is [["00010203FF"]],
                "跨进程保留已提交的每周地下城排列");
            // 显式清空：保存成功后先720清列表，再回放全未选择的721。
            peer.Send(791, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF]); peer.Expect(1, 791, [1]);
            peer.Expect(0, 720, []);
            peer.Expect(0, 721, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
            That(fixture.Query("SELECT hex(slots) FROM account_adventure_weekly_config") is [["FFFFFFFFFF"]],
                "显式清空保存全FF并原样回放");
        }
        // 4字节配置是结构错误：连接按Parser边界关闭，不能被当成5槽位截断或伪造成功。
        using (var peer = Open(fixture, "advweekly"))
        {
            peer.Select();
            peer.Barrier(); // 先逐条核验首次限次刷新，不能把登录遗留550当成结构错误的应答。
            peer.Send(791, [1, 2, 3, 4]); peer.Closed();
        }
        Console.WriteLine($"PASS {Count - checks} 每周地下城信息789名册、791配置保存及跨进程恢复TCP断言");
        // 718布局：server u8、count u8，每行u32角色/u32名称长度/CP936名称/u8标志/u16等级/u8职业/u8分支/u8二觉。
        static bool ReadList(byte[] body, out string rows)
        {
            rows = "";
            if (body.Length < 2 || body[1] != 2) return false;
            var names = new List<string>();
            int at = 2;
            for (int i = 0; i < body[1]; i++)
            {
                if (at + 14 > body.Length) return false;
                uint id = BitConverter.ToUInt32(body, at);
                uint length = BitConverter.ToUInt32(body, at + 4);
                if (length > 29 || at + 14 + length > body.Length || body[at + 8 + length] != 0) return false;
                names.Add(id + ":" + DfoServer.Game.Characters.CharacterName.Encoding.GetString(body, at + 8, checked((int)length)));
                at += 14 + checked((int)length);
            }
            rows = string.Join('|', names);
            return at == body.Length && body[0] == 0;
        }
    }
}
