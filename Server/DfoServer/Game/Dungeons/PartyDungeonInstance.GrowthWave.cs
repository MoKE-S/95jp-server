using System.Runtime.ExceptionServices;
using DfoServer.Game.Accounts;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal sealed partial class PartyDungeonInstance
{
    internal (PartyMember Member, GameSession.DungeonDeathWave Wave)[] PrepareMemberDeathWaves(GameSession reporter,
        NativeDungeonDeathObservation[] inputs, DungeonKillExperienceCatalog rewards, CharacterGrowthCatalog growth) => Execute(current =>
    {
        if (pendingDeath is not null || pendingScene is not null || !current.Any(m => ReferenceEquals(m.Actor.Session, reporter)) ||
            inputs.Any(input => input.MonsterKey > ushort.MaxValue || deaths.Contains((ushort)input.MonsterKey))) return [];
        var prepared = new List<(PartyMember Member, GameSession.DungeonDeathWaveCandidate Candidate)>(current.Length);
        bool freezing = false;
        try
        {
            foreach (var member in current)
            {
                if (member.Actor.Session.PrepareFormalKillWave(inputs, rewards, growth, current.Length) is not { } candidate)
                    return [];
                prepared.Add((member, candidate));
            }
            freezing = true;
            var rows = prepared.Select(row => (row.Member, Wave: row.Member.Actor.Session.FreezeFormalKillWave(row.Candidate))).ToArray();
            // 任一成员尚有不确定掉落时，全队都不能先看到该只或越过它。
            int prefix = rows.Min(row => row.Wave.PrefixCount);
            for (int i = 0; i < rows.Length; i++)
                if (rows[i].Wave.PrefixCount != prefix) rows[i].Wave = rows[i].Wave with { PrefixCount = prefix };
            return rows;
        }
        finally
        {
            if (!freezing)
                foreach (var row in prepared) row.Member.Actor.Session.CancelUnfrozenKillWave(row.Candidate);
        }
    });

    internal FormalDungeonDeathResult[] CommitMemberDeathWaves((PartyMember Member, GameSession.DungeonDeathWave Wave)[] rows,
        CharacterGrowthCatalog growth, long queued, int parallelism = 4) => Execute(current =>
    {
        if (current.Length != rows.Length || !current.SequenceEqual(rows.Select(row => row.Member)))
            throw new InvalidOperationException("死亡波次与当前队伍名册不一致");
        bool concurrent = store.SupportsConcurrentDeathWrites && rows.Length > 1 && !SharesMarriageLedger(current) &&
            rows.Select(row => row.Member.Actor.Owner.Account).Distinct(StringComparer.Ordinal).Count() == rows.Length;
        var results = CommitWaveMembers(rows.Select(row => row.Member.Actor.Owner).ToArray(), concurrent, parallelism,
            index => rows[index].Member.Actor.Session.CommitFormalKillWave(rows[index].Wave, growth), queued);
        foreach (var death in rows[0].Wave.Candidate.Wave.Deaths) deaths.Add(death.Death.MonsterKey);
        return results;
    });

    // 所有独立事务均返回后才按原名册顺序传播首个异常；不能把一位的失败变成其余人的取消。
    internal static FormalDungeonDeathResult[] CommitWaveMembers(AccountOwners.Lease[] owners, bool concurrent,
        int parallelism, Func<int, FormalDungeonDeathResult> commit, long queued)
    {
        int count = owners.Length;
        long scheduled = DirectoryMetrics.StartScheduling();
        var results = new FormalDungeonDeathResult[count];
        var failures = new ExceptionDispatchInfo?[count];
        if (concurrent) AccountOwners.Lease.ExecuteReservedMembers(owners, CommitAt, parallelism);
        else for (int i = 0; i < count; i++) CommitAt(i);
        foreach (var failure in failures) failure?.Throw();
        return results;

        void CommitAt(int index)
        {
            DirectoryMetrics.Scheduled("wave.memberStart", scheduled);
            DirectoryMetrics.Scheduled("wave.dispatchToMember", queued);
            try { results[index] = commit(index); }
            catch (Exception error) { failures[index] = ExceptionDispatchInfo.Capture(error); }
        }
    }
}
