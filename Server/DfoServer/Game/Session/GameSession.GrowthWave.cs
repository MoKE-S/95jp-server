using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    internal sealed record DungeonDeathWaveCandidate(Character Baseline, long Epoch, SinglePlayerDungeonRun Run,
        PreparedDungeonGrowthWave Wave, (Character Before, DungeonExperienceReward Reward, DateTimeOffset At)[] Rewards);

    internal sealed record DungeonDeathWave(DungeonDeathWaveCandidate Candidate, FormalDungeonReceipt Scene,
        (DungeonExperienceReward Reward, FrozenDungeonGroundDeath? Loot)[] Inputs);

    internal bool InFormalKillWaveContext => Phase == SessionPhase.Dungeon && formalDungeon is not null;

    internal bool CanBufferOrdinaryKill(uint key) => key <= ushort.MaxValue && owner.Execute(() =>
        formalDungeon is { } dungeon && dungeon.Run.CurrentLivingMonster((ushort)key) is
            { IsBoss: false, IsSpecialChild: false, AiCharacter: null, IsFriendly: false, CanReportDeath: true });

    internal DungeonDeathWaveCandidate? PrepareFormalKillWave(NativeDungeonDeathObservation[] observations,
        DungeonKillExperienceCatalog rewards, CharacterGrowthCatalog growth, int memberCount) => owner.Execute(() =>
    {
        if (!CanMutatePartyDungeonCore(observingDeath: true) || !Ready || Selected is not { } baseline ||
            !InFormalKillWaveContext || formalDungeon is not { } dungeon || repository is not IDungeonGrowthWaveStore ||
            dungeon.Run.HasPendingDeath || dungeon.Ground.HasPendingOperation || HasPendingQuestScene ||
            dungeon.QuestDrops?.Items.Count > 0 ||
            dungeon.QuestDrops?.Quests.Values.Any(QuestRelationProgress.ZeroRewardChild) == true || HelperDirectPickupEnabled ||
            dungeon.Entry.IsCosmo || dungeon.Entry.IsOrdinaryLuke || dungeon.BossRush is not null ||
            baseline.Inventory.VariousBuffs.Any(buff => buff.Lifetime == VariousBuffLifetime.EffectApplications) ||
            transientVariousBuffs.Any(buff => buff.Lifetime == VariousBuffLifetime.EffectApplications)) return null;

        var identity = dungeon.Run.Snapshot.Identity;
        var issued = new List<ConfirmedDungeonMonsterDeath>(observations.Length);
        foreach (var observation in observations)
        {
            if (observation.MonsterKey > ushort.MaxValue || dungeon.Run.CurrentLivingMonster((ushort)observation.MonsterKey) is not
                { IsBoss: false, IsSpecialChild: false, AiCharacter: null, IsFriendly: false, CanReportDeath: true } target ||
                dungeon.DropPlans.GetValueOrDefault(target.ObjectKey) is { AcceptsAntoniumDropBonus: true } or { OrdinaryLukeDailySource: not null } ||
                riftNamedEpics?.Applies(dungeon.Entry, target) == true)
                return null;
            var authorized = dungeon.Authority.ValidateAndIssue(dungeon.Run, identity, observation);
            if (authorized.Death is not { } death) return null;
            issued.Add(death);
        }
        var pending = dungeon.Run.PrepareGrowthWave(issued);
        if (pending is null) return null;
        bool accepted = false;
        try
        {
            var clock = timeProvider ?? TimeProvider.System;
            var planned = new (Character Before, DungeonExperienceReward Reward, DateTimeOffset At)[issued.Count];
            var predicted = baseline;
            for (int index = 0; index < planned.Length; index++)
            {
                var death = pending.Deaths[index];
                var at = clock.GetUtcNow();
                var frozen = PlanFormalKill(dungeon, death, predicted, rewards, at, memberCount);
                var projection = frozen.Reward.Amount == 0 ? CharacterGrowthPlan.WithoutExperience(predicted, growth)
                    : CharacterGrowthPlan.AddExperience(predicted, frozen.Reward.Amount, growth);
                // 公会资格的事务复核及装备变更可能改变后续规划输入，沿用逐怪提交。
                if (projection.Plan is not { } plan ||
                    frozen.Reward.Bonuses?.GuildEntitlement is not null ||
                    items is not null && EquipmentGrowthPlan.Create(predicted, dungeon.Run, death, items, at, clock) is not null)
                {
                    return null;
                }
                planned[index] = (predicted, frozen.Reward, at);
                predicted = predicted with { Level = plan.TargetLevel, Learning = plan.Learning, Revision = checked(predicted.Revision + 1) };
            }
            accepted = true;
            return new DungeonDeathWaveCandidate(baseline, SelectionEpoch, dungeon.Run, pending, planned);
        }
        finally
        {
            if (!accepted) dungeon.Run.CancelUnfrozenGrowthWave(pending);
        }
    });

    internal void CancelUnfrozenKillWave(DungeonDeathWaveCandidate candidate) => owner.Execute(() =>
    {
        candidate.Run.CancelUnfrozenGrowthWave(candidate.Wave);
        return true;
    });

    internal DungeonDeathWave FreezeFormalKillWave(DungeonDeathWaveCandidate candidate) => owner.Execute(() =>
    {
        var dungeon = RequireCurrentKillWave(candidate);
        var inputs = candidate.Wave.Deaths.Select((death, index) =>
        {
            var (before, reward, at) = candidate.Rewards[index];
            death.FreezeBattlePassActivity(dungeon.Run, timeProvider ?? TimeProvider.System);
            var frozen = (death, reward, at,
                items is null ? default : EquipmentRarityBonusPolicy.Capture(before, items, at.ToUnixTimeSeconds(), dungeon.Entry.ExperienceEquipmentModule),
                epicPieceBonuses is null ? 0 : EpicPieceBonusDropPolicy.Capture(before, epicPieceBonuses, at.ToUnixTimeSeconds(), dungeon.Entry.ExperienceEquipmentModule));
            return (reward, FreezeFormalKillLoot(dungeon, death, before, frozen).Loot);
        }).ToArray();
        return new DungeonDeathWave(candidate, FormalReceipt(), inputs);
    });

    internal FormalDungeonDeathResult CommitFormalKillWave(DungeonDeathWave wave, CharacterGrowthCatalog growth) => owner.Execute(() =>
    {
        var candidate = wave.Candidate;
        var dungeon = RequireCurrentKillWave(candidate);
        var committed = ((IDungeonGrowthWaveStore)repository).CommitDungeonGrowthWave(owner, Selected!, dungeon.Run, candidate.Wave, wave.Inputs, growth,
            dungeon.QuestDrops is not { } resources ? null : (expected, death, index) => QuestDropPlan.Create(expected, dungeon.Entry, resources,
                death.Death.EventId, death.Death.Identity, death.Result.Snapshot.CurrentMap.Id, death.Monster.MonsterId,
                death.Monster.EnemyType, false, dungeon.Draw, candidate.Rewards[index].At, consumables?.TreasureHunterPotions));
        dungeon.Run.ConfirmCommittedGrowthWave(candidate.Wave);
        var portions = new List<ExperienceBonuses>(committed.Length);
        uint gained = 0, displayedProficiency = 0;
        for (int index = 0; index < committed.Length; index++)
        {
            var death = candidate.Wave.Deaths[index];
            var input = wave.Inputs[index];
            var result = committed[index];
            if (input.Loot is { } loot && !dungeon.Ground.PublishCommitted(death, loot))
                throw new InvalidOperationException("成长波次的原冻结掉落不能发布");
            var reward = input.Reward with { Bonuses = result.CommittedBonuses ?? input.Reward.Bonuses };
            RecordFormalKill(dungeon, death, reward, result);
            gained = checked(gained + result.GainedExperience);
            if (CharacterExperienceNotice.ShouldPublish(candidate.Rewards[index].Before.Level))
            {
                displayedProficiency = checked(displayedProficiency + result.ProficiencyGained);
                portions.Add(reward.Bonuses!.Applied(checked(result.GainedExperience + result.ProficiencyGained)));
            }
        }
        Selected = committed[^1].Character;
        var display = new ExperienceBonuses(Sum(portions.Select(part => part.Ordinary)), portions.SelectMany(part => part.Parts)
            .GroupBy(part => part.Source).OrderBy(group => group.Key)
            .Select(group => new ExperienceBonusPart(group.Key, Sum(group.Select(part => part.Amount)))).ToImmutableArray());
        var summary = wave.Inputs[^1].Reward with { Amount = display.Total, Bonuses = display,
            GrowthContractExperience = display.Amount(ExperienceBonusSource.GrowthContract),
            PotionExperience = display.Amount(ExperienceBonusSource.Potion) };
        return new FormalDungeonDeathResult(DungeonRunOutcome.Accepted, FormalReceipt(), candidate.Wave.Deaths[^1].Death.MonsterKey,
            summary, PreviousLevel: candidate.Baseline.Level)
        {
            GainedExperience = gained, ProficiencyGained = displayedProficiency, PreviousQuests = candidate.Baseline.ActiveMainQuests,
            Adventure = committed.LastOrDefault(result => result.Adventure is not null)?.Adventure,
            BattlePassMissionClock = candidate.Wave.Deaths.LastOrDefault(death => death.BattlePassActivity is not null)?.BattlePassActivity?.Clock
        };

        static uint Sum(IEnumerable<uint> amounts) => amounts.Aggregate(0U, (sum, value) => checked(sum + value));
    });

    FormalDungeon RequireCurrentKillWave(DungeonDeathWaveCandidate candidate)
    {
        if (SelectionEpoch != candidate.Epoch || !MatchesKillSnapshot(candidate.Baseline) ||
            formalDungeon is not { } dungeon || !ReferenceEquals(dungeon.Run, candidate.Run) || !dungeon.Run.IsPendingGrowthWave(candidate.Wave))
            throw new InvalidOperationException("成长波次的副本或角色快照已变化");
        return dungeon;
    }

    // 会籍刷新不写角色资产；可计公会经验的击杀在准备阶段已回退到逐怪路径。
    bool MatchesKillSnapshot(Character baseline) => Selected is { } current &&
        (ReferenceEquals(current, baseline) || current == baseline with { Guild = current.Guild });
}
