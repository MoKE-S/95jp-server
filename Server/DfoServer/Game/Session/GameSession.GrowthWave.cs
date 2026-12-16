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
        PreparedDungeonGrowthWave Wave, DungeonKillExperienceCatalog Catalog, int MemberCount, ExperienceBonusContext Context,
        (Character Before, DungeonExperienceReward Reward, DateTimeOffset At)[] Rewards);

    internal sealed record DungeonDeathWave(DungeonDeathWaveCandidate Candidate, FormalDungeonReceipt Scene,
        bool Direct, int PrefixCount, GrowthWaveStep[] Inputs)
    {
        internal bool Deferred => PrefixCount < Inputs.Length;
    }

    // 仅在冻结完成时求一次。未规划的步骤和已规划但没有地面预留的步骤不是同一件事。
    internal static int EmptyDeathPrefix(GrowthWaveStep[] inputs, bool questUncertain)
    {
        if (questUncertain) return 0;
        int count = 0;
        while (count < inputs.Length && inputs[count] is { Quest: null, Pickup: null } step &&
            (step.Loot is null || step.Loot is { Grounds.IsEmpty: true, OrdinaryLukeDaily: null })) count++;
        return count;
    }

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
            // 无奖励子任务可能在每只死亡发布后立即归档并开启下一子任务。
            dungeon.QuestDrops?.Quests.Values.Any(QuestRelationProgress.ZeroRewardChild) == true ||
            dungeon.Entry.IsCosmo || dungeon.Entry.IsOrdinaryLuke || dungeon.BossRush is not null) return null;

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
            // 当前外部来源仅为公会。冻结本次资格，逐只仍在成长事务内复核，禁止嵌套开连接。
            var context = experienceBonuses?.Capture(new(baseline, ExperienceEvent.Kill, dungeon.Entry.DungeonId,
                clock.GetUtcNow().ToUnixTimeSeconds(), PremiumPcRoom, dungeon.Entry.ExperienceEquipmentModule)) ?? ExperienceBonusContext.Empty;
            var predicted = baseline;
            for (int index = 0; index < planned.Length; index++)
            {
                var death = pending.Deaths[index];
                var at = clock.GetUtcNow();
                var frozen = PlanFormalKill(dungeon, death, predicted, rewards, at, memberCount, context);
                var projection = frozen.Reward.Amount == 0 ? CharacterGrowthPlan.WithoutExperience(predicted, growth)
                    : CharacterGrowthPlan.AddExperience(predicted, frozen.Reward.Amount, growth);
                // 装备成长会改变后续掉落及经验模板，沿用逐怪提交。
                if (projection.Plan is not { } plan ||
                    items is not null && EquipmentGrowthPlan.Create(predicted, dungeon.Run, death, items, at, clock) is not null)
                {
                    return null;
                }
                planned[index] = (predicted, frozen.Reward, at);
                predicted = predicted with { Level = plan.TargetLevel, Learning = plan.Learning, Revision = checked(predicted.Revision + 1) };
            }
            accepted = true;
            return new DungeonDeathWaveCandidate(baseline, SelectionEpoch, dungeon.Run, pending, rewards, memberCount, context, planned);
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
        bool direct = HelperDirectPickupEnabled && items is not null && pieces is not null;
        // 任务抽样与普通掉落共用随机序列；跨级可能改变掉率。直拾只延迟发布，不依赖新入包的普通材料。
        bool questUncertain = dungeon.QuestDrops?.Items.Count > 0;
        bool ordered = questUncertain || candidate.Rewards.Any(x => x.Before.Level != candidate.Baseline.Level);
        var inputs = new GrowthWaveStep[candidate.Rewards.Length];
        var transient = transientVariousBuffs;
        var saved = candidate.Baseline.Inventory.VariousBuffs;
        for (int i = 0; i < inputs.Length; i++)
        {
            var death = candidate.Wave.Deaths[i];
            death.FreezeBattlePassActivity(dungeon.Run, timeProvider ?? TimeProvider.System);
            // 首只前没有任务抽样或等级演进；后续依赖事务内状态时仍逐只交错冻结。
            if (ordered && i != 0) continue;
            var (before, reward, at) = candidate.Rewards[i];
            inputs[i] = FreezeStep(dungeon, death, before, reward, at, saved, transient);
            var applied = inputs[i].Reward.AppliedVariousBuffs;
            saved = ConsumeWaveEffects(saved, applied);
            transient = ConsumeWaveEffects(transient, applied);
        }
        return new DungeonDeathWave(candidate, FormalReceipt(), direct, EmptyDeathPrefix(inputs, questUncertain), inputs);
    });

    static ImmutableArray<VariousBuffState> ConsumeWaveEffects(ImmutableArray<VariousBuffState> rows, ImmutableArray<int> applied) =>
        applied.IsDefaultOrEmpty ? rows : VariousBuffPolicy.Consume(rows, VariousBuffLifetime.EffectApplications, applied.ToHashSet());

    GrowthWaveStep FreezeStep(FormalDungeon dungeon, PreparedDungeonDeath death, Character before, DungeonExperienceReward reward,
        DateTimeOffset at, ImmutableArray<VariousBuffState> saved, ImmutableArray<VariousBuffState> transient)
    {
        var frozen = (death, reward, at,
            items is null ? default : EquipmentRarityBonusPolicy.Capture(before, items, at.ToUnixTimeSeconds(), dungeon.Entry.ExperienceEquipmentModule),
            epicPieceBonuses is null ? 0 : EpicPieceBonusDropPolicy.Capture(before, epicPieceBonuses, at.ToUnixTimeSeconds(), dungeon.Entry.ExperienceEquipmentModule));
        var live = saved.Concat(transient).Where(row => row.Active(at.ToUnixTimeMilliseconds())).OrderBy(row => row.BuffId).ToImmutableArray();
        var loot = FreezeFormalKillLoot(dungeon, death, before, frozen, live).Loot;
        var applied = dungeon.PendingVariousEffectApplications;
        dungeon.PendingVariousEffectApplications = [];
        return new(reward with { AppliedVariousBuffs = applied }, loot);
    }

    internal FormalDungeonDeathResult CommitFormalKillWave(DungeonDeathWave wave, CharacterGrowthCatalog growth) => owner.Execute(() =>
    {
        var candidate = wave.Candidate;
        var dungeon = RequireCurrentKillWave(candidate);
        var clock = timeProvider ?? TimeProvider.System;
        var transient = transientVariousBuffs;
        var draws = new List<(int Limit, int Value)>[wave.Inputs.Length];
        GrowthWaveStep Plan(Character expected, PreparedDungeonDeath death, int index)
        {
            if (index == 0) transient = transientVariousBuffs;
            var (before, reward, at) = candidate.Rewards[index];
            // 公会失效可能推迟升级；按上一只实际到账等级重算，不复用预测经验。
            if (before.Level != expected.Level)
                reward = PlanFormalKill(dungeon, death, expected, candidate.Catalog, at, candidate.MemberCount, candidate.Context).Reward;
            var step = wave.Inputs[index] ??= FreezeStep(dungeon, death, expected, reward, at, expected.Inventory.VariousBuffs, transient);
            transient = ConsumeWaveEffects(transient, step.Reward.AppliedVariousBuffs);
            int cursor = 0;
            int Draw(int limit)
            {
                // 事务重试仍按原事件和抽样次序复用，不能重新抽取任务物品。
                var rolls = draws[index] ??= [];
                if (cursor == rolls.Count) rolls.Add((limit, dungeon.Draw(limit)));
                var roll = rolls[cursor++];
                if (roll.Limit != limit) throw new InvalidOperationException("波次任务掉落重试输入不一致");
                return roll.Value;
            }
            var quest = dungeon.QuestDrops is not { } resources ? null : QuestDropPlan.Create(expected, dungeon.Entry, resources,
                death.Death.EventId, death.Death.Identity, death.Result.Snapshot.CurrentMap.Id, death.Monster.MonsterId,
                death.Monster.EnemyType, false, Draw, at, consumables?.TreasureHunterPotions);
            var pickup = wave.Direct && step.Loot is { } loot ? DungeonDirectPickupPlan.Create(expected, death, loot,
                quest?.Inventory.After ?? expected.Inventory, items!, pieces!, true, at, clock, directPickupGoldLimits) : null;
            return wave.Inputs[index] = step with { Quest = quest, Pickup = pickup,
                Reward = reward with { AppliedVariousBuffs = step.Reward.AppliedVariousBuffs } };
        }
        var committed = ((IDungeonGrowthWaveStore)repository).CommitDungeonGrowthWave(owner, Selected!, dungeon.Run, candidate.Wave, growth, Plan);
        transientVariousBuffs = transient;
        dungeon.Run.ConfirmCommittedGrowthWave(candidate.Wave);
        var portions = new List<ExperienceBonuses>(committed.Length);
        uint gained = 0, displayedProficiency = 0;
        for (int index = 0; index < committed.Length; index++)
        {
            var death = candidate.Wave.Deaths[index];
            var input = wave.Inputs[index];
            var result = committed[index];
            if (input.Loot is { } loot && !dungeon.Ground.PublishCommitted(death, loot, result.DirectPickup.GroundKeys))
                throw new InvalidOperationException("成长波次的原冻结掉落不能发布");
            var reward = input.Reward with { Bonuses = result.CommittedBonuses ?? input.Reward.Bonuses };
            RecordFormalKill(dungeon, death, reward, result);
            gained = checked(gained + result.GainedExperience);
            if (CharacterExperienceNotice.ShouldPublish(index == 0 ? candidate.Baseline.Level : committed[index - 1].Character.Level))
            {
                displayedProficiency = checked(displayedProficiency + result.ProficiencyGained);
                portions.Add(reward.Bonuses!.Applied(checked(result.GainedExperience + result.ProficiencyGained)));
            }
        }
        Selected = committed[^1].Character;
        var display = new ExperienceBonuses(Sum(portions.Select(part => part.Ordinary)), portions.SelectMany(part => part.Parts)
            .GroupBy(part => part.Source).OrderBy(group => group.Key)
            .Select(group => new ExperienceBonusPart(group.Key, Sum(group.Select(part => part.Amount)))).ToImmutableArray());
        var summary = wave.Inputs[^1].Reward with {
            AppliedVariousBuffs = wave.Inputs.SelectMany(input => input.Reward.AppliedVariousBuffs).Distinct().ToImmutableArray(),
            Amount = display.Total, Bonuses = display,
            GrowthContractExperience = display.Amount(ExperienceBonusSource.GrowthContract),
            PotionExperience = display.Amount(ExperienceBonusSource.Potion) };
        return new FormalDungeonDeathResult(DungeonRunOutcome.Accepted, FormalReceipt(), candidate.Wave.Deaths[^1].Death.MonsterKey,
            summary, PreviousLevel: candidate.Baseline.Level)
        {
            DirectPickup = new(committed.SelectMany(row => row.DirectPickup.GroundKeys).ToImmutableArray(),
                committed.SelectMany(row => row.DirectPickup.ChangedSlots).Distinct().ToImmutableArray(),
                committed.SelectMany(row => row.DirectPickup.EpicPieceIndexes).Distinct().ToImmutableArray(),
                committed.Any(row => row.DirectPickup.AccountMaterialsChanged),
                committed.SelectMany(row => row.DirectPickup.ChangedCurrencies).Distinct().ToImmutableArray()),
            QuestDropSlots = wave.Inputs.SelectMany(input => input.Quest?.Inventory.ChangedSlots ?? []).Distinct().ToArray(),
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

    // 会籍刷新不写角色资产；公会分项由逐怪事务复核。
    bool MatchesKillSnapshot(Character baseline) => Selected is { } current &&
        (ReferenceEquals(current, baseline) || current == baseline with { Guild = current.Guild });
}
