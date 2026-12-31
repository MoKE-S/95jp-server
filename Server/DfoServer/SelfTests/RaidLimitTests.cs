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
using DfoServer.Game.Party;
using DfoServer.Network;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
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
        LatePanelAsync(resources, root).GetAwaiter().GetResult();
        foreach (int type in new[] { 54, 61 })
            AutoPanelAsync(resources, root, type).GetAwaiter().GetResult();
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

    static async Task LatePanelAsync(TcpTestResources resources, string root)
    {
        var catalog = GameWorld.Dungeons.EvildomWarCatalog.Load(resources.Archive, resources.Dungeons);
        var incounts = GameWorld.Dungeons.DungeonIncountCatalog.Load(resources.Archive);
        var repo = new CharacterRepository(Path.Combine(root, "late-panel.db"), resources.Quests);
        var owners = new AccountOwners();
        using var a = owners.Acquire("late-a", () => { });
        using var b = owners.Acquire("late-b", () => { });
        // GM 重置按仓储当前业务日执行，夹具起点必须与仓储同日。
        var clock = new Testing.Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow);
        var parties = new PartyService(repo, clock, inviteAntiEvil: _ => 0);
        GameSession Role(AccountOwners.Lease lease, string name)
        {
            var seed = CharacterCreation.Prepare(name, resources.Characters.Get(0), catalog.WaitingArea, catalog.WaitingArea, resources.Learning.Get);
            repo.Create(lease, seed with { Level = 95, AcceptedStoryLevel = 95 });
            var session = new GameSession(repo, resources.Towns, lease, questCatalog: resources.Quests,
                entry: new(new(2, 41), 54, "[evildom_war]"), timeProvider: clock, incounts: incounts);
            session.Select(0, resumeTown: true); session.MarkReady();
            session.CurrentParty = () => parties.Current(session);
            session.SetPartyEndpoint(new(5, 0x0100007f, 0x0100007f, 32000, 512));
            return session;
        }
        var first = Role(a, "LateAlpha"); var second = Role(b, "LateBeta");
        That(parties.Invite(first, second, 1).Accepted && parties.Respond(second, first.Selected!.Id, 2, true).Accepted,
            "延迟名册使用真实双人队伍");
        var period = DungeonIncountPolicy.Period(clock.GetUtcNow());
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "late-panel.db") + ";Pooling=False"))
        {
            db.Open(); using var command = db.CreateCommand();
            command.CommandText = $"INSERT INTO character_dungeon_incount VALUES({second.Selected!.Id},'late-b',5428,{period.Day},1,{period.Week},2)";
            command.ExecuteNonQuery();
        }
        using var stop = new CancellationTokenSource();
        using var slow = new GameSenderBudgetTests.HeldStream();
        using var fast = new MemoryStream();
        var left = new List<byte[]>(); var right = new List<byte[]>();
        await using var pumpA = new GameConnectionSender(a, slow, stop, 0, (_, op, _, body, _) => { if (op == 9) left.Add(body.ToArray()); });
        await using var pumpB = new GameConnectionSender(b, fast, stop, 0, (_, op, _, body, _) => { if (op == 9) right.Add(body.ToArray()); });
        var ca = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, slow, stop), a, first, pumpA) { PartyPublished = parties.IsPublished };
        var cb = new GameConnectionContext(new(2, System.Net.IPAddress.Loopback, fast, stop), b, second, pumpB) { PartyPublished = parties.IsPublished };
        var change = parties.TransferLeader(first, 1);
        That(change.Accepted, "转队长提交");
        var party = parties.Current(first)!;
        var captured = PartyPanel.Capture(party)!;
        That(captured.Rows[1].Weekly == 0, "旧版本第二人已耗尽");
        var held = pumpA.Send(0, 2, [1], "held");
        await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // A 的完整名册已排队；在同轮投递 B 之前先让 B 实际写出一次新额度。
        first.PartyNoticeArrived = notice =>
        {
            PartyProjection.Notice(ca, notice);
            repo.RaidLimits.Replace(new(EvildomWar: true));
            PartyProjection.RefreshPanel(cb);
            pumpB.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            That(right.Count == 1 && !captured.IsCurrent(party), "B的新额度先于旧轮名册写出");
        };
        second.PartyNoticeArrived = notice => PartyProjection.Notice(cb, notice);
        try { parties.Publish(change.Notices.OrderBy(n => n.Recipient.Slot), false); }
        finally { slow.Release.TrySetResult(); }
        await held; await Task.WhenAll(pumpA.DrainAsync(), pumpB.DrainAsync());
        That(first.PanelRevision > 0 && second.PanelRevision == 0, "A 过期名册写后请求补发，B 同轮已重新捕获");
        PartyProjection.RefreshPanel(ca);
        await pumpA.DrainAsync();
        foreach (var rows in new[] { left, right })
        {
            That(rows.Count == 2 && rows.Count(p => p[9] == 0) == 1 && rows.All(p => p[^36] == 1), "两端保留完整新队长名册");
            var last = rows[^1];
            That(last[^29] == 8 && BitConverter.ToUInt32(last, last.Length - 8) == 1 && BitConverter.ToUInt32(last, last.Length - 4) == 2,
                "最后写出的9为最新配置而非曾经收到过正确值");
        }
        repo.RaidLimits.Replace(new());
        var beforeReset = PartyPanel.Capture(party)!;
        second.ResetDungeonEntries();
        That(!beforeReset.IsCurrent(party) && PartyPanel.Capture(party)!.Rows[1].Weekly == 2, "其他成员重置使全队旧凭据失效");
        var beforeDay = PartyPanel.Capture(party)!;
        clock.Advance(TimeSpan.FromDays(1));
        That(!beforeDay.IsCurrent(party), "日周周期变化使面板过期");
    }

    sealed class PanelStream : MemoryStream
    {
        public GameSenderBudgetTests.HeldStream? Barrier { get; set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Barrier?.WriteAsync(buffer, cancellationToken) ?? base.WriteAsync(buffer, cancellationToken);
    }

    static async Task AutoPanelAsync(TcpTestResources resources, string root, int type)
    {
        var clock = new Testing.Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow);
        var settings = new Game.Settings.GameDebugSettings();
        var owners = new AccountOwners();
        using var a = owners.Acquire("auto-a", () => { });
        using var b = owners.Acquire("auto-b", () => { });
        var area = GameWorld.Dungeons.EvildomWarCatalog.Load(resources.Archive, resources.Dungeons).WaitingArea;
        var repo = new CharacterRepository(Path.Combine(root, $"auto-panel-{type}.db"), resources.Quests);
        var parties = new PartyService(repo, clock, inviteAntiEvil: _ => 0);
        var incounts = GameWorld.Dungeons.DungeonIncountCatalog.Load(resources.Archive);
        GameSession Role(AccountOwners.Lease lease, string name)
        {
            var seed = CharacterCreation.Prepare(name, resources.Characters.Get(0), area, area, resources.Learning.Get);
            var character = repo.Create(lease, seed with { Level = 95, AcceptedStoryLevel = 95 });
            if (lease == b)
            {
                using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, $"auto-panel-{type}.db") + ";Pooling=False");
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = $"UPDATE character_fatigue SET used=56,remaining=100 WHERE character_id={character.Id}";
                That(command.ExecuteNonQuery() == 1, "队员预置实际剩余100/156");
            }
            var session = new GameSession(repo, resources.Towns, lease, questCatalog: resources.Quests, debugSettings: settings,
                entry: new(new(2, 41), type, "[evildom_war]"), timeProvider: clock, incounts: incounts);
            session.Select(0, resumeTown: true); session.MarkReady();
            session.CurrentParty = () => parties.Current(session);
            session.SetPartyEndpoint(new(5, 0x0100007f, 0x0100007f, 32000, 512));
            return session;
        }
        var first = Role(a, "AutoAlpha"); var second = Role(b, "AutoBeta");
        That(parties.Invite(first, second, 1).Accepted && parties.Respond(second, first.Selected!.Id, 2, true).Accepted,
            "真实双人组队等待自动投影");
        using var stop = new CancellationTokenSource();
        using var stream = new PanelStream(); using var held = new GameSenderBudgetTests.HeldStream();
        using var other = new MemoryStream();
        var left = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        var right = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        await using var pumpA = new GameConnectionSender(a, stream, stop, 0, (_, op, _, body, _) => { if (op == 9) left.Writer.TryWrite(body.ToArray()); });
        await using var pumpB = new GameConnectionSender(b, other, stop, 0, (_, op, _, body, _) => { if (op == 9) right.Writer.TryWrite(body.ToArray()); });
        var ca = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, stop), a, first, pumpA) { PartyPublished = parties.IsPublished };
        var cb = new GameConnectionContext(new(2, System.Net.IPAddress.Loopback, other, stop), b, second, pumpB) { PartyPublished = parties.IsPublished };
        using var log = new Infrastructure.ServerLog(root);
        var town = new TownProjection(resources.Towns, new CharacterStatComputer(resources.Characters), null, resources.ItemResources.EpicPieces, clock: clock);
        await using var daysA = new ServiceDayProjection(ca, log, town, clock);
        await using var daysB = new ServiceDayProjection(cb, log, town, clock);
        var timeout = TimeSpan.FromSeconds(5);
        int tail = type == 54 ? 12 : 4;
        async Task Check(System.Threading.Channels.Channel<byte[]> source, int max, int action = 2)
        {
            var frame = await source.Reader.ReadAsync().AsTask().WaitAsync(timeout);
            That(frame[9] == action && frame[^(2 * tail + 5)] == (type == 54 ? 8 : 9) &&
                BitConverter.ToUInt16(frame, frame.Length - tail) == (second.InfiniteFatigue ? 0 : 56) &&
                BitConverter.ToUInt16(frame, frame.Length - tail + 2) == max &&
                BitConverter.ToUInt16(frame, frame.Length - 2 * tail + 2) == 156, $"频道{type}名册{action}队员上限{max}且队长未串值");
        }
        await daysA.RefreshAsync(); await Check(left, 156);
        // B 此时没有订阅日界，会员变更只唤醒 B 自身，A 只能由旧名册写后补刷。
        first.PartyNoticeArrived = notice => PartyProjection.Notice(ca, notice);
        var change = parties.TransferLeader(first, 1);
        That(change.Accepted, "自动闭环使用真实委任");
        long expires = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        void Set(long value) => second.SetCardMembership("AutoBeta", CardMembershipKind.BlackDiamond, value);
        await ca.CommandGate.WaitAsync();
        try
        {
            stream.Barrier = held;
            var blocked = pumpA.Send(0, 2, [1], "held");
            await held.Entered.Task.WaitAsync(timeout);
            parties.Publish(change.Notices, false);
            Set(expires);
            That(first.PanelRevision == 0 && second.FatiguePanelRevision == 1, "黑钻提交尚未唤醒A");
            held.Release.TrySetResult();
            await blocked; await pumpA.DrainAsync();
            await Check(left, 156, 0);
            That(first.PanelRevision == 1 && !left.Reader.TryPeek(out _), "旧名册写成仅请求一次，命令门禁阻挡补发");
        }
        finally { held.Release.TrySetResult(); ca.CommandGate.Release(); }
        await Check(left, 188);
        That(first.PanelRevision == 1 && !left.Reader.TryPeek(out _), "自动纠正后恢复静默");
        await daysB.RefreshAsync(); await Check(right, 188); await Check(left, 188);
        async Task Quiet()
        {
            long before = first.PanelRevision;
            foreach (var (context, days) in new[] { (cb, daysB), (ca, daysA) })
            {
                await context.CommandGate.WaitAsync();
                try { That(await days.PublishAsync(), "稳定轮无需重试"); }
                finally { context.CommandGate.Release(); }
                await context.Sender.DrainAsync();
            }
            That(!left.Reader.TryPeek(out _) && !right.Reader.TryPeek(out _) && first.PanelRevision == before &&
                second.PanelRevision == 0, "无外部变更时双方无残留、自激或同值重发");
        }
        await Quiet();
        Set(expires + 60);
        That(second.FatiguePanelRevision == 1, "同值续期不推进面板版本");
        await Quiet();
        Set(0); await Check(right, 156); await Check(left, 156);
        settings.SetInfiniteFatigue(b.Account, true);
        long end = clock.GetUtcNow().AddSeconds(30).ToUnixTimeSeconds();
        Set(end); await Check(right, 188); await Check(left, 188);
        await clock.WaitForOneShotTimerAsync(DateTimeOffset.FromUnixTimeSeconds(end));
        clock.Advance(DateTimeOffset.FromUnixTimeSeconds(end) - clock.GetUtcNow());
        await Check(right, 156); await Check(left, 156);
        await Quiet();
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
            var counted = session.ReadAdventureWeeklyRoster().Single();
            That(counted.UsedAt(7) == 2 && counted.DailyUsedAt(7) == 1, "719读取5428原日周用量");
            repo.RaidLimits.Replace(new(EvildomWar: true));
            var exempt = session.ReadAdventureWeeklyRoster().Single();
            That(exempt.UsedAt(7) == 0 && exempt.DailyUsedAt(7) == 0, "719无限时隐藏历史日周用量");
            That(parties.SetInformation(session, 0, DfoServer.Game.Party.PartySettings.Default with { Kind = 5, KindArgument = 0 }).Accepted &&
                service.StartEvildomWar(session, catalog) is null, "正式额度耗尽后魔界运行开关允许新战役");
            var roster = parties.Current(session)!;
            That(parties.IsPublished(roster) && !parties.IsPublished(roster with { }) &&
                Game.Party.PartyPanel.Capture(roster) is { Type: 8, Rows: [{ Daily: 1, Weekly: 2 }] },
                "同ID不同快照不能沿用队伍扩展，当前无限次名册展示满额");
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
            repo.RaidLimits.Replace(new());
            var restored = session.ReadAdventureWeeklyRoster().Single();
            That(restored.UsedAt(7) == 2 && restored.DailyUsedAt(7) == 1, "关闭无限恢复719历史日周用量");
            clock.Advance(TimeSpan.FromSeconds(catalog.LimitTime + 1));
            var current = repo.LoadCharacter(owner, role.Slot);
            var refund = new CharacterRepository(path, resources.Quests).RefundExpiredEvildomWarSeats(owner, current, clock.GetUtcNow());
            That(refund.Seats == 1 && repo.LoadDungeonIncount(owner, role.Id, 5428, period) == new DungeonIncountUsage(1, 2) &&
                Scalar("SELECT used FROM character_weekly_dungeon WHERE slot=7") == 1,
                "关闭开关并重建仓储后免费局补偿不减原正式额度");
            That(repo.RefundExpiredEvildomWarSeats(owner, refund.Character, clock.GetUtcNow()).Seats == 0,
                "免费局补偿同席位幂等，不重复退疲劳或正式次数");
            using var next = owners.Acquire(owner.Account, () => { });
            That(!owner.IsCurrent && next.IsCurrent && Game.Party.PartyPanel.Capture(roster) is null,
                "接管后不读取旧租约成员资料，不以新代际补旧名册");
        }
        finally { session.End(); }
        void Sql(string sql) { using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path + ";Pooling=False"); db.Open(); using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
        long Scalar(string sql) { using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path + ";Pooling=False"); db.Open(); using var c = db.CreateCommand(); c.CommandText = sql; return Convert.ToInt64(c.ExecuteScalar()); }
    }
}
