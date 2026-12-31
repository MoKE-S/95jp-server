using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class PreyTeamRejoinTests
{
    sealed class TownBlocked : IGameConnectionActivity
    {
        public bool BlocksTownActions => true;
        public void Reset() { }
    }

    internal static void Run(string root, TcpTestResources resources)
    {
        int before = Count;
        var definition = RaidCatalog.Load(resources.Archive).Find(3)!;
        var loaded = RaidResourceLoader.Load(resources.Archive, definition,
            SelfTestCatalogs.Dungeons(resources.Archive), resources.ItemResources.Items);
        var team = loaded.PreyTeam!;
        That(team is { ResourcesReady: true, EntryCatalog.Ready: true }, "重返用例使用可执行的原普通资源");
        // 仅缩短合成用例的资源窗口，证明实现读取声明而非固定五分钟；实际PVF保持原值。
        var script = team.Script with
        {
            Headers = team.Script.Headers.Select(row => row.Tag == "[disconn member wait time]"
                ? row with { Values = [new(0, 7, null)] } : row).ToImmutableArray()
        };
        int missingMap = team.Dungeons.SelectMany(row => row.MapIds).First();
        var partial = team with { Script = script, MissingFormalMaps = [missingMap],
            EntryCatalog = new(script, ImmutableDictionary<int, DfoServer.GameWorld.Dungeons.DungeonDefinition>.Empty,
                [missingMap], new Dictionary<int, string>(), _ => false, 3) };
        definition = definition with { Resources = loaded with { PreyTeam = partial } };
        That(partial.PreyTeamStartReady && !partial.EntryCatalog!.Ready && partial.EntryCatalog.Find(script.Phases[0].Dungeons[0].Id) is null,
            "显式缺图夹具保留诊断与逐图拒绝，但普通开团基础条件可用，不修改原PVF");
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.UtcNow);
        string databasePath = Path.Combine(root, "prey-team-rejoin", "game.db");
        var repository = new CharacterRepository(databasePath);
        var owners = new AccountOwners();
        var records = new AntonRaidRejoin(false, lukeCandidatesEnabled: true, clock: clock);
        var raids = new RaidRegistry(clock);
        raids.BindRejoin(records);
        var parties = new PartyService(repository);
        var recovery = new LukeRaidRejoin(raids, parties, records);
        var rewards = new PreyGuideRewards(script, resources.ItemResources.Items, resources.ItemResources.Boosters);
        var start = new AntonRaidStart(raids, parties, repository, resources.Towns, resources.ItemResources.EpicPieces,
            clock, preyTeamRewards: rewards);
        var leases = new List<AccountOwners.Lease>();
        var sessions = new List<GameSession>();
        RaidActor Login(int index, bool create, bool formal = false)
        {
            var owner = owners.Acquire("prey-team-rejoin-" + index, static () => { });
            leases.Add(owner);
            if (create)
            {
                var point = new Location(59, 0, 445, 377);
                var character = repository.Create(owner, new("PreyRej" + index, point, point)
                {
                    Level = 95, AcceptedStoryLevel = 95, CompletedQuests = [8935],
                    DungeonState = formal ? DfoServer.Game.Characters.CharacterDungeonState.NewOrdinary : null,
                    Inventory = InventoryRewardGrantService.CreateStarter(resources.Characters.Get(0))
                });
                var itemResources = resources.ItemResources;
                var inventory = new InventoryService(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
                InventoryService.Commit(repository, owner, character, inventory.Grant(character, [new(script.EntryCost!.ItemId, 2)]));
            }
            var session = new GameSession(repository, resources.Towns, owner,
                entry: new(new(2, 42), 50, "[prey]"), timeProvider: clock);
            sessions.Add(session);
            session.CurrentParty = () => parties.Current(session);
            session.Select(0);
            session.MarkReady();
            return session.CaptureRaidActor(raids)!;
        }
        LukeRaidRejoinResult Restore(RaidActor actor, uint key)
        {
            actor.Session.CommandGate.Wait();
            try { return recovery.Restore(actor, key, callerCommandHeld: true); }
            finally { actor.Session.CommandGate.Release(); }
        }
        AntonRaidDisconnectFact Disconnect(RaidActor actor)
        {
            var fact = recovery.TryCaptureForDisconnect(actor.Session, out var reason);
            That(fact is not null && reason == "captured", "断线前按本人当前owner和原聚合冻结原身份");
            actor.Session.End();
            parties.Detach(actor.Session);
            actor.Owner.Dispose();
            That(recovery.TryRecordDisconnected(fact!, out reason) && reason == "recorded", "原owner释放后登记同一预约");
            return fact!;
        }
        async Task StartPartialAsync(RaidActor actor)
        {
            using var stream = new MemoryStream();
            using var stop = new CancellationTokenSource();
            using var log = new ServerLog(Path.Combine(root, "prey-team-rejoin", "logs"));
            byte[]? acknowledged = null;
            List<byte[]> searches = [];
            await using var sender = new GameConnectionSender(actor.Owner, stream, stop, 0, (kind, opcode, _, body, _) =>
            {
                if (kind == 1 && opcode == 666) acknowledged = body.ToArray();
                if (kind == 0 && opcode == 756) searches.Add(body.ToArray());
            });
            var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), actor.Owner, actor.Session, sender);
            var commands = new GameCommandRegistry();
            new RaidHandler(log, new RaidCatalog(ImmutableDictionary<byte, RaidDefinition>.Empty.Add(3, definition)), raids,
                start: start, parties: parties).Register(commands);
            commands.Seal();
            var early = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), actor.Owner, actor.Session, sender, new TownBlocked());
            var query = new byte[17];
            query[9] = 7;
            That(early.Session.Ready && early.BlocksTownActions &&
                await commands.DispatchAsync(early, new Packet(1, 833, query)) == CommandResult.Handled &&
                await commands.DispatchAsync(early, new Packet(1, 833, [1])) == CommandResult.Handled,
                "会话就绪但无法捕获管理Actor时仍处理833查询和单字节关闭");
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            That(searches.Count == 1 && TcpPeer.U32(searches[0], 12) == raids.Find(actor)!.Key, "早期查询只发一份756，关闭不回包");
            That(await commands.DispatchAsync(context, new Packet(1, 666, [])) == CommandResult.Handled,
                "缺图普通开团沿原666分派，使用内存传输及真实SQLite，不冒称socket或客户端验收");
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Bytes(acknowledged ?? [], [1], "缺图不再被请求层全目录门禁挡住，实际写出成功ACK666");
        }
        async Task MergeBeforeHandlerAsync(AntonRaidDungeonService entry, bool afterRead = false, bool legacy = false)
        {
            int index = legacy ? 34 : afterRead ? 32 : 30;
            var pair = new[] { Login(index, true, formal: true), Login(index + 1, true, formal: true) };
            var a = pair[0];
            var b = pair[1];
            That(raids.Create(a, 3, "PreyGate", "PreyGate"u8.ToArray(), 12, 1) is not null, "门禁交接独立开团");
            raids.Invite(a, b, 0);
            That(raids.Respond(b, a.Character, true).Accepted && raids.AssignPrey(a, a.Character, 11) is not null &&
                raids.AssignPrey(a, b.Character, 12) is not null, "两名当前成员完成编队");
            using var log = new ServerLog(Path.Combine(root, "prey-team-rejoin", "gate-logs"));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var stream = new MemoryStream();
            await using var sender = new GameConnectionSender(a.Owner, stream, stop, 0, (_, _, _, _, _) => { });
            var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), a.Owner, a.Session, sender);
            var commands = new GameCommandRegistry();
            new RaidHandler(log, new RaidCatalog(ImmutableDictionary<byte, RaidDefinition>.Empty.Add(3, definition)), raids,
                start: start, parties: parties).Register(commands);
            commands.Seal();
            That(await commands.DispatchAsync(context, new Packet(1, 666, [])) == CommandResult.Handled &&
                a.Session.CurrentRaidBattle(a) is not null, "门禁回归实际开战");
            var battle = a.Session.CurrentRaidBattle(a)!;
            foreach (var actor in pair)
                foreach (byte area in new byte[] { 3, 4 })
                {
                    var from = actor.Session.Selected!.Position;
                    var point = resources.Towns.Spawn(new(59, area, 0, 0), new HashSet<int> { 8935 })!;
                    That(actor.Session.Travel(new(59, area, point.X, point.Y, 5, 59, from.Area, 0)), "首站前提交侧区位置");
                }
            battle.ExpireLukeTimer(battle.Instance, new(9000, 0), battle.View.TimerGenerations[new(9000, 0)]);
            var station = battle.View;
            That(battle.CapturePreyLanding(station, 4)?.Arrival.FromArea == 301 && pair.All(x => parties.Current(x.Session) is null),
                "首站签发前两人仍是单人");
            var handler = new DungeonHandler(log, resources.Dungeons, SelfTestCatalogs.Rooms(resources.Archive), resources.Growth,
                SelfTestCatalogs.KillExperience(resources.Archive), null!, null!, partyDungeons: new(parties, repository),
                parties: parties, preyRaid: entry);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var merged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0, withPartyGate = 0, installed = 0;
            (PartySnapshot? Party, long Membership) ReadRoster()
            {
                var snapshot = parties.CurrentMembership(a.Session);
                if (afterRead && context.DispatchGates is { HasShared: false } && snapshot.Party is null && reached.TrySetResult())
                    merged.Task.Wait(stop.Token);
                return snapshot;
            }
            if (legacy) a.Session.CurrentParty = () => ReadRoster().Party;
            await using var projection = new PreyBoardingProjection(context, async (view, actor) =>
            {
                if (++calls == 1 && !afterRead)
                {
                    reached.SetResult();
                    await merged.Task.WaitAsync(stop.Token);
                }
                if (context.DispatchGates!.Holds(context, parties.Current(a.Session)!.Commands) &&
                    pair.All(x => x.Session.CommandGate.CurrentCount == 0)) withPartyGate++;
                var result = await handler.EnterPreyLandingAsync(context, view, actor);
                if (a.Session.PartyDungeon is { } run && ReferenceEquals(b.Session.PartyDungeon, run)) installed++;
                return result;
            }, readRoster: legacy ? null : ReadRoster);
            using var peerStream = new MemoryStream();
            await using var peerSender = new GameConnectionSender(b.Owner, peerStream, stop, 0, (_, _, _, _, _) => { });
            var peer = new GameConnectionContext(new(2, IPAddress.Loopback, peerStream, stop), b.Owner, b.Session, peerSender);
            int peerCalls = 0;
            await using var other = new PreyBoardingProjection(peer, (view, actor) =>
            {
                peerCalls++;
                return handler.EnterPreyLandingAsync(peer, view, actor);
            });
            await peer.CommandGate.WaitAsync(stop.Token);
            try
            {
                projection.Notice(station, a);
                other.Notice(station, b);
                await reached.Task.WaitAsync(stop.Token);
                That(!other.Completion.IsCompleted && context.DispatchGates is { HasShared: false }, "双方均签出单人请求");
                await parties.UpdatePreyBoardingAsync(b.Session, stop.Token);
            }
            finally { peer.CommandGate.Release(); merged.TrySetResult(); }
            await Task.WhenAll(projection.Completion, other.Completion).WaitAsync(stop.Token);
            projection.Notice(station, a);
            await projection.Completion.WaitAsync(stop.Token);
            var party = parties.Current(a.Session)!;
            Console.WriteLine($"Prey boarding {(legacy ? "legacy" : afterRead ? "roster" : "handler")} barrier: calls={calls} withPartyGate={withPartyGate} installed={installed} phases={a.Session.Phase}/{b.Session.Phase} peerCalls={peerCalls}");
            That(calls == (afterRead ? 1 : 2) && withPartyGate == 1 && installed == 1 && pair.All(x => x.Session.Phase == SessionPhase.Loading),
                "读空名册或进入Handler前首次并队，由新队长持齐门禁安装唯一共享Run");
            That(peerCalls == 0 && peer.DispatchGates is null && context.DispatchGates is null &&
                party.Commands.CurrentCount == 1 && pair.All(x => x.Session.CommandGate.CurrentCount == 1),
                "共享门禁与双方连接门禁全部释放");
        }
        async Task SlowRecruitingAsync(int index, bool revise = false, bool leave = false)
        {
            var a = Login(index, true);
            var b = Login(index + 1, true);
            using var log = new ServerLog(Path.Combine(root, "prey-team-rejoin", "logs"));
            var commands = new GameCommandRegistry();
            var online = new OnlineSessionDirectory();
            online.Register(a.Owner, a.Session);
            online.Register(b.Owner, b.Session);
            var handler = new RaidHandler(log, new RaidCatalog(ImmutableDictionary<byte, RaidDefinition>.Empty.Add(3, definition)), raids, online);
            handler.Register(commands);
            commands.Seal();
            using var stop = new CancellationTokenSource();
            using var peer = new MemoryStream();
            await using var healthy = new GameConnectionSender(b.Owner, peer, stop, 0, (_, _, _, _, _) => { });
            var other = new GameConnectionContext(new(2, IPAddress.Loopback, peer, stop), b.Owner, b.Session, healthy);
            That(b.Session.LeaveRoom(), "慢写夹具从普雷落地房间走到街区");
            foreach (byte area in new byte[] { 2, 1 })
            {
                using var stream = new GameSenderBudgetTests.HeldStream();
                using var slowStop = new CancellationTokenSource();
                await using var pump = new GameConnectionSender(a.Owner, stream, slowStop, 0, (_, _, _, _, _) => { });
                var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, slowStop), a.Owner, a.Session, pump);
                a.Session.RaidNoticeArrived = (change, actor) => RaidProjection.Notice(context, change, actor);
                a.Session.RaidRecordNoticeArrived = (party, actor) => pump.Post(0, 591, RaidProjection.Record(party),
                    "raid_record_updated", () => a.Session.CanPublishRaid(actor, party));
                a.Session.PreyWaitingLocationsArrived = (budget, prepare) => pump.PostPrepared(1, 1361, budget, prepare,
                    "prey_waiting_locations", () => a.Session.Ready, allowShorter: true);
                var held = pump.Send(1, 1278, [1], "held");
                await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                try
                {
                    using var queue = pump.QueuePublication(() => a.IsCurrent);
                    if (area == 2)
                    {
                        await handler.RequestPeerAsync(context, new Packet(1, 10, AntonRaidTcpTests.Peer(b.Character, 63, true)));
                        await handler.ResponsePeerAsync(other, new Packet(1, 11, AntonRaidTcpTests.Peer(a.Character, 0, false)));
                    }
                    That(b.Session.Travel(area == 2 ? new(59, 2, 27, 378, 5, 59, 1, 0) : new(59, 1, 1217, 98, 5, 59, 2, 0),
                        out var receipt), "慢写期间实际进出普雷候战室");
                    RaidProjection.PublishWaitingLocations(b.Session.WaitingPreyParty(receipt!)!);
                    if (revise && area == 2)
                    {
                        await commands.DispatchAsync(context, new Packet(1, 670, [3, .. TcpPeer.Name("Revised"), 5]));
                        await commands.DispatchAsync(context, new Packet(1, 669, TcpPeer.Build(w =>
                            { w.Write(2u); w.Write((uint)b.Character); w.Write(21u); })));
                    }
                    That(await commands.DispatchAsync(other, new Packet(1, 825, [(byte)(area == 2 ? 1 : 0)])) == CommandResult.Handled &&
                        raids.Find(a)!.Members[1].Inactive == (area == 2) && !held.IsCompleted, "825实际推进修订，首帧仍被阻塞");
                    if (leave) raids.Publish(raids.Leave(a, a.Character)!);
                }
                finally { stream.Release.TrySetResult(); }
                await pump.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
                a.Session.RaidNoticeArrived = null;
                a.Session.RaidRecordNoticeArrived = null;
                a.Session.PreyWaitingLocationsArrived = null;
                var frames = stream.Frames.Where(f => TcpPeer.U16(f, 1) is 590 or 591 or 664 or 1361).ToArray();
                if (leave)
                {
                    That(frames.Length == 0 && !slowStop.IsCancellationRequested, "发起人已退团，旧名册、ACK664和地点一起跳过，不断线");
                    break;
                }
                var latest = raids.Find(a)!;
                if (area == 2)
                {
                    That(frames.Take(4).Select(f => TcpPeer.U16(f, 1)).SequenceEqual(new ushort[] { 590, 591, 591, 664 }) &&
                        frames.Count(f => TcpPeer.U16(f, 1) == 664) == 1, "首份590、591 op2/op3实写后才有唯一ACK664");
                    Bytes(frames[0][16..], RaidProjection.List(latest), "首份列表保留最新标题");
                    Bytes(frames[1][16..], RaidProjection.Record(latest), "首份op2按最新团记录写出");
                    Bytes(frames[2][16..], RaidPackets.OpenWithSquads(latest.Key, RaidProjection.Members(latest),
                        preyPositions: RaidProjection.PreyPositions(latest), profiles: RaidProjection.Profiles(latest, null)), "首份op3含最新编队");
                    Bytes(frames[3][16..], RaidPackets.CreateSuccess(latest.Key), "ACK664对应同一团号");
                    That(!revise || latest.Title == "Revised" && latest.Members[1].PreyPosition == 21, "670改名、669编队实际生效");
                }
                var info = frames.Single(f => TcpPeer.U16(f, 1) == 1361)[16..];
                var profiles = RaidProjection.Profiles(latest, null);
                That(profiles[b.Character].PreyLocation == area, "当前成员地点与进出方向一致");
                Bytes(info, RaidPackets.Information(2, latest.Key, latest.TitleBytes, 3, a.Character, profiles[a.Character].Name,
                    RaidProjection.Members(latest), recruitRoles: latest.RecruitRoles, preyPositions: RaidProjection.PreyPositions(latest),
                    profiles: profiles), "825后仍有唯一1361 mode2，地点、标题与编队一致");
            }
            a.Session.End(); b.Session.End();
        }
        try
        {
            SlowRecruitingAsync(20).GetAwaiter().GetResult();
            SlowRecruitingAsync(22, revise: true).GetAwaiter().GetResult();
            SlowRecruitingAsync(24, leave: true).GetAwaiter().GetResult();
            var actors = Enumerable.Range(0, 12).Select(index => Login(index, true)).ToArray();
            var leader = actors[0];
            That(raids.Create(leader, 3, "PreyRejoin", "PreyRejoin"u8.ToArray(), 12, 1) is not null, "真实目录创建十二人普通团");
            foreach (var actor in actors.Skip(1))
            {
                raids.Invite(leader, actor, 0);
                That(raids.Respond(actor, leader.Character, true).Accepted, "原目录邀请加入普通团");
            }
            for (int index = 0; index < actors.Length; index++)
                That(raids.AssignPrey(leader, actors[index].Character, checked((byte)((index / 4 + 1) * 10 + index % 4 + 1))) is not null,
                    "三队四人沿原生座次编队");
            StartPartialAsync(leader).GetAwaiter().GetResult();
            var battle = leader.Session.CurrentRaidBattle(leader)!;
            That(actors.All(actor => ReferenceEquals(actor.Session.CurrentRaidBattle(actor), battle) &&
                actor.Session.Selected!.Inventory.Items.Where(item => item.Core.ItemId == script.EntryCost!.ItemId).Sum(item => item.Core.Count) == 1),
                "缺图普通开团仍为十二名成员分别扣原门票并绑定同一真实Battle");
            using (var db = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False"))
            {
                db.Open(); using var count = db.CreateCommand();
                count.CommandText = "SELECT count(*) FROM character_raid_runs WHERE raid_type=3 AND instance_id=$instance";
                count.Parameters.AddWithValue("$instance", battle.Instance.ToString("N"));
                That(Convert.ToInt32(count.ExecuteScalar()) == 12, "十二份费用与同实例生命周期已提交，非仅提前成功回复");
            }
            PreyTeamPhaseReturnTests.RunMembers(script, actors, rewards.CreateTeam(false, false, _ => 0));
            var original = raids.Find(leader)!;
            Bytes(RaidProjection.SearchSnapshot(raids.CrossList(3)).Body, new byte[12], "默认招募目录排除已开战团");
            var active = RaidProjection.SearchSnapshot(raids.CrossList(3), recruitingOnly: false).Body;
            That(TcpPeer.U32(active) == 1 && TcpPeer.U32(active, 8) == 1 && TcpPeer.U32(active, 12) == original.Key &&
                active[21 + original.TitleBytes.Length] == RaidProjection.DisplayState(original, battle.View) &&
                active[21 + original.TitleBytes.Length] != 0, "取消勾选后返回原团真实战斗状态");
            That(!parties.SetInformation(leader.Session, 0, PartySettings.Default).Accepted &&
                !parties.Invite(leader.Session, actors[1].Session, 0).Accepted, "普雷待机空间只能自动拼队");
            That(actors.All(actor => parties.Current(actor.Session) is null), "开团保留全局编队标记，不据此建立实际Party");
            That(battle is { Kind: RaidKind.Prey, PreyGuide: false, SupportsLukeRejoin: true } && battle.LukeRejoinWindow == TimeSpan.FromSeconds(7),
                "普通重返使用当前资源窗口且战场模式明确");
            var service = new AntonRaidDungeonService(raids, parties, team.EntryCatalog!, true, RaidKind.Prey, team.EntryCatalog);
            That(battle.ExpireLukeTimer(battle.Instance, new(9000, 0), battle.View.TimerGenerations[new(9000, 0)]) is not null,
                "圣地竞争使用原普通攻坚准备期结束事件");
            var contenders = actors.Skip(10).ToArray();
            foreach (var actor in contenders)
                foreach (byte area in new byte[] { 3, 4 })
                {
                    var from = actor.Session.Selected!.Position;
                    var point = resources.Towns.Spawn(new(59, area, 0, 0), new HashSet<int> { 8935 })!;
                    That(actor.Session.Travel(new(59, area, point.X, point.Y, 5, 59, from.Area, 0)), "两名独立成员在左侧就绪");
                }
            Game.Dungeons.PartyDungeonNotice[] Select(RaidActor actor) => service.Select(actor.Session, 4997,
                service.CapturePreySoloScene(actor.Session), out _);
            using var ready = new Barrier(2);
            var race = contenders.Select(actor => Task.Run(() =>
            {
                if (!ready.SignalAndWait(TimeSpan.FromSeconds(5))) throw new TimeoutException("圣地竞争屏障超时");
                return Select(actor);
            })).ToArray();
            var results = Task.WhenAll(race).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            int winner = Array.FindIndex(results, rows => rows.Length == 1);
            That(winner >= 0 && results[1 - winner].Length == 0, "两个独立队同时选同一圣地仅一方成功");
            var first = contenders[winner].Session;
            var replacement = Select(contenders[winner]);
            first.CancelRaidDungeonSelection(results[winner]);
            That(replacement.Length == 1 && Select(contenders[1 - winner]).Length == 0, "迟到的失败撤销不能释放同队重选后的新回执");
            first.CancelRaidDungeonSelection(replacement);
            var recovered = Select(contenders[1 - winner]);
            That(recovered.Length == 1, "本次入图失败撤销后另一队立即可选");
            contenders[1 - winner].Session.CancelRaidDungeonSelection(recovered);
            That(Select(actors[11]).Length == 1, "断线前最后一个角色持有圣地选择");
            Reject<InvalidOperationException>(() => AccountOwners.Lease.TryExecuteLukeDisconnect(
                actors.Select(actor => (actor.Owner, actor.Character)).ToArray(), static () => true, out _),
                "普通普雷十二人支持不扩大原卢克八人入口");
            string originalInventory = JsonSerializer.Serialize(repository.LoadCharacter(actors[11].Owner, 0)!.Inventory);
            AntonRaidDisconnectFact fact;
            using (var held = new ManualResetEventSlim()) using (var release = new ManualResetEventSlim())
            {
                var blocker = Task.Run(() => actors[1].Owner.Execute(() =>
                { held.Set(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("普雷队友owner占用夹具超时"); return true; }));
                Task<AntonRaidDisconnectFact>? cleanup = null;
                try
                {
                    That(held.Wait(TimeSpan.FromSeconds(5)), "真实队友线程已持owner，通过同步信号确认占用");
                    cleanup = Task.Run(() => Disconnect(actors[11]));
                    That(cleanup.Wait(TimeSpan.FromSeconds(5)) && !release.IsSet && !actors[11].Owner.IsCurrent,
                        "队友owner未释放时仍完成捕获、本人Session清理及原预约登记");
                    fact = cleanup.GetAwaiter().GetResult();
                }
                finally
                {
                    release.Set();
                    Task.WhenAll(new Task?[] { blocker, cleanup }.OfType<Task>()).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                }
            }
            That(Select(actors[10]).Length == 1 && actors[10].Session.ReturnFromDungeonSelection() is not null,
                "原选图者断线后不等重返到期，另一队立即可选并取消");
            That(fact.Slot == 11 && fact.Squad == 3 && fact.Luke is { PreyPosition: 34, Window.TotalSeconds: 7 },
                "最高成员槽和第三队第四座精确冻结");
            var fresh = Login(11, false);
            string saved = JsonSerializer.Serialize(repository.LoadCharacter(fresh.Owner, 0));
            var selected = fresh.Session.Selected;
            That(recovery.CanNotice(fresh) && !Restore(fresh, original.Key + 1).Accepted &&
                !Restore(fresh with { Channel = new(2, 43) }, original.Key).Accepted,
                "仅原key及原频道可恢复，原生通知资格由同一候选提供");
            var restored = Restore(fresh, original.Key);
            That(restored.Accepted && restored.Raid!.Members.Single(member => member.Actor == fresh) is
                { Slot: 11, Squad: 3, PreyPosition: 34 } && restored.Party is null && parties.Current(fresh.Session) is null,
                "无实际Party也可重返同团并保留原编队标记和座次，不自动创建队伍");
            That(ReferenceEquals(fresh.Session.CurrentRaidBattle(fresh), battle) &&
                ReferenceEquals(fresh.Session.Selected, selected) && JsonSerializer.Serialize(repository.LoadCharacter(fresh.Owner, 0)) == saved,
                "恢复同一Battle，不写票、角色资产或新实例");
            That(JsonSerializer.Serialize(repository.LoadCharacter(fresh.Owner, 0)!.Inventory) == originalInventory,
                "队友owner忙时的断线、重登及重返仍保持开团后的原门票和完整库存");
            That(!records.HasLukeParty(original.Key), "已绑定普通成员不再持离线预约，主动离团不能永久保留空团");
            long revision = battle.View.Revision;
            That(Restore(fresh, original.Key).Reason == "already-bound" && battle.View.Revision == revision,
                "重复重返不更改战况或重新扣费");
            raids.RemoveSession(actors[11].Session, actors[11].Epoch);
            That(raids.Find(fresh)?.Members.Length == 12, "旧连接迟到收尾不能移除重返后的新成员");
            actors[11] = fresh;
            foreach (var actor in actors.Reverse()) Disconnect(actor);
            That(raids.Find(original.Key, original.Channel) is { Members.IsEmpty: true }, "全团离线保留原普通团和Battle");
            Bytes(RaidProjection.SearchSnapshot(raids.CrossList(3), recruitingOnly: false, offset: 33).Body, new byte[12],
                "保留空团先于计数分页排除，偏移钳制到零且不构造缺队长的行");
            clock.Advance(6);
            var returning = Login(0, false);
            That(Restore(returning, original.Key).Accepted && ReferenceEquals(returning.Session.CurrentRaidBattle(returning), battle),
                "资源窗口截止前可从空团恢复同一实例");
            clock.Advance(1);
            That(records.Peek(returning.Character) is { LukeDeadlineAnchor: null } && Restore(returning, original.Key).Reason == "already-bound" &&
                records.Peek(actors[1].Character) is null,
                "原截止到达时已绑定成员保留，其余过期候选被裁剪");
            var final = Disconnect(returning);
            clock.Advance(7);
            That(records.Peek(final.Character) is null && raids.Find(original.Key, original.Channel) is null,
                "再次断线按新窗口计时，截止后空团不能借旧key复活");
            var guide = new AntonRaidBattle(loaded.Script, kind: RaidKind.Prey);
            That(!guide.SupportsLukeRejoin, "普通重返能力不扩展现有单人引导");
            // 复用已释放的六个原角色及剩余门票；独立新团不改变上方重返窗口和旧实例断言。
            var waitingActors = Enumerable.Range(0, 6).Select(index => Login(index, false)).ToArray();
            var waitingLeader = waitingActors[0];
            That(raids.Create(waitingLeader, 3, "PreyWaiting", "PreyWaiting"u8.ToArray(), 12, 1) is not null,
                "终局等待区回归复用原SQLite角色创建独立普通团");
            foreach (var actor in waitingActors.Skip(1))
            {
                raids.Invite(waitingLeader, actor, 0);
                That(raids.Respond(actor, waitingLeader.Character, true).Accepted, "终局等待区回归登记原角色");
            }
            for (int index = 0; index < waitingActors.Length; index++)
                That(raids.AssignPrey(waitingLeader, waitingActors[index].Character,
                    checked((byte)((index / 4 + 1) * 10 + index % 4 + 1))) is not null, "终局等待区回归冻结合法整局标记");
            StartPartialAsync(waitingLeader).GetAwaiter().GetResult();
            PreyTeamPhaseReturnTests.RunWaiting(script, waitingActors, waitingLeader.Session.CurrentRaidBattle(waitingLeader)!,
                start, raids, parties, repository, resources.Towns, databasePath);
            MergeBeforeHandlerAsync(service).GetAwaiter().GetResult();
            MergeBeforeHandlerAsync(service, afterRead: true).GetAwaiter().GetResult();
            MergeBeforeHandlerAsync(service, afterRead: true, legacy: true).GetAwaiter().GetResult();
            Console.WriteLine($"PASS {Count - before} 普雷普通重返领域与真实开团事务断言");
        }
        finally
        {
            foreach (var session in sessions) session.End();
            foreach (var lease in leases) lease.Dispose();
        }
    }
}
