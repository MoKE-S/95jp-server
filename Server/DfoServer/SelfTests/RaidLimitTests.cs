// 定级：一级（正式额度隔离与发奖幂等）；真实仓储事务，阶段终结沿现有合成合同，不冒充客户端实战。
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class RaidLimitTests
{
    internal static void Run(TcpTestResources resources, string root)
    {
        int before = Count;
        RaidLimitConfigurationTests.RunCore(Path.Combine(root, "configuration"));
        foreach (var kind in new[] { RaidKind.Anton, RaidKind.Luke, RaidKind.Prey, RaidKind.Fiendwar })
            foreach (bool guide in kind is RaidKind.Prey or RaidKind.Fiendwar ? new[] { false, true } : [false])
                Raid(resources, kind, guide);
        BeastAndWar();
        WarEntryAndRefund(resources, root);
        Console.WriteLine($"PASS {Count - before} 六项次数开关定点断言");
    }

    static RaidLimitSnapshot Switch(RaidKind kind, bool enabled) => kind switch
    {
        RaidKind.Anton => new(Anton: enabled), RaidKind.Luke => new(Luke: enabled),
        RaidKind.Prey => new(Prey: enabled), _ => new(Fiendwar: enabled)
    };

    static void Raid(TcpTestResources resources, RaidKind kind, bool guide)
    {
        using var f = RaidQuotaEpochTests.CreateFixture();
        var repo = f.Repository; var owner = f.OtherOwner;
        var declared = RaidCatalog.Load(resources.Archive).PrepareResources(resources.Archive, resources.Dungeons, resources.ItemResources.Items).Find((byte)kind)!;
        var definition = declared with { StartMinimum = 1, Resources = kind == RaidKind.Fiendwar && guide ? declared.Resources!.FiendwarGuide :
            kind == RaidKind.Prey && !guide ? declared.Resources!.PreyTeam : declared.Resources };
        var script = definition.Resources!.Script;
        var room = script.WaitingRoom!;
        var origin = new DfoServer.GameWorld.Towns.Location(38, 0, 629, 196);
        var created = repo.Create(owner, new NewCharacter("Limit" + (byte)kind + (guide ? "G" : "T"), origin, origin)
        { Level = 95, CompletedQuests = [12829, 3779, 2903, 4872, 8672], DungeonState = CharacterDungeonState.NewOrdinary });
        var costs = new[] { script.EntryCost! }.DistinctBy(c => c.ItemId).Select(c => new InventoryReward(c.ItemId, checked(c.Count * 16))).ToImmutableArray();
        InventoryService.Commit(repo, owner, created, InventoryRewardGrantService.TryGrantBatch(created, costs,
            resources.ItemResources.Items, resources.ItemResources.GoldLimits, resources.ItemResources.EpicPieces, DateTimeOffset.UtcNow));
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.Parse("2026-11-23T08:00:00+08:00"));
        var channel = kind switch { RaidKind.Anton => 23, RaidKind.Luke => 32, RaidKind.Fiendwar => 45, _ => 50 };
        var session = new GameSession(repo, resources.Towns, owner, questCatalog: resources.Quests,
            entry: new(new(2, 19), channel, "[raid]"), timeProvider: clock);
        try
        {
            session.Select(created.Slot); session.MarkReady();
            var actor = session.CaptureRaidActor(new RaidRegistry())!;
            That(actor is not null, "真实会话准入具备角色身份：" + kind);
            var cycle = kind == RaidKind.Fiendwar ? FiendwarRewards.Cycle : new RaidWeeklyCycle(DayOfWeek.Thursday, new TimeOnly(6, 0), TimeSpan.FromHours(8));
            var policies = Enumerable.Range(0, script.Phases.Length).Select(phase => new LukePhaseCompletionPolicy(1, 2,
                new RaidPhaseRewardPolicy("fixture/limit/" + kind,
                    [new(0, 0, [new(0, 17)], [])], new(0, (byte)phase, 0, 0, 0, 0)))).ToImmutableArray();
            var completion = new LukeRaidCompletionPolicy("fixture/limit/" + kind, 2, cycle, policies, LukeParticipationCutoff.TerminalCommittedFacts);
            var anton = kind == RaidKind.Anton ? new AntonResourceRewards(script, resources.ItemResources.Items, resources.ItemResources.Boosters) : null;
            AntonRaidBattle Start()
            {
                var selected = session.Selected!;
                var party = new RaidParty(1, (byte)kind, "Limit", "Limit"u8.ToArray(), actor!.Channel,
                    actor.Character, [new(actor, 0) { Squad = 1 }], definition.MemberMax, 0) { Guide = guide };
                var rows = AntonRaidStart.PlanReservations(party, script.EntryCost!, room, resources.Towns,
                    resources.ItemResources.EpicPieces, clock.GetUtcNow(), out var reason);
                That(reason is null && rows.Length == 1, "按原资源准备门票和候战区：" + kind + "/" + guide + "/" + reason);
                string source = kind == RaidKind.Anton ? AntonResourceRewards.Source : completion.Source;
                rows = rows.Select(r => r with { Lifecycle = new(source, clock.GetUtcNow(), cycle.Key(clock.GetUtcNow()), 2,
                    kind is RaidKind.Prey or RaidKind.Fiendwar ? 1 : null, kind == RaidKind.Fiendwar && guide ? repo.FiendwarGuideRoute(actor, clock.GetUtcNow()) : null) }).ToImmutableArray();
                var battle = new AntonRaidBattle(script, kind: kind, completion: kind == RaidKind.Anton ? null : completion,
                    clock: clock, antonRewards: anton, antonPhaseProgress: kind == RaidKind.Anton, fiendwar: definition.Resources.Fiendwar);
                int tickets = selected.Inventory.Items.Where(i => i.Core.ItemId == script.EntryCost!.ItemId).Sum(i => i.Core.Count);
                var written = repo.CommitRaidStart(kind, definition, battle.Instance, rows);
                session.InstallRaidStart(rows[0], written[0]);
                That(tickets - session.Selected!.Inventory.Items.Where(i => i.Core.ItemId == script.EntryCost!.ItemId).Sum(i => i.Core.Count) == script.EntryCost!.Count,
                    "不限次也照常消耗本模式门票：" + kind + "/" + guide);
                That(battle.JoinStart(actor), "原Battle登记真实actor");
                return battle;
            }
            void Clear(AntonRaidBattle battle, Action<int>? afterPhase = null)
            {
                for (int phase = 0; phase < script.Phases.Length; phase++)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    typeof(AntonRaidBattle).GetProperty("current", flags)!.SetValue(battle, battle.View with { Phase = phase });
                    RaidPhaseEligibility receipt;
                    if (kind == RaidKind.Anton)
                    {
                        typeof(AntonRaidBattle).GetField("pendingTransition", flags)!.SetValue(battle, battle.View with { State = AntonRaidBattleState.Reward });
                        var candidate = AntonRaidBattle.AntonPhaseSettlement.Capture(battle, phase);
                        var committed = repo.CommitAntonPhase(candidate);
                        That(committed.Length == 1, "安徒恩阶段捕获真实成员资格");
                        receipt = committed.Single();
                        That(JsonSerializer.Serialize(repo.CommitAntonPhase(candidate)) == JsonSerializer.Serialize(committed), "同一安徒恩阶段重放不重复计次");
                    }
                    else
                    {
                        var candidate = RaidQuotaConsumptionTests.CaptureSettledContract(battle, actor!);
                        var committed = repo.CommitLukePhase(candidate);
                        receipt = committed.Members.Single();
                        That(JsonSerializer.Serialize(repo.CommitLukePhase(candidate)) == JsonSerializer.Serialize(committed), "同一阶段重放不重复计次：" + kind);
                    }
                    That(receipt.Eligible, "阶段与最终奖励额度均放开：" + kind + "/" + phase + "/" + receipt.Reason);
                    foreach (var offer in receipt.Offers)
                    {
                        var role = session.Selected!;
                        var grants = InventoryRewardGrantService.TryGrantBatch(role, offer.Grants, resources.ItemResources.Items,
                            resources.ItemResources.GoldLimits, resources.ItemResources.EpicPieces, clock.GetUtcNow(), allowOverflowMail: true);
                        That(grants is { Accepted: true, Plan: not null }, "原发奖器生成资产计划");
                        var inventory = new InventoryPlan(role.Inventory, grants.Plan!.After, "raid_reward", new(role), grants.Plan.OverflowItems);
                        var prepared = new PreparedRaidReward(battle.Instance, phase, offer.Kind, offer.Card, role.Id, receipt.Source,
                            offer.Grants, phase == script.Phases.Length - 1, receipt.Week) { RaidType = kind };
                        var claim = repo.CommitRaidReward(owner, role, prepared, inventory, clock.GetUtcNow());
                        That(claim is { Duplicate: false }, "本局奖励真实提交：" + kind + "/" + phase);
                        string once = f.Snapshot();
                        That(repo.CommitRaidReward(owner, role, prepared, inventory, clock.GetUtcNow()) is { Duplicate: true } && f.Snapshot() == once,
                            "相同局/阶段/牌种重放不增资产或正式次数：" + kind);
                        // 只安装当前提交角色；不伪造战斗或网络发布。
                        session.InstallRaidStart(new(actor!, role, role.Position, new(role.Inventory, role.Inventory, "fixture")), claim!.Character);
                    }
                    afterPhase?.Invoke(phase);
                }
            }
            Clear(Start());
            long official = Convert.ToInt64(f.Query("SELECT count(*) FROM character_raid_runs WHERE entry_epoch=0 AND state=2"));
            That(official == 1, "预先正式额度保留一次真实消耗");
            repo.RaidLimits.Replace(Switch(kind, true));
            var display = repo.ReadRaidClearCounts(owner, actor!.Character, RaidClearCounts.Periods(clock.GetUtcNow(), cycle));
            That(display.Single(r => r.Type == (byte)kind).WeeklyUsed == 0, "取消期间团本面板显示未耗尽");
            for (int round = 0; round < 4; round++) Clear(Start());
            That(Convert.ToInt64(f.Query("SELECT count(*) FROM character_raid_runs WHERE entry_epoch=0 AND state=2")) == official &&
                Convert.ToInt64(f.Query("SELECT count(*) FROM character_raid_runs WHERE entry_epoch=9223372036854775807 AND state=2")) == 4,
                "连续四局仍发奖且不限次回执不进入正式额度：" + kind + "/" + guide);
            repo.RaidLimits.Replace(new()); clock.AdvanceWithoutCallbacks(86400);
            Clear(Start());
            That(Convert.ToInt64(f.Query("SELECT count(*) FROM character_raid_runs WHERE entry_epoch=0 AND state=2")) == 2, "关闭后继续消耗开启前剩余一次");
            Reject<RaidLifecycleRejectedException>(() => Start(), "正式两次用尽后立刻恢复入场拒绝：" + kind);
            if (kind == RaidKind.Luke)
            {
                repo.ResetDungeonLimits(owner);
                var pending = Start(); string? phaseZero = null;
                Clear(pending, phase =>
                {
                    if (phase == 0)
                    {
                        phaseZero = (string)f.Query($"SELECT phase0_receipt FROM character_raid_runs WHERE instance_id='{pending.Instance:N}'")!;
                        repo.RaidLimits.Replace(new(Luke: true));
                    }
                });
                That((string)f.Query($"SELECT phase0_receipt FROM character_raid_runs WHERE instance_id='{pending.Instance:N}'")! == phaseZero &&
                    !JsonSerializer.Deserialize<RaidPhaseEligibility>(phaseZero!)!.QuotaExempt &&
                    JsonSerializer.Deserialize<RaidPhaseEligibility>((string)f.Query($"SELECT phase1_receipt FROM character_raid_runs WHERE instance_id='{pending.Instance:N}'")!)!.QuotaExempt,
                    "同局中途开启只豁免后续阶段，保留此前正式阶段原JSON与额度");
                repo.RaidLimits.Replace(new());
                That(repo.ReadRaidClearCounts(owner, actor.Character, RaidClearCounts.Periods(clock.GetUtcNow(), cycle)).Single(r => r.Type == 1).WeeklyUsed == 0,
                    "关闭后中途免费终局仍不倒灌正式周通关额度");
            }
        }
        finally { session.End(); }
    }

    static void BeastAndWar()
    {
        using var f = RaidQuotaEpochTests.CreateFixture(); var repo = f.Repository; var owner = f.OtherOwner;
        var role = repo.Create(owner, new NewCharacter("BeastLimit", new(51, 1, 450, 234), null) { Level = 95, DungeonState = CharacterDungeonState.NewOrdinary }); var period = new DungeonIncountPeriod(20261123, 20261119);
        foreach (int dungeon in new[] { 5335, 5428 })
        {
            var row = new DfoServer.GameWorld.Dungeons.DungeonIncountRow(0, [dungeon], 2, false, 4);
            That(repo.CommitDungeonIncountEntry(owner, role, dungeon, period, row, null) is not null, "预存一次正式入场");
            repo.RaidLimits.Replace(dungeon == 5335 ? new(RevisedBeast: true) : new(EvildomWar: true));
            for (int i = 0; i < 8; i++) That(repo.CommitDungeonIncountEntry(owner, role, dungeon, period, row, null) is not null, "魔兽/魔界取消期间连续可入场");
            That(repo.LoadDungeonIncount(owner, role.Id, dungeon, period) == new DungeonIncountUsage(1, 1), "取消期间不写正式日周账本");
            repo.RaidLimits.Replace(new());
            That(repo.CommitDungeonIncountEntry(owner, role, dungeon, period, row, null) is not null &&
                repo.CommitDungeonIncountEntry(owner, role, dungeon, period, row, null) is null, "关闭后仅余开启前一次额度，不赠送也不扣走额度");
        }
        for (int round = 0; round < 8; round++)
        {
            repo.RaidLimits.Replace(new(RevisedBeast: round is >= 1 and <= 5));
            role = repo.ReserveDungeonAttempt(owner, role, 100);
            var (run, authority) = RevisedBeastEncounterTests.Create(role.Id, role.DungeonState!.LastAttempt);
            RevisedBeastEncounterTests.LoadToBoss(run);
            run.AcceptConfirmedDeath(authority.Death(run.Snapshot.Identity, 10, 1));
            var plan = RevisedBeastRewardTests.StagePlan(role, run);
            var stage = repo.CommitRevisedBeastStageReward(owner, run, plan);
            That(stage.Awarded == (round != 7), "魔兽重复局按开关发安妮奖励，关闭后恢复剩余额度");
            string once = f.Snapshot();
            That(repo.CommitRevisedBeastStageReward(owner, run, plan).Duplicate && f.Snapshot() == once, "魔兽阶段相同实例幂等");
            role = stage.Character; run.AcceptConfirmedDeath(authority.Death(run.Snapshot.Identity, 11, 2));
            var terminal = RevisedBeastRewardTests.Plan(role, run);
            var end = repo.CommitRevisedBeastReward(owner, run, terminal);
            That(end.Awarded == stage.Awarded, "魔兽终局继承本局安妮资格并正常发歇罗奖励");
            once = f.Snapshot();
            That(repo.CommitRevisedBeastReward(owner, run, terminal).Duplicate && f.Snapshot() == once, "魔兽终局同局重放不重复发奖");
            role = end.Character;
        }
        That(repo.LoadRevisedBeastRewardUsage(owner, role.Id, new(20261101, 20261029)) == new DungeonIncountUsage(2, 2),
            "魔兽五局免费奖励不计正式日周额度，关闭后原两次上限仍有效");
    }

    static void WarEntryAndRefund(TcpTestResources resources, string root)
    {
        var catalog = DfoServer.GameWorld.Dungeons.EvildomWarCatalog.Load(resources.Archive, resources.Dungeons);
        string path = Path.Combine(root, "war-free-refund.db");
        var repo = new CharacterRepository(path, resources.Quests);
        var owners = new AccountOwners(); using var owner = owners.Acquire("free-war", () => { });
        var created = CharacterCreation.Prepare("FreeWar", resources.Characters.Get(0), catalog.WaitingArea, catalog.WaitingArea, resources.Learning.Get);
        repo.Create(owner, created with { Level = 95, AcceptedStoryLevel = 95 });
        var clock = new ConsumableUseSessionTests.FakeClock();
        var parties = new DfoServer.Game.Party.PartyService(repo, clock);
        var service = new PartyDungeonService(parties, repo, repo, hiddenDraw: bound => bound - 1);
        var session = new GameSession(repo, resources.Towns, owner, questCatalog: resources.Quests,
            entry: new(new(2, 41), 54, "[evildom_war]"), timeProvider: clock,
            incounts: DfoServer.GameWorld.Dungeons.DungeonIncountCatalog.Load(resources.Archive));
        try
        {
            session.Select(0, resumeTown: true); session.MarkReady(); session.CurrentParty = () => parties.Current(session);
            var role = session.Selected!; var period = DungeonIncountPolicy.Period(clock.GetUtcNow());
            Sql($"INSERT INTO character_dungeon_incount VALUES({role.Id},'free-war',5428,{period.Day},1,{period.Week},2)");
            Sql($"INSERT INTO character_weekly_dungeon VALUES({role.Id},'free-war',{WeeklyDungeonPolicy.WeekKey(clock.GetUtcNow())},7,1)");
            repo.RaidLimits.Replace(new(EvildomWar: true));
            That(parties.SetInformation(session, 0, DfoServer.Game.Party.PartySettings.Default with { Kind = 5, KindArgument = 0 }).Accepted &&
                service.StartEvildomWar(session, catalog) is null, "正式额度耗尽后魔界运行开关允许新战役");
            var war = session.ReadEvildomWar()!; uint dungeon = checked((uint)war.Dungeons[0].Id);
            That(service.BeginSelection(session, dungeon).Length == 1, "免费魔界沿原选择路径");
            var entered = service.Enter(session, dungeon, 2, resources.Dungeons, SelfTestCatalogs.Rooms(resources.Archive), null, null, null, null);
            That(entered.Any(n => n.Kind == PartyDungeonNoticeKind.Entry), "免费魔界真实全员入场事务成功");
            That(entered.Any(n => n.Scene?.EnterCounts.Any(c => c.Dungeon == 5428 && c.Daily > 0 && c.Weekly > 0) == true),
                "实际入场回执保留客户端550正数投影，不被旧零额度盖回");
            var saved = repo.LoadEvildomWarRecovery(owner, role.Id, clock.GetUtcNow())!;
            That(saved.Payment.QuotaExempt && saved.Payment.Weekly is null && saved.Payment.RemainingConsumed == 30,
                "支付凭据冻结不计次且仍真实扣30疲劳");
            That(repo.LoadDungeonIncount(owner, role.Id, 5428, period) == new DungeonIncountUsage(1, 2) && Scalar("SELECT used FROM character_weekly_dungeon WHERE slot=7") == 1,
                "真实入场保留开启前日周与冒险团额度");
            repo.RaidLimits.Replace(new()); clock.Advance(TimeSpan.FromSeconds(catalog.LimitTime + 1));
            var current = repo.LoadCharacter(owner, role.Slot);
            var refund = new CharacterRepository(path, resources.Quests).RefundExpiredEvildomWarSeats(owner, current, clock.GetUtcNow());
            That(refund.Seats == 1 && repo.LoadDungeonIncount(owner, role.Id, 5428, period) == new DungeonIncountUsage(1, 2) &&
                Scalar("SELECT used FROM character_weekly_dungeon WHERE slot=7") == 1,
                "关闭开关并重建仓储后免费局补偿不减原正式额度");
            That(repo.RefundExpiredEvildomWarSeats(owner, refund.Character, clock.GetUtcNow()).Seats == 0,
                "免费局补偿同席位幂等，不重复退疲劳或正式次数");
        }
        finally { session.End(); }
        void Sql(string sql) { using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path + ";Pooling=False"); db.Open(); using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
        long Scalar(string sql) { using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path + ";Pooling=False"); db.Open(); using var c = db.CreateCommand(); c.CommandText = sql; return Convert.ToInt64(c.ExecuteScalar()); }
    }
}
