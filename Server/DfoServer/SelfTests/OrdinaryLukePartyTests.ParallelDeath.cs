using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class OrdinaryLukePartyTests
{
    enum ParallelDeathCase { OutOfOrder, SqlFailure, Rejection }

    sealed class ParallelDeathFixtureStore(IPartyDungeonStore inner) : IPartyDungeonStore
    {
        public bool SupportsConcurrentDeathWrites { get; set; }
        public PartyDungeonEntryCommit[] CommitPartyDungeonEntry(IReadOnlyList<PartyDungeonReservation> rows) => inner.CommitPartyDungeonEntry(rows);
        public Character[] CommitPartyDungeonExit(IReadOnlyList<PartyDungeonExitReservation> rows) => inner.CommitPartyDungeonExit(rows);
    }

    static PartyDungeonNotice[] CheckParallelDeath(PartyDungeonInstance instance, GameSession reporter, ushort key,
        Func<GameSession, FormalDungeonDeathResult> observe, ParallelDeathFixtureStore store, Action<string> sql, ParallelDeathCase test)
    {
        var current = instance.Members;
        var prior = current.Select(member => member.Actor.Session.Selected!).ToArray();
        var calls = new int[2];
        int earlier = test == ParallelDeathCase.OutOfOrder ? 1 : 0;
        var timeout = TimeSpan.FromSeconds(10);
        using var entered = new Barrier(2);
        using var released = new ManualResetEventSlim();
        SqliteException? original = null;
        bool sqlFailure = test == ParallelDeathCase.SqlFailure;
        if (sqlFailure)
            sql($"CREATE TRIGGER fail_parallel_death AFTER INSERT ON character_dungeon_growth_receipts WHEN NEW.character_id={prior[0].Id} BEGIN SELECT RAISE(ABORT,'parallel death rollback'); END");
        store.SupportsConcurrentDeathWrites = true;
        try
        {
            int rejected = 0;
            if (test == ParallelDeathCase.OutOfOrder)
                That(instance.ObserveDeath(reporter, key, _ =>
                    {
                        Interlocked.Increment(ref rejected);
                        return new(DungeonRunOutcome.Rejected);
                    }).Length == 0 && rejected == 2, "全员拒绝后原击杀仍可重报");

            PartyDungeonNotice[] Kill() => instance.ObserveDeath(reporter, key, member =>
            {
                int index = ReferenceEquals(current[0].Actor.Session, member) ? 0 : 1;
                if (++calls[index] > 1) return observe(member);
                if (!instance.IsExecutingDeath || instance.IsExecuting || !current[index].Actor.Owner.IsExecuting ||
                    current[1 - index].Actor.Owner.IsExecuting || !entered.SignalAndWait(timeout))
                    throw new InvalidOperationException("两名队员必须在各自owner内同时进入死亡路径");
                // SQLite只支持单写者。同步点证明工作项重叠，随后明确控制真实提交顺序。
                if (index != earlier && !released.Wait(timeout))
                    throw new TimeoutException("另一成员没有完成死亡提交");
                try
                {
                    return index == 0 && test == ParallelDeathCase.Rejection
                        ? new(DungeonRunOutcome.Rejected) : observe(member);
                }
                catch (SqliteException error) when (sqlFailure && index == 0)
                {
                    original = error;
                    throw;
                }
                finally { if (index == earlier) released.Set(); }
            });

            PartyDungeonNotice[] notices;
            if (test == ParallelDeathCase.OutOfOrder)
                notices = Kill();
            else
            {
                if (sqlFailure)
                {
                    bool propagated = false;
                    try { Kill(); }
                    catch (SqliteException error) { propagated = ReferenceEquals(error, original); }
                    That(propagated, "原SQL异常以同一异常实例回传");
                    sql("DROP TRIGGER fail_parallel_death");
                }
                else Reject<InvalidOperationException>(() => Kill(), "部分拒绝返回成员账本不一致");
                That(calls.SequenceEqual([1, 1]) && ReferenceEquals(current[0].Actor.Session.Selected, prior[0]) &&
                    current[1].Actor.Session.Selected!.Revision > prior[1].Revision,
                    "首位失败后收口尾位已提交成员");
                notices = Kill();
            }
            That(rejected == (test == ParallelDeathCase.OutOfOrder ? 2 : 0) &&
                notices.Select(n => n.Recipient).SequenceEqual(current) &&
                notices.Select(n => n.Previous).SequenceEqual(prior) &&
                notices.All(n => n.Death is { Outcome: DungeonRunOutcome.Accepted, Receipt: not null }) &&
                calls.SequenceEqual(test == ParallelDeathCase.OutOfOrder ? [1, 1] : [2, 1]),
                "并行结果按原队序发布，续完只提交失败成员");
            return notices;
        }
        finally { store.SupportsConcurrentDeathWrites = false; }
    }
}
