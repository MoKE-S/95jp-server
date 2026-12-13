using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 复用已建立的十二个当前角色，单独验证领域屏障；清图及存储回执是显式合成输入。
internal static class PreyTeamPhaseReturnTests
{
    internal static void RunMembers(RaidScript script, RaidActor[] actors, LukeRaidCompletionPolicy completion)
    {
        int before = Count;
        That(actors.Length == 12, "普通阶段屏障覆盖完整十二人名册");
        var battle = new AntonRaidBattle(script, kind: RaidKind.Prey, completion: completion, preyGuide: false);
        foreach (var actor in actors) That(battle.JoinStart(actor), "阶段屏障登记当前普通成员");
        var notices = new List<RaidClearAnnouncement>();
        battle.ConfigureClearAnnouncement(new(1, 3, "Prey Team", "Prey Team"u8.ToArray(), actors[0].Channel,
            actors[0].Character, actors.Select(actor => new RaidMember(actor, 0)).ToImmutableArray(), 12, 1), notices.Add);
        Prepare(battle);
        var sanctuary = script.Phases[0].Dungeons.Where(row => Type(row) == "sanctuary").ToArray();
        int tower = script.Phases[0].Dungeons.First(row => Type(row) == "magic tower").Id;
        var other = Enter(battle, actors[11], tower, 3);
        var completed = new List<(RaidActor Actor, DungeonRunIdentity Identity)>();
        foreach (var dungeon in sanctuary)
        {
            var run = Enter(battle, actors[0], dungeon.Id, 1);
            completed.Add(run);
            var fact = new DungeonClearFact(run.Identity, checked((uint)dungeon.Id), [Guid.NewGuid()])
                { ClearMap = new DungeonMap("boss", new(0, 0), 77, "fixture/prey-phase-return.map") };
            That(battle.CompletePreyDungeon([(run.Actor, fact)]) is not null, "正式绑定Run的合成清图事实推进圣地");
            if (dungeon != sanctuary[^1]) battle.ReleaseDungeon(run.Actor, run.Identity.InstanceId);
        }
        var last = completed[^1];
        var candidate = battle.PendingLukeSettlement()!;
        That(candidate is { Members.Length: 12 } && battle.HasPendingTransition && battle.View.State == AntonRaidBattleState.Fighting,
            "四圣地完成密封十二人资格，仍等待原魔塔与末图Run退出");
        That(!battle.RequiresLukeCompletedPhaseReturn(actors[11], battle.Instance, 0), "资格未提交前不自动退出其他队的原Run");
        long revision = battle.View.Revision;
        var accepted = CommitDomainOnly(battle, candidate);
        battle.PublishClearAnnouncement();
        That(notices.Count == 0, "十二人普通普雷一阶段不发完整通关公告");
        That(accepted is not null && battle.View.Revision > revision &&
            battle.RequiresLukeCompletedPhaseReturn(actors[11], battle.Instance, 0),
            "资格提交后发布新的退场view，进行中的其他小队可进入既有退出执行器");
        battle.ReleaseDungeon(last.Actor, last.Identity.InstanceId);
        That(battle.HasPendingTransition && battle.RequiresLukeCompletedPhaseReturn(actors[11], battle.Instance, 0),
            "最后圣地退出不能跳过仍在魔塔的原队伍");
        battle.ReleaseDungeon(other.Actor, other.Identity.InstanceId);
        That(!battle.HasPendingTransition && battle.View.State == AntonRaidBattleState.Reward && battle.View.Phase == 0,
            "所有原Run退出后才显示已提交的一阶段奖励，不无限停留pending");

        foreach (var offer in candidate.RewardsFor(actors[0].Character).Offers)
            battle.ConfirmReward(actors[0], new(battle.Instance, 0, offer.Kind, offer.Card, actors[0].Character,
                completion.Source, offer.Grants, false, candidate.Week) { RaidType = RaidKind.Prey });
        That(battle.AdvanceAfterRewards(battle.Instance, battle.View.Revision) is not null && battle.View.Phase == 1,
            "真实领域领奖确认后可继续第二阶段");
        int nextDungeon = script.Phases[1].Dungeons.Single(row => Type(row) == "boss").Id;
        var next = Enter(battle, actors[0], nextDungeon, 1);
        var unfinished = Enter(battle, actors[11], script.Phases[1].Dungeons
            .First(row => row.InitialState == RaidDungeonState.Open && row.Id != nextDungeon).Id, 3);
        That(!battle.RequiresLukeCompletedPhaseReturn(actors[0], battle.Instance, 0) &&
            battle.ReleaseDungeon(actors[0], last.Identity.InstanceId) is null,
            "旧阶段回调和旧Run释放不能退出新阶段新Run");

        // 共享HP归零是明确的规则输入，只测试终局资格/退出屏障，不声称模拟真实Boss伤害。
        That(battle.SetMechanism(battle.Instance, battle.View.Revision, "[isys hp]", 0) is not null,
            "终阶段规则接收合成HP归零输入");
        var final = battle.PendingLukeSettlement()!;
        That(final is { FinalPhase: true, Members.Length: 12 } &&
            !battle.RequiresLukeCompletedPhaseReturn(actors[0], battle.Instance, 1), "终局同样等待阶段资格提交");
        battle.PublishClearAnnouncement();
        That(notices.Count == 0, "普雷终局候选尚未确认时不公告");
        That(CommitDomainOnly(battle, final) is not null && actors.All(actor =>
                battle.RequiresLukeCompletedPhaseReturn(actor, battle.Instance, 1) &&
                battle.LukeEligibility(actor.Character, 1) is { Eligible: false }),
            "终局已提交后全体十二人均须返回，零贡献、奖励不合格及无Run成员不被过滤");
        Parallel.For(0, 12, _ => battle.PublishClearAnnouncement());
        That(notices is [{ Kind: RaidKind.Prey, GuideRecipient: null }] && notices[0].Event == final.Event,
            "十二名成员重复触发仍只有一条最终公告，未领奖及旧Run未退出不延迟播报");
        battle.ReleaseDungeon(next.Actor, next.Identity.InstanceId);
        That(battle.HasPendingTransition && battle.RequiresLukeCompletedPhaseReturn(unfinished.Actor, battle.Instance, 1),
            "本体队退出不能跳过另一队未清图的支援Run");
        battle.ReleaseDungeon(unfinished.Actor, unfinished.Identity.InstanceId);
        That(!battle.HasPendingTransition && battle.View.State == AntonRaidBattleState.Reward &&
            actors.All(actor => battle.LukeEligibility(actor.Character, 1) is { Eligible: false }),
            "无合格终局奖励的合成成员退出原Run后仍等待本人CG，不伪造领奖义务");
        foreach (var actor in actors)
            That(battle.CompletePreyMovie(actor, battle.View), "十二名原成员各自确认终局CG结束");
        That(battle.AdvanceAfterRewards(battle.Instance, battle.View.Revision) is not null &&
            battle.View.State == AntonRaidBattleState.Completed,
            "无领奖义务且全员CG结束后完成原终局");

        var failure = new AntonRaidBattle(script, kind: RaidKind.Prey, completion: completion, preyGuide: false);
        foreach (var actor in actors) failure.JoinStart(actor);
        Prepare(failure);
        var active = Enter(failure, actors[0], tower, 1);
        failure.SetMechanism(failure.Instance, failure.View.Revision, "[slenikon hp]", 1);
        failure.ExpireLukeTimer(failure.Instance, new(9001, 0), failure.View.TimerGenerations[new(9001, 0)]);
        That(failure.View.PhaseExpired && failure.View.PreyExpelledRuns.Contains(active.Identity.InstanceId) &&
            failure.PendingLukeSettlement() is null && !failure.RequiresLukeCompletedPhaseReturn(actors[0], failure.Instance, 0),
            "船体失败沿既有过期/指定Run退场，不密封成功资格或误用成功奖励屏障");
        Console.WriteLine($"PASS {Count - before} 普雷普通十二人阶段资格与多队退出领域断言");
    }

    // 复用已有SQLite和选角会话；阶段清图/资格为显式领域输入，位置和临时Party使用正式业务入口。
    internal static void RunWaiting(RaidScript script, RaidActor[] actors, AntonRaidBattle battle, AntonRaidStart start,
        RaidRegistry raids, PartyService parties, CharacterRepository repository, TownCatalog towns, string database)
    {
        int before = Count;
        var completedQuests = new HashSet<int> { 8935 };
        var crew = actors.Skip(1).Take(4).ToArray();
        foreach (var actor in crew) Move(actor, 3);
        foreach (var actor in crew.Take(2)) { Move(actor, 4); Update(actor); }
        Prepare(battle);
        LateBoardingAsync().GetAwaiter().GetResult();
        int extended = BoardingAcrossArrivalAsync(3).GetAwaiter().GetResult();
        int formed = BoardingAcrossArrivalAsync(2).GetAwaiter().GetResult();
        That(extended == 1 && formed == 1, $"准时并队跨到站只派发一次：双人增员 calls={extended}，单人首次成队 calls={formed}");
        // 将已提交的回甲板通知留到阶段屏障内处理，覆盖先后退出的四名成员。
        foreach (var actor in crew) { Move(actor, 4); Update(actor); }
        var original = parties.Current(crew[0].Session)!;
        That(original is { Members.Length: 4, PreyBoardingArea: 4 }, "首阶段四人共用真实左侧队伍");
        foreach (var actor in crew) Move(actor, 3);
        foreach (var dungeon in script.Phases[0].Dungeons.Where(row => Type(row) == "sanctuary"))
        {
            var run = Enter(battle, actors[0], dungeon.Id, 1);
            var fact = new DungeonClearFact(run.Identity, checked((uint)dungeon.Id), [Guid.NewGuid()])
                { ClearMap = new DungeonMap("boss", new(0, 0), 77, "fixture/prey-waiting.map") };
            That(battle.CompletePreyDungeon([(run.Actor, fact)]) is not null, "等待区用例沿原Run登记合成首阶段清图");
            if (battle.HasPendingTransition)
            {
                Update(crew[0], original.Members[0]);
                That(parties.Current(crew[0].Session) is null && parties.Current(crew[1].Session) is { Members.Length: 3 } &&
                    crew[0].Session.CapturePreyBoarding() is null, "末图Run仍在场时仅清理返场者，不重开登船资格");
            }
            battle.ReleaseDungeon(run.Actor, run.Identity.InstanceId);
        }
        var first = battle.PendingLukeSettlement()!;
        CommitDomainOnly(battle, first);
        That(battle.View.State == AntonRaidBattleState.Reward && parties.Current(crew[1].Session) is { Members.Length: 3 },
            "进入Reward前已在pendingTransition移除首名返场者");
        for (int i = 1; i < crew.Length; i++) Update(crew[i], original.Members[i]);
        That(crew.All(actor => parties.Current(actor.Session) is null), "Reward期间退完旧队，末人不残留");
        foreach (var offer in first.RewardsFor(actors[0].Character).Offers)
            battle.ConfirmReward(actors[0], new(battle.Instance, 0, offer.Kind, offer.Card, actors[0].Character,
                first.RewardsFor(actors[0].Character).Source, offer.Grants, false, first.Week) { RaidType = RaidKind.Prey });
        That(battle.AdvanceAfterRewards(battle.Instance, battle.View.Revision) is not null && battle.View.Phase == 1,
            "等待区用例沿原阶段屏障进入P1，不改变原PVF或入场门禁");
        Move(actors[0], 3);
        foreach (var actor in crew) { Move(actor, 4); Update(actor); }
        foreach (byte side in new byte[] { 5, 4 })
        {
            var old = parties.Current(crew[0].Session)!;
            var delayed = new List<PartyNotice>();
            for (int i = 0; i < crew.Length; i++)
            {
                // 故意漏掉中间区回调；只让抵达对侧的成员自行退出，不整体改旧队侧区。
                Move(crew[i], 3);
                Move(crew[i], side);
                delayed.AddRange(Update(crew[i]));
                var current = parties.Current(crew[i].Session);
                That(i == 0 ? current is null : current is { Leader: 0 } && current.Id != old.Id &&
                    current.PreyBoardingArea == side && current.Members.Select(m => m.Actor.Character.Id)
                        .SequenceEqual(crew.Take(i + 1).Select(a => a.Character)), "分批换侧严格按到达顺序组队，首人不建队");
                if (i < 2) That(parties.Current(crew[^1].Session) is { } rest && rest.Id == old.Id &&
                    rest.PreyBoardingArea == old.PreyBoardingArea && rest.Members.Length == 3 - i, "未移动成员仍属原侧区");
            }
            That(delayed.Any(n => n.Kind == PartyNoticeKind.Removed) && delayed.Where(n => n.Kind == PartyNoticeKind.Removed)
                .All(n => n.Guard?.Invoke() == false), "慢写泵中旧拆队帧不可清掉新队");
        }
        var fresh = parties.Current(crew[0].Session)!;
        Move(crew[0], 3);
        var captain = fresh.Members[0];
        var stale = captain with { Actor = captain.Actor with { Epoch = captain.Actor.Epoch - 1 } };
        That(Update(crew[0], stale).Length == 0 && ReferenceEquals(parties.Current(crew[0].Session), fresh),
            "旧选角代次的返场者不能移除当前角色");
        That(Update(crew[0], original.Members[0]).Length == 0 && ReferenceEquals(parties.Current(crew[0].Session), fresh),
            "同一攻坚同一选角的旧退场回调不能拆新队");
        SlowRemovalAsync().GetAwaiter().GetResult();
        foreach (var actor in crew.Skip(1)) { Move(actor, 3); Update(actor); }
        foreach (var (actor, area) in actors.Take(4).Select((actor, index) => (actor, area: index < 2 ? (byte)4 : (byte)5)))
        {
            Move(actor, area);
            parties.Publish(parties.UpdatePreyBoardingAsync(actor.Session).GetAwaiter().GetResult());
        }
        var left = parties.Current(actors[0].Session)!;
        var right = parties.Current(actors[2].Session)!;
        That(left is { Members.Length: 2, PreyBoardingArea: 4 } && right is { Members.Length: 2, PreyBoardingArea: 5 } && left.Id != right.Id &&
            actors.All(actor => actor.Session.PartyDungeon is null) && actors[4].Session.Selected!.Position.Area == 3 &&
            actors[5].Session.Selected!.Position.Area == 2, "左右各两名实际玩家组成真实临时Party，另有甲板闲置与已在备战区成员");
        var roster = raids.Find(actors[0])!;
        var originalReturns = actors.Select(actor => actor.Session.Selected!.Return).ToArray();
        string inventory = Inventory(), ledger = Ledger();
        battle.SetMechanism(battle.Instance, battle.View.Revision, "[isys hp]", 0);
        var final = battle.PendingLukeSettlement()!;
        CommitDomainOnly(battle, final);
        That(final.FinalPhase && final.Members.All(member => member.CommittedRuns == 0) && actors.All(actor =>
                battle.LukeEligibility(actor.Character, 1) is { Eligible: false } &&
                battle.RequiresLukeCompletedPhaseReturn(actor, battle.Instance, 1)),
            "末阶段零贡献和无领奖资格仍为原攻坚在线成员签发返回条件");
        Sql($"CREATE TRIGGER prey_waiting_failure BEFORE UPDATE ON characters WHEN NEW.id={actors[0].Character} AND NEW.area=2 BEGIN SELECT RAISE(ABORT,'prey waiting rollback'); END");
        string failedSnapshot = ClientSettingsSnapshots.Capture(database, true);
        var selected = actors[0].Session.Selected;
        That(start.ReturnPreyWaiting(actors[0], Guid.NewGuid(), completedPhase: true) is null,
            "错误实例不能借终局等待区入口提交位置或解除临时Party");
        Reject<SqliteException>(() => start.ReturnPreyWaiting(actors[0], battle.Instance, completedPhase: true),
            "等待区位置提交失败传回原SQL错误");
        That(ClientSettingsSnapshots.Capture(database, true) == failedSnapshot && ReferenceEquals(actors[0].Session.Selected, selected) &&
            ReferenceEquals(parties.Current(actors[0].Session), left) && ReferenceEquals(parties.Current(actors[1].Session), left) &&
            ReferenceEquals(parties.Current(actors[2].Session), right),
            "位置SQL失败保留全部数据库、Selected及左右临时Party，不提前解除其他成员");
        Sql("DROP TRIGGER prey_waiting_failure");
        foreach (var actor in actors)
            That(start.ReturnPreyWaiting(actor, battle.Instance, completedPhase: true) is { Character.Position.Town: 59, Character.Position.Area: 2 },
                "原调用重试及其余无Run成员均提交到同一内侧备战区");
        That(actors.All(actor => parties.Current(actor.Session) is null &&
                repository.LoadCharacter(actor.Owner, 0)!.Position is { Town: 59, Area: 2 }) &&
            Inventory() == inventory && Ledger() == ledger && actors.Select((actor, index) => actor.Session.Selected!.Return == originalReturns[index]).All(same => same),
            "左右临时Party全部解除且持久位置均为59/2，原库存、费用生命周期及外部Return保持");
        var kept = raids.Find(actors[0])!;
        That(kept.Key == roster.Key && kept.Started?.InstanceId == battle.Instance && kept.Members.Length == roster.Members.Length &&
            roster.Members.All(member => kept.Members.Single(row => row.Actor == member.Actor).PreyPosition == member.PreyPosition),
            "最终等待区收尾保留原攻坚队、全员及整局分队标记");
        string saved = ClientSettingsSnapshots.Capture(database, true);
        That(start.ReturnPreyWaiting(actors[0], battle.Instance, completedPhase: true) is not null &&
            ClientSettingsSnapshots.Capture(database, true) == saved, "同一终局重复等待区提交幂等，不重写位置或资产");
        Console.WriteLine($"PASS {Count - before} 普雷终局无Run全员返回、真实临时Party与位置SQL回滚断言");

        PartyNotice[] Update(RaidActor actor, PartyMember? returning = null) =>
            parties.UpdatePreyBoardingAsync(actor.Session, returning: returning).GetAwaiter().GetResult();

        async Task LateBoardingAsync()
        {
            var first = parties.Current(crew[0].Session)!;
            var station = battle.View;
            That(first is { Members.Length: 2 } && battle.CapturePreyLanding(station, 4)?.Arrival.FromArea == 301,
                "首站换代时原两人已在左侧成队");
            Move(crew[2], 4);
            Update(crew[2]);
            That(ReferenceEquals(parties.Current(crew[0].Session), first) && parties.Current(crew[2].Session) is null,
                "换代后广播前的迟到者不能挤入原队");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var stream = new MemoryStream();
            await using var sender = new GameConnectionSender(crew[0].Owner, stream, stop, 0, (_, _, _, _, _) => { });
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, stop), crew[0].Owner, crew[0].Session, sender);
            var landed = new List<PartySnapshot>();
            Task<PreyLandingDispatch> Land(AntonRaidBattleView view, RaidActor actor)
            {
                var party = parties.Current(actor.Session)!;
                var members = party.Members.Select(m => crew.Single(a => a.Session == m.Actor.Session)).ToArray();
                var landing = battle.CapturePreyLanding(view, 4)!;
                var run = Guid.NewGuid();
                using var reservation = battle.ReserveDungeon(new(battle.Instance, 0, 0, RaidKind.Prey)
                    { PreyGuide = false, PreyPartyId = party.Id }, (uint)landing.Dungeon,
                    members.Select(a => (a, new DungeonRunIdentity(a.Character, 0, 1, run, 1))).ToArray(), landing: landing);
                reservation!.Install();
                foreach (var a in members) battle.ReleaseDungeon(a, run);
                landed.Add(party);
                return Task.FromResult(PreyLandingDispatch.Done);
            }
            await using var projection = new PreyBoardingProjection(context, Land);
            await first.Commands.WaitAsync(stop.Token);
            try
            {
                projection.Notice(station, crew[0]);
                That(!projection.Completion.IsCompleted, "首站已签发，原队门禁尚未放行");
                Move(crew[3], 4);
                await parties.UpdatePreyBoardingAsync(crew[3].Session, stop.Token);
                That(ReferenceEquals(parties.Current(crew[0].Session), first) &&
                    parties.Current(crew[2].Session) is { Members.Length: 2 } late && late.Id != first.Id,
                    "门禁前迟到者只和迟到同伴成队，不换原队快照");
            }
            finally { first.Commands.Release(); }
            await projection.Completion.WaitAsync(stop.Token);
            using var otherStream = new MemoryStream();
            await using var otherSender = new GameConnectionSender(crew[2].Owner, otherStream, stop, 0, (_, _, _, _, _) => { });
            var other = new GameConnectionContext(new(2, System.Net.IPAddress.Loopback, otherStream, stop), crew[2].Owner, crew[2].Session, otherSender);
            await using var delayed = new PreyBoardingProjection(other, Land);
            delayed.Notice(station, crew[2]);
            await delayed.Completion.WaitAsync(stop.Token);
            That(landed.Count == 1 && ReferenceEquals(landed[0], first) && crew.Skip(2).All(a => a.Session.Selected!.Position.Area == 4 &&
                !battle.WasOnBoard(battle.CapturePreyLandingArrival(station)!, a.Session.PreyBoardingOrder)),
                "原双人队仅降落一次，迟到两人留在左侧");
            var timer = new RaidTimer(1, 1000);
            battle.ExpireLukeTimer(battle.Instance, timer, battle.View.TimerGenerations[timer]);
            var next = battle.CapturePreyLandingArrival(battle.View)!;
            That(next.FromArea == 302 && crew.Skip(2).All(a => battle.WasOnBoard(next, a.Session.PreyBoardingOrder)),
                "下一站按新代次接纳迟到者，不必走回甲板");
            for (int step = 0; step < 3 && battle.CapturePreyLanding(battle.View, 4) is null; step++)
                battle.ExpireLukeTimer(battle.Instance, timer, battle.View.TimerGenerations[timer]);
            delayed.Notice(battle.View, crew[2]);
            await delayed.Completion.WaitAsync(stop.Token);
            That(landed.Count == 2 && ReferenceEquals(landed[1], parties.Current(crew[2].Session)),
                "下一处可降落左侧据点由迟到两人按原先后顺序安装Run");
            foreach (var a in crew) { Move(a, 3); Update(a); }
        }

        async Task<int> BoardingAcrossArrivalAsync(int count)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var group = crew.Take(count).ToArray();
            var leader = group[0];
            var joining = group[^1];
            foreach (var a in group[..^1]) { Move(a, 4); Update(a); }
            var original = parties.Current(leader.Session);
            That(count == 3 ? original is { Members.Length: 2 } : original is null, "增员前为双人队或单人待机");
            using var firstStream = new MemoryStream();
            using var lastStream = new MemoryStream();
            await using var firstSender = new GameConnectionSender(leader.Owner, firstStream, stop, 0, (_, _, _, _, _) => { });
            await using var lastSender = new GameConnectionSender(joining.Owner, lastStream, stop, 0, (_, _, _, _, _) => { });
            var first = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, firstStream, stop), leader.Owner, leader.Session, firstSender);
            var last = new GameConnectionContext(new(2, System.Net.IPAddress.Loopback, lastStream, stop), joining.Owner, joining.Session, lastSender);
            int calls = 0, installed = 0;
            Task<PreyLandingDispatch> Land(AntonRaidBattleView view, RaidActor actor)
            {
                Interlocked.Increment(ref calls);
                var party = parties.Current(actor.Session)!;
                var landing = battle.CapturePreyLanding(view, 4)!;
                if (actor != leader || first.DispatchGates?.Holds(first, party.Commands) != true ||
                    group.Any(a => a.Session.CommandGate.CurrentCount != 0) ||
                    !party.Members.Select(m => m.Actor.Session).SequenceEqual(group.Select(a => a.Session))) return Task.FromResult(PreyLandingDispatch.Done);
                var run = Guid.NewGuid();
                using var reservation = battle.ReserveDungeon(new(battle.Instance, 0, 0, RaidKind.Prey)
                    { PreyGuide = false, PreyPartyId = party.Id }, (uint)landing.Dungeon,
                    group.Select(a => (a, new DungeonRunIdentity(a.Character, 0, 1, run, 1))).ToArray(), landing: landing);
                reservation!.Install();
                installed++;
                foreach (var a in group) battle.ReleaseDungeon(a, run);
                return Task.FromResult(PreyLandingDispatch.Done);
            }
            await using var captain = new PreyBoardingProjection(first, Land);
            await using var solo = new PreyBoardingProjection(last, Land);
            // 已有队等原队门禁，首次成队等实例并队门禁；两份降落请求都等位置命令退出。
            var mergeGate = original?.Commands ?? battle.PreyBoardingCommands;
            await first.CommandGate.WaitAsync(stop.Token);
            await last.CommandGate.WaitAsync(stop.Token);
            try
            {
                await mergeGate.WaitAsync(stop.Token);
                Task<PartyNotice[]> merge;
                try
                {
                    Move(joining, 4);
                    merge = parties.UpdatePreyBoardingAsync(joining.Session, stop.Token);
                    That(!merge.IsCompleted, "位置已提交，准时并队尚未安装名册");
                    var timer = new RaidTimer(1, 1000);
                    for (int step = 0; step < 4; step++)
                    {
                        battle.ExpireLukeTimer(battle.Instance, timer, battle.View.TimerGenerations[timer]);
                        if (battle.CapturePreyLanding(battle.View, 4) is not null) break;
                    }
                    var station = battle.View;
                    var arrival = battle.CapturePreyLandingArrival(station)!;
                    That(group.All(a => battle.WasOnBoard(arrival, a.Session.PreyBoardingOrder)), "换代时全员均已准时落位");
                    captain.Notice(station, leader);
                    solo.Notice(station, joining);
                    That(!captain.Completion.IsCompleted && !solo.Completion.IsCompleted, "原队长及原单人都已签发请求");
                }
                finally { mergeGate.Release(); }
                await merge.WaitAsync(stop.Token);
                That(parties.Current(leader.Session)?.Members.Length == count, "降落取得连接门禁前合并名册已生效");
            }
            finally { last.CommandGate.Release(); first.CommandGate.Release(); }
            await Task.WhenAll(captain.Completion, solo.Completion).WaitAsync(stop.Token);
            captain.Notice(battle.View, leader);
            solo.Notice(battle.View, joining);
            await Task.WhenAll(captain.Completion, solo.Completion).WaitAsync(stop.Token);
            Console.WriteLine($"Prey boarding across arrival: members={count} calls={calls} installed={installed}");
            That(calls == installed, "只有实际队长持当前队伍和全员门禁安装Run");
            foreach (var a in group) { Move(a, 3); Update(a); }
            return calls;
        }

        async Task SlowRemovalAsync()
        {
            var removed = Update(crew[0], captain).Single(n => n.Kind == PartyNoticeKind.Removed);
            using var stream = new GameSenderBudgetTests.HeldStream();
            using var stop = new CancellationTokenSource();
            await using var sender = new GameConnectionSender(crew[0].Owner, stream, stop, 0, (_, _, _, _, _) => { });
            sender.Post(0, 26, [0], "barrier");
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                That(removed.Guard?.Invoke() == true && sender.TryPost(0, 9,
                    PartyPackets.Information(fresh.Id, 2, 42, [], 0, true), "old_removal", removed.Guard),
                    "原拆队通知在重新成队前仍有效并已入写泵");
                Move(crew[0], 4);
                Update(crew[0]);
                That(parties.Current(crew[0].Session) is { Members.Length: 4 } joined &&
                    joined.Members[^1].Actor.Character.Id == crew[0].Character, "重回同侧按新到达顺序追加");
            }
            finally { stream.Release.TrySetResult(); }
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            That(stream.Frames.Count == 1 && !stop.IsCancellationRequested, "慢写泵跳过旧拆队帧，不断开连接");
            Move(crew[0], 3);
            Update(crew[0]);
        }

        void Move(RaidActor actor, byte area)
        {
            var from = actor.Session.Selected!.Position;
            var target = towns.Entrance(from, new(59, area, 0, 0), completedQuests) ??
                towns.Spawn(new(59, area, 0, 0), completedQuests)!;
            That(actor.Session.Travel(new(target.Town, target.Area, target.X, target.Y, 5, from.Town, from.Area, 0)),
                "临时Party用例沿真实普雷城镇路由提交位置");
        }
        string Inventory() => JsonSerializer.Serialize(actors.Select(actor => repository.LoadCharacter(actor.Owner, 0)!.Inventory));
        string Ledger()
        {
            using var db = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
            db.Open(); using var command = db.CreateCommand();
            command.CommandText = "SELECT * FROM character_raid_runs ORDER BY character_id,instance_id";
            using var reader = command.ExecuteReader(); var rows = new List<object[]>();
            while (reader.Read()) { var row = new object[reader.FieldCount]; reader.GetValues(row); rows.Add(row); }
            return JsonSerializer.Serialize(rows);
        }
        void Sql(string text)
        {
            using var db = new SqliteConnection($"Data Source={database};Pooling=False");
            db.Open(); using var command = db.CreateCommand(); command.CommandText = text; command.ExecuteNonQuery();
        }
    }

    static string? Type(RaidDungeon dungeon) => dungeon.Declarations.FirstOrDefault(row => row.Tag == "[type]")?.Values.FirstOrDefault()?.Text;

    static void Prepare(AntonRaidBattle battle) => That(battle.ExpireLukeTimer(battle.Instance, new(9000, 0),
        battle.View.TimerGenerations[new(9000, 0)]) is not null, "完成普通准备期");

    static (RaidActor Actor, DungeonRunIdentity Identity) Enter(AntonRaidBattle battle, RaidActor actor, int dungeon, int partyId)
    {
        var identity = new DungeonRunIdentity(actor.Character, 0, 1, Guid.NewGuid(), 1);
        using var reservation = battle.ReserveDungeon(new(battle.Instance, battle.View.Phase, 0, RaidKind.Prey)
            { PreyGuide = false, PreyPartyId = checked((ushort)partyId) },
            checked((uint)dungeon), [(actor, identity)]);
        That(reservation is not null, "合成Run保留本Battle、阶段、实际队伍及唯一实例身份");
        reservation!.Install();
        return (actor, identity);
    }

    static AntonRaidBattleChange? CommitDomainOnly(AntonRaidBattle battle, AntonRaidBattle.LukePhaseSettlement candidate) =>
        battle.AcceptLukeSettlement(candidate, new(candidate.Members.Select(member =>
        {
            var rewards = candidate.RewardsFor(member.Character);
            bool eligible = member.Present && member.CommittedRuns >= candidate.Policy.MinimumCommittedRuns;
            return new RaidPhaseEligibility(candidate.Instance, RaidKind.Prey, candidate.Phase, candidate.Event,
                candidate.Anchor.ToUnixTimeSeconds(), member.Character, candidate.FinalPhase && member.Present,
                eligible, eligible ? "eligible" : "phase-participation", rewards.Source, candidate.Week, rewards.Offers);
        }).ToImmutableArray()));
}
