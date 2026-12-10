using System.Collections.Immutable;

namespace DfoServer.Game.Dungeons;

internal sealed record PreparedDungeonGrowthWave(ImmutableArray<PreparedDungeonDeath> Deaths);

internal sealed partial class SinglePlayerDungeonRun
{
    internal const int MaximumGrowthWaveSize = 32;
    PreparedDungeonGrowthWave? pendingGrowthWave;

    // 在原角色 owner 内建立待提交波次。只在计算下一只怪的候选时临时推进死怪索引。
    internal PreparedDungeonGrowthWave? PrepareGrowthWave(IReadOnlyList<ConfirmedDungeonMonsterDeath> observations)
    {
        if (HasPendingDeath || HasPendingSettlement || Phase != SinglePlayerDungeonPhase.Dungeon ||
            !entry.IsOrdinary || entry.RaidEntry is not null || entry.Strongway2019TimeLimitSeconds is not null || entry.Marriage is not null || entry.IsAltar || entry.HasFreeCombatConsumption ||
            entry.IsRevisedBeast || entry.IsBossRush || entry.HellPartyMode != 0 ||
            observations.Count is < 2 or > MaximumGrowthWaveSize)
            return null;

        var candidates = ImmutableArray.CreateBuilder<PreparedDungeonDeath>(observations.Count);
        try
        {
            foreach (var observation in observations)
            {
                if (PrepareConfirmedDeath(observation).Pending is not { } prepared ||
                    prepared.Monster is not { IsBoss: false, IsSpecialChild: false, IsFriendly: false, CanReportDeath: true, AiCharacter: null } ||
                    prepared.Result.ClearFact is not null || prepared.Result.RoomClearFact is not null ||
                    prepared.Result.BossPositionUpdate is not null || prepared.Result.CulledMonsterKeys.Count != 0 ||
                    prepared.Result.Snapshot.Phase != Phase || prepared.Result.Snapshot.Identity != identity ||
                    prepared.TagEvildomClear is not null || prepared.ImperialArenaRound is not null)
                    return null;
                candidates.Add(prepared);
                pendingDeath = null;
                current.Dead.Add(observation.MonsterKey);
                combatSequences.Add(observation.CombatSequence);
                deaths.Add(observation.EventId, observation);
            }
            return pendingGrowthWave = new(candidates.MoveToImmutable());
        }
        finally
        {
            // 准备失败也不能在真正的死亡与清图索引里留下临时结果。
            if (pendingDeath is { } remainder) CancelUncommittedDeath(remainder);
            foreach (var candidate in pendingGrowthWave?.Deaths ?? candidates.ToImmutable())
            {
                current.Dead.Remove(candidate.Death.MonsterKey);
                combatSequences.Remove(candidate.Death.CombatSequence);
                deaths.Remove(candidate.Death.EventId);
            }
        }
    }

    internal bool IsPendingGrowthWave(PreparedDungeonGrowthWave wave) => ReferenceEquals(pendingGrowthWave, wave);

    // 只在冻结任何掉落前放弃批处理，原权威已签发事件仍由单怪入口复用。
    internal void CancelUnfrozenGrowthWave(PreparedDungeonGrowthWave wave)
    {
        if (!IsPendingGrowthWave(wave)) throw new InvalidOperationException("成长波次已失效");
        pendingGrowthWave = null;
    }

    internal bool IsPendingGrowthDeath(PreparedDungeonDeath prepared) => IsPendingDeath(prepared) ||
        pendingGrowthWave?.Deaths.Contains(prepared) == true;

    // 原 owner 在事务明确提交后发布。失败时保留同波候选及冻结掉落供原事件续完。
    internal void ConfirmCommittedGrowthWave(PreparedDungeonGrowthWave wave)
    {
        if (!IsPendingGrowthWave(wave)) throw new InvalidOperationException("成长波次已失效");
        pendingGrowthWave = null;
        foreach (var prepared in wave.Deaths)
        {
            pendingDeath = prepared;
            ConfirmDeath(prepared);
        }
    }
}
