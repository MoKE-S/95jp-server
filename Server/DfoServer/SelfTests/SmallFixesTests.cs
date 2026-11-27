using System.Collections.Immutable;
using System.Reflection;
using DfoServer.Development;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class SmallFixesTests
{
    internal static void Run(string root, TcpTestResources resources)
    {
        int before = Count;
        var repository = new CharacterRepository(Path.Combine(root, "small-fixes.db"));
        var owners = new AccountOwners();
        using var owner = owners.Acquire("small-fixes", () => { });
        repository.Create(owner, new("SmallFix", resources.Towns.Room, resources.Towns.InitialReturn)
        { Level = 95, DungeonState = CharacterDungeonState.NewOrdinary });
        var session = new GameSession(repository, resources.Towns, owner,
            entry: new(new(2, 10), 22, "[fixture]"));
        session.Select(0); session.MarkReady();
        try
        {
            int refreshes = 0;
            Action<string> refresh = account =>
            {
                That(account == owner.Account, "黑钻刷新只针对本次账号");
                That(session.CaptureFatigueDisplay()!.State.Maximum == 188 &&
                    repository.LoadCharacter(owner, 0).Fatigue!.Maximum == 188, "充值提交后回调捕获188上限及真实数据库状态");
                refreshes++;
            };
            foreach (bool ticketed in new[] { false, true })
            {
                string Execute(string text)
                {
                    var request = DevelopmentRequest.Parse("account " + owner.Account + " " + text, owner.Account);
                    if (ticketed)
                    {
                        var ticket = session.IssueRechargeTicket(DateTimeOffset.UtcNow)!;
                        request = request with { WebTicket = ticket.Token, WebTicketKey = ticket.Key };
                    }
                    return DevelopmentGm.Execute(repository, owners, _ => session, request, refreshFatigue: refresh);
                }
                int start = refreshes;
                That(Execute("recharge black-diamond 1").StartsWith("OK ", StringComparison.Ordinal) && refreshes == start + 1,
                    "有票据/无票据黑钻均只刷新一次疲劳");
                That(Execute("recharge cera 100").StartsWith("OK ", StringComparison.Ordinal) && refreshes == start + 1,
                    "有票据/无票据点券充值均不触发疲劳刷新");
                That(Execute("recharge-status").StartsWith("OK ", StringComparison.Ordinal) && refreshes == start + 1,
                    "只读充值状态不触发疲劳刷新");
            }
            var actor = session.CaptureRaidActor(new RaidRegistry()) ??
                throw new InvalidOperationException("期限夹具未捕获真实频道及当前owner身份");
            foreach (int seconds in new[] { 3, 20 })
            {
                var (battle, clock) = Reward(RaidKind.Fiendwar, seconds);
                That(!battle.FiendwarRewardExpired && battle.DueLukeRewards().Length == 0, "漩涡电影结束前不提前发奖");
                clock.Advance(seconds - 1);
                That(!battle.FiendwarRewardExpired, "重复读取不会改变原电影截止锚点");
                clock.Advance(1);
                That(battle.FiendwarRewardExpired && battle.DueLukeRewards().Length == 1, "漩涡在资源3/20秒截止立即自动发奖，不多等120秒");
            }
            var (early, _) = Reward(RaidKind.Fiendwar, 20);
            That(early.CompleteFiendwarMovie(actor, early.View) && early.DueLukeRewards().Length == 1,
                "真实电影确认屏障满足后立即调度，未伪造超时确认");
            Set(early, "current", early.View with { ClockFaulted = true });
            That(early.DueLukeRewards().Length == 0, "故障阶段仍拒绝自动奖励，不因缩短期限放松既有门禁");
            var (ended, _) = Reward(RaidKind.Fiendwar, 3);
            Set(ended, "current", ended.View with { State = AntonRaidBattleState.Completed });
            That(ended.DueLukeRewards().Length == 0, "已结束阶段不重新投递自动奖励");
            var (luke, lukeClock) = Reward(RaidKind.Luke, 3);
            That(luke.DueLukeRewards().Length == 0, "卢克初始自动领奖仍等待原grace");
            lukeClock.Advance(122);
            That(luke.DueLukeRewards().Length == 0, "卢克保留movie+120截止，未被漩涡短期限改变");
            lukeClock.Advance(1);
            That(luke.DueLukeRewards().Length == 1, "卢克原123秒截止仍可自动领奖");

            (AntonRaidBattle Battle, LukeRaidClockTests.Clock Clock) Reward(RaidKind kind, int seconds)
            {
                var clock = new LukeRaidClockTests.Clock();
                var script = AntonRaidBattleTests.Script(10, 20) with { WaitingRoom = new(32, 4), Headers =
                    [new("[phase break time]", 1, [new(0, 600, null)]), new("[start delay time]", 2, [new(0, 3, null)]),
                     new("[movie end time]", 3, [new(0, 1, null), new(0, seconds, null)])] };
                FiendwarScript? field = null;
                if (kind == RaidKind.Fiendwar)
                {
                    string path = RaidCatalog.Load(resources.Archive).Find(2)!.Path;
                    field = FiendwarScript.Parse(path, resources.Archive.ReadTokens(path), resources.Archive.ReadTokens(path + ".symbol"), resources.Archive.ResolveString);
                    script = field.Script with { Headers = field.Script.Headers.Select(header => header.Tag == "[movie end time]"
                        ? header with { Values = [new(0, 1, null), new(0, seconds, null)] } : header).ToImmutableArray() };
                    field = field with { Script = script };
                }
                var policies = Enumerable.Range(0, script.Phases.Length).Select(phase => new RaidPhaseRewardPolicy("fixture/deadline" + phase,
                    [new(0, 1, [new(100, 1)], [])], new(0, (byte)phase, 1, 0, 0, 0))).ToImmutableArray();
                var completion = new LukeRaidCompletionPolicy("fixture/deadline", 2,
                    new(DayOfWeek.Sunday, new TimeOnly(6, 0), TimeSpan.FromHours(8)),
                    policies.Select(policy => new LukePhaseCompletionPolicy(0, 2, policy)).ToImmutableArray(), LukeParticipationCutoff.TerminalCommittedFacts);
                var battle = new AntonRaidBattle(script, kind: kind, clock: clock, completion: completion,
                    flow: kind == RaidKind.Luke ? LukeRaidFlowPolicy.Shared95 : null, fiendwar: field);
                That(battle.JoinStart(actor), "期限夹具登记原owner/Session成员");
                // 定点验证已密封Reward的调度；完整阶段推进及SQL由既有团本用例覆盖。
                Set(battle, "pendingTransition", battle.View with { State = AntonRaidBattleState.Reward });
                var pending = AntonRaidBattle.LukePhaseSettlement.Capture(battle, 0);
                var receipt = new RaidPhaseEligibility(battle.Instance, kind, 0, pending.Event, pending.Anchor.ToUnixTimeSeconds(),
                    actor.Character, pending.FinalPhase, true, "fixture", policies[0].Source, pending.Week, policies[0].Offers);
                battle.AcceptLukeSettlement(pending, new([receipt]));
                return (battle, clock);
            }
        }
        finally { session.End(); }
        Console.WriteLine($"PASS {Count - before} 黑钻疲劳实时刷新与漩涡/卢克自动发奖期限断言");
    }

    static void Set(AntonRaidBattle battle, string field, object value) =>
        typeof(AntonRaidBattle).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(battle, value);
}
