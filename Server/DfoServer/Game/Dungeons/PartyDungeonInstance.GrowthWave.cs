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
            return prepared.Select(row => (row.Member, row.Member.Actor.Session.FreezeFormalKillWave(row.Candidate))).ToArray();
        }
        finally
        {
            if (!freezing)
                foreach (var row in prepared) row.Member.Actor.Session.CancelUnfrozenKillWave(row.Candidate);
        }
    });

    internal FormalDungeonDeathResult[] CommitMemberDeathWaves((PartyMember Member, GameSession.DungeonDeathWave Wave)[] rows,
        CharacterGrowthCatalog growth) => Execute(current =>
    {
        if (current.Length != rows.Length || !current.SequenceEqual(rows.Select(row => row.Member)))
            throw new InvalidOperationException("死亡波次与当前队伍名册不一致");
        var results = new FormalDungeonDeathResult[rows.Length];
        var failures = new ExceptionDispatchInfo?[rows.Length];
        if (store.SupportsConcurrentDeathWrites && rows.Length > 1 && !SharesMarriageLedger(current) &&
            rows.Select(row => row.Member.Actor.Owner.Account).Distinct(StringComparer.Ordinal).Count() == rows.Length)
            AccountOwners.Lease.ExecuteReservedMembers(rows.Select(row => row.Member.Actor.Owner).ToArray(), CommitAt);
        else
            for (int i = 0; i < rows.Length; i++) CommitAt(i);
        foreach (var failure in failures) failure?.Throw();
        foreach (var death in rows[0].Wave.Candidate.Wave.Deaths) deaths.Add(death.Death.MonsterKey);
        return results;

        void CommitAt(int index)
        {
            try { results[index] = rows[index].Member.Actor.Session.CommitFormalKillWave(rows[index].Wave, growth); }
            catch (Exception error) { failures[index] = ExceptionDispatchInfo.Capture(error); }
        }
    });
}
