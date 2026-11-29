using System.Collections.Immutable;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class SqlBatchStorageTests
{
    static void RaidPhases(AccountDatabase storage, CharacterRepository repository, TcpTestResources resources)
    {
        var owners = new AccountOwners(); var leases = new List<AccountOwners.Lease>();
        var sessions = new List<GameSession>(); var registry = new RaidRegistry();
        string account = "batchraid" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            for (int i = 0; i < 8; i++)
            {
                var owner = Owner(storage, owners, account + i); leases.Add(owner);
                repository.Create(owner, new("BatchRaid" + i, resources.Towns.Room, resources.Towns.InitialReturn)
                { Level = 95, CompletedQuests = [2903, 4872] });
                var session = new GameSession(repository, resources.Towns, owner, entry: new(new(2, 20), 32, "[raid]"));
                session.Select(0); session.MarkReady(); sessions.Add(session);
            }
            var actors = sessions.Select(session => session.CaptureRaidActor(registry)!).ToArray();
            var candidate = Candidate();
            using (var db = storage.Open())
            {
                for (int i = 0; i < candidate.Members.Length; i++)
                {
                    if (i == 1) continue; // 原实例缺行不能补造。
                    var member = candidate.Members[i];
                    if (i == 7)
                    {
                        var previous = new RaidPhaseEligibility(candidate.Instance, candidate.RaidType, 1, candidate.Event,
                            candidate.Anchor.ToUnixTimeSeconds(), member.Character, true, true, "eligible",
                            candidate.RewardsFor(member.Character).Source, candidate.Week, candidate.RewardsFor(member.Character).Offers);
                        Seed(db, candidate, member, candidate.Instance, 2, JsonSerializer.Serialize(previous), candidate.Event, 7, 9);
                    }
                    else Seed(db, candidate, member, candidate.Instance, i == 2 ? 1 : 0, null, null, 7, 9);
                }
                History(3, 2, JsonSerializer.Serialize(new { Eligible = false, candidate.Week }));
                History(4, 1, JsonSerializer.Serialize(new { Eligible = true, candidate.Week }));
                History(5, 1, JsonSerializer.Serialize(new { Eligible = "1", candidate.Week }));
                History(6, 1, JsonSerializer.Serialize(new { Eligible = true, Week = candidate.Week.ToString() }));
                Seed(db, candidate, candidate.Members[0], Guid.NewGuid(), 2,
                    JsonSerializer.Serialize(new { Eligible = true, candidate.Week }), Guid.NewGuid(), 6, 8);
                Seed(db, candidate, candidate.Members[0], Guid.NewGuid(), 2,
                    JsonSerializer.Serialize(new { Eligible = true, candidate.Week }), Guid.NewGuid(), 7, 9, RaidKind.Anton);

                void History(int index, int state, string receipt) => Seed(db, candidate, candidate.Members[index],
                    Guid.NewGuid(), state, receipt, Guid.NewGuid(), 7, 9);
            }
            var committed = repository.CommitLukePhase(candidate);
            That(committed.Members.Select(row => row.Character).SequenceEqual(candidate.Members.Select(row => row.Character)), "批量读取不改变原成员结算顺序");
            That(committed.Members[0] is { CountsAsClear: true, Eligible: true, Reason: "eligible" }, "正常成员不受旧epoch及其它raid_type历史影响");
            That(committed.Members[1] is { CountsAsClear: false, Eligible: false, Reason: "admission-missing" }, "缺行不补造身份");
            That(committed.Members[2] is { CountsAsClear: false, Eligible: false, Reason: "admission-abandoned" }, "已放弃成员不重新激活");
            That(committed.Members[3] is { CountsAsClear: false, Eligible: false, Reason: "weekly-clear-limit" }, "分组通关次数保留周次与entry_epoch上限");
            That(committed.Members[4] is { CountsAsClear: true, Eligible: false, Reason: "phase-eligibility-limit" }, "分组资格次数保留reward_epoch上限且不吞通关事实");
            That(committed.Members[5].Eligible && committed.Members[6].Eligible, "带引号Eligible/Week JSON字符串均不得计入资格次数");
            That(committed.Members[7] is { CountsAsClear: true, Eligible: true }, "预先提交的同事件成员原回执按原位置重放");
            string replay = JsonSerializer.Serialize(committed);
            That(JsonSerializer.Serialize(repository.CommitLukePhase(candidate)) == replay, "同候选重复提交返回完整相同回执，不重计次数");
            using (var db = storage.Open())
            {
                That(Scalar(db, null, "SELECT count(*) FROM character_raid_runs WHERE instance_id=@instance", ("@instance", candidate.Instance.ToString("N"))) == 7,
                    "重复提交仍不补造缺失成员行");
                var corrupt = committed.Members[0] with { Event = Guid.NewGuid() };
                Execute(db, null, "UPDATE character_raid_runs SET phase1_receipt=@receipt WHERE instance_id=@instance AND character_id=@id",
                    ("@receipt", JsonSerializer.Serialize(corrupt)), ("@instance", candidate.Instance.ToString("N")), ("@id", corrupt.Character));
                bool rejected = false;
                try { repository.CommitLukePhase(candidate); }
                catch (InvalidDataException error) when (error.Message == "卢克阶段终结事件或来源发生变化") { rejected = true; }
                That(rejected, "批量预取仍逐成员复核重复回执的事件/来源，不把错回执当幂等");
                Execute(db, null, "UPDATE character_raid_runs SET phase1_receipt=@receipt WHERE instance_id=@instance AND character_id=@id",
                    ("@receipt", JsonSerializer.Serialize(committed.Members[0])), ("@instance", candidate.Instance.ToString("N")), ("@id", corrupt.Character));
            }
            var failing = Candidate();
            using (var db = storage.Open())
            {
                foreach (var member in failing.Members) Seed(db, failing, member, failing.Instance, 0, null, null, 100, 100);
                string before = Rows(db, "SELECT * FROM character_raid_runs ORDER BY character_id,instance_id");
                string condition = $"NEW.instance_id='{failing.Instance:N}' AND NEW.character_id={failing.Members[^1].Character}";
                Execute(db, null, db is SqliteConnection
                    ? $"CREATE TRIGGER batch_phase_abort BEFORE UPDATE ON character_raid_runs WHEN {condition} BEGIN SELECT RAISE(ABORT,'batch phase abort'); END"
                    : $"CREATE TRIGGER batch_phase_abort BEFORE UPDATE ON character_raid_runs FOR EACH ROW BEGIN IF {condition} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='batch phase abort'; END IF; END");
                try
                {
                    bool rejected = false;
                    try { repository.CommitLukePhase(failing); }
                    catch (DbException error) when (error.Message.Contains("batch phase abort", StringComparison.Ordinal)) { rejected = true; }
                    That(rejected && Rows(db, "SELECT * FROM character_raid_runs ORDER BY character_id,instance_id") == before,
                        "末成员SQL失败时前七人的结算、状态及回执在同一事务整体回滚");
                }
                finally { Execute(db, null, "DROP TRIGGER batch_phase_abort"); }
            }

            AntonRaidBattle.LukePhaseSettlement Candidate()
            {
                var completion = new LukeRaidCompletionPolicy("fixture/batch-completion", 1,
                    new(DayOfWeek.Sunday, new TimeOnly(6, 0), TimeSpan.FromHours(8)),
                    Enumerable.Range(0, 2).Select(phase => new LukePhaseCompletionPolicy(0, 1,
                        new("fixture/batch-phase" + phase, [new(0, 1, [new(1001, 1)], [])], new(0, (byte)phase, 1, 0, 0, 0)))).ToImmutableArray(),
                    LukeParticipationCutoff.TerminalCommittedFacts);
                var battle = new AntonRaidBattle(AntonRaidBattleTests.Script(10, 20), kind: RaidKind.Luke, completion: completion,
                    clock: new LukeRaidClockTests.Clock());
                foreach (var actor in actors) That(battle.JoinStart(actor), "存储夹具沿真实owner/Session登记八个原成员");
                // 这里只冻结阶段存储输入，不将定点SQL验证冒充解释器推进或客户端验收。
                var current = battle.View with { Phase = 1 };
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(AntonRaidBattle).GetProperty("current", flags)!.SetValue(battle, current);
                typeof(AntonRaidBattle).GetField("pendingTransition", flags)!.SetValue(battle, current with { State = AntonRaidBattleState.Reward });
                return AntonRaidBattle.LukePhaseSettlement.Capture(battle, 1);
            }
        }
        finally
        {
            foreach (var session in sessions) session.End();
            foreach (var lease in leases) lease.Dispose();
        }
    }

    static void Seed(DbConnection db, AntonRaidBattle.LukePhaseSettlement candidate, LukePhaseMember member,
        Guid instance, int state, string? receipt, Guid? eventId, long entryEpoch, long rewardEpoch, RaidKind? kind = null)
    {
        Execute(db, null, "INSERT INTO character_raid_runs(character_id,account,instance_id,raid_type,source,admitted_at,state,phase1_event,phase1_anchor,phase1_receipt,clear_week,entry_epoch,reward_epoch) VALUES(@id,@account,@instance,@type,@source,@anchor,@state,@event,@receiptAnchor,@receipt,@week,@entryEpoch,@rewardEpoch)",
            ("@id", member.Character), ("@account", member.Account), ("@instance", instance.ToString("N")),
            ("@type", (byte)(kind ?? candidate.RaidType)), ("@source", candidate.Source), ("@anchor", candidate.Anchor.ToUnixTimeSeconds()),
            ("@state", state), ("@event", eventId?.ToString("N")), ("@receiptAnchor", receipt is null ? null : candidate.Anchor.ToUnixTimeSeconds()),
            ("@receipt", receipt), ("@week", state == 2 ? candidate.Week : null), ("@entryEpoch", entryEpoch), ("@rewardEpoch", rewardEpoch));
    }
}
