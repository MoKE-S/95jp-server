using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Game.Quests;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // reward必须来自明确业务规则。此入口不生成额度，不接诊断死亡或网络字段。
    // 成功返回后调用方在原owner内确认死亡并发布Selected；这里不修改实例或发送通知。
    public DungeonGrowthCommit CommitDungeonGrowth(AccountOwners.Lease owner, Character expected,
        SinglePlayerDungeonRun run, PreparedDungeonDeath prepared, DungeonExperienceReward reward, CharacterGrowthCatalog catalog,
        FrozenDungeonGroundDeath? loot = null, QuestDropPlan? questDrops = null, DfoServer.Game.Inventory.Services.EquipmentGrowthPlan? equipmentGrowth = null,
        DfoServer.Game.Raids.AntonRaidBattle.FiendwarTitleDeath? fiendwarTitle = null,
        DungeonDirectPickupPlan? directPickup = null,
        SpecialDungeonClearRewardPlan? specialClearReward = null) => owner.Execute(() =>
    {
        ValidateCommitDungeonGrowth(owner, expected, run, prepared, reward, catalog, loot, questDrops, equipmentGrowth, fiendwarTitle, directPickup, specialClearReward);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitDungeonGrowth", deferred: true);
        using var tx = write.Transaction;
        var result = CommitDungeonGrowthInTransaction(db, tx, owner, expected, run, prepared, reward, catalog, loot, questDrops, equipmentGrowth, fiendwarTitle, directPickup, specialClearReward);
        InventoryItemRead? itemRead = !result.Duplicate
            ? PrepareInventoryItemRead(db, tx, owner.Account, result.Character.Id, result.Character.Inventory, result.Character.Inventory)
            : null;
        tx.Commit();
        if (result.Adventure is not null) owner.Display.GrowthCommitted();
        if (!result.Duplicate && itemRead is not null) RememberInventoryItems(result.Character.Inventory, itemRead);
        if (!run.Entry.IsAltar) CacheDungeonLoot(owner, expected, prepared, loot);
        return result;
    });

    internal void ValidateCommitDungeonGrowth(AccountOwners.Lease owner, Character expected, SinglePlayerDungeonRun run, PreparedDungeonDeath prepared, DungeonExperienceReward reward, CharacterGrowthCatalog catalog, FrozenDungeonGroundDeath? loot, QuestDropPlan? questDrops, DfoServer.Game.Inventory.Services.EquipmentGrowthPlan? equipmentGrowth, DfoServer.Game.Raids.AntonRaidBattle.FiendwarTitleDeath? fiendwarTitle, DungeonDirectPickupPlan? directPickup, SpecialDungeonClearRewardPlan? specialClearReward, PreparedDungeonGrowthWave? wave = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(reward);
        ArgumentNullException.ThrowIfNull(catalog);
        if (run.Entry.IsAltar)
        {
            if (loot is not null || equipmentGrowth is not null)
                throw new InvalidDataException("祭坛任务死亡不接入普通掉落或装备成长");
            ValidateCommitAltarQuestDeath(owner, expected, run, prepared, reward, catalog, questDrops); return;
        }
        ulong amount = reward.Amount;
        bool noKillExperience = run.Entry.DisableMonsterAndClearExperience || run.Entry.ExperienceWeight == 0;
        if (run.TagEvildomLife is not null || !(wave is null ? run.IsPendingDeath(prepared) :
            run.IsPendingGrowthWave(wave) && wave.Deaths.Contains(prepared)) || prepared.Death.Identity.CharacterId != expected.Id ||
            (noKillExperience ? amount != 0 : amount == 0) ||
            string.IsNullOrWhiteSpace(reward.RuleId) || reward.RuleId.Length > 128 || reward.MonsterId != prepared.Monster.MonsterId ||
            reward.MonsterLevel != prepared.Monster.CandidateLevel || reward.ResourceSource != DungeonKillExperienceCatalog.ResourcePath)
            throw new InvalidDataException("成长提交需要本角色当前实例的待提交死亡及符合副本声明的经验");
        var death = prepared.Death;
        if (fiendwarTitle is not null && (!ReferenceEquals(fiendwarTitle.Run, run) || !ReferenceEquals(fiendwarTitle.Death, prepared)))
            throw new InvalidDataException("漩涡成就凭证不属于原死亡候选");
        var identity = death.Identity;
        if (equipmentGrowth is not null && (!ReferenceEquals(equipmentGrowth.Expected, expected) ||
            equipmentGrowth.EventId != death.EventId || equipmentGrowth.Identity != identity))
            throw new InvalidDataException("装备成长不是原死亡和角色的冻结规划");
        if (questDrops is not null && (!ReferenceEquals(questDrops.Expected,expected) || questDrops.EventId != death.EventId ||
            questDrops.Identity != identity || questDrops.MapId != prepared.Result.Snapshot.CurrentMap.Id))
            throw new InvalidDataException("任务掉落不是原死亡、角色和地图的冻结规划");
    }

    // 复用原入口校验；只参加传入事务，提交后的发布仍归调用方。
    internal DungeonGrowthCommit CommitDungeonGrowthInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, Character expected, SinglePlayerDungeonRun run, PreparedDungeonDeath prepared, DungeonExperienceReward reward, CharacterGrowthCatalog catalog, FrozenDungeonGroundDeath? loot, QuestDropPlan? questDrops, DfoServer.Game.Inventory.Services.EquipmentGrowthPlan? equipmentGrowth, DfoServer.Game.Raids.AntonRaidBattle.FiendwarTitleDeath? fiendwarTitle, DungeonDirectPickupPlan? directPickup, SpecialDungeonClearRewardPlan? specialClearReward, PreparedDungeonGrowthWave? wave = null) =>
        CommitDungeonGrowthInTransaction(db, tx, owner, expected, run, prepared, reward, catalog, loot, questDrops, equipmentGrowth,
            fiendwarTitle, directPickup, specialClearReward, wave, null);

    DungeonGrowthCommit CommitDungeonGrowthInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, Character expected, SinglePlayerDungeonRun run, PreparedDungeonDeath prepared, DungeonExperienceReward reward, CharacterGrowthCatalog catalog, FrozenDungeonGroundDeath? loot, QuestDropPlan? questDrops, DfoServer.Game.Inventory.Services.EquipmentGrowthPlan? equipmentGrowth, DfoServer.Game.Raids.AntonRaidBattle.FiendwarTitleDeath? fiendwarTitle, DungeonDirectPickupPlan? directPickup, SpecialDungeonClearRewardPlan? specialClearReward, PreparedDungeonGrowthWave? wave, MariaWave? waveBatch)
    {
        ValidateCommitDungeonGrowth(owner, expected, run, prepared, reward, catalog, loot, questDrops, equipmentGrowth, fiendwarTitle, directPickup, specialClearReward, wave);
        if (run.Entry.IsAltar)
            return CommitAltarQuestDeathInTransaction(db, tx, owner, expected, run, prepared, reward, catalog, questDrops);
        ulong amount = reward.Amount;
        var death = prepared.Death;
        var identity = death.Identity;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        MariaGrowthPreflight? mariaPreflight = null;
        if (waveBatch is not null && !ReferenceEquals(prepared, wave!.Deaths[0]))
        {
            // 同一事务已经锁定原角色并排除整波重复事件；expected 只能来自上一只的真实结果。
            mariaPreflight = new(expected, false, 0, 0, reward.Bonuses, waveBatch.Accounts);
        }
        else if (db is MySqlConnection maria && equipmentGrowth is null && specialClearReward is null &&
            !RequiresFullDungeonGrowthRead(expected, questDrops, quests))
            mariaPreflight = ReadMariaGrowthPreflight(maria, (MySqlTransaction)tx, owner, expected, prepared, reward,
                questDrops, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        bool duplicate = mariaPreflight?.Duplicate ?? false;
        uint gained = 0, proficiencyGained = 0;
        if (mariaPreflight is not null)
        {
            gained = mariaPreflight.Gained;
            proficiencyGained = mariaPreflight.ProficiencyGained;
        }
        else
        {
            DirectoryBind(command, "@id", expected.Id);
            DirectoryBind(command, "@event", death.EventId.ToString("N"));
            command.CommandText = """
                SELECT account,instance_id,quest_id,task_attempt,epoch,map_id,monster_key,combat_sequence,amount,
                  rule_id,resource_source,monster_id,monster_level,before_experience,after_experience,proficiency_gain
                FROM character_dungeon_growth_receipts WHERE character_id=@id AND event_id=@event
                """;
            using var reader = command.ExecuteReader();
            duplicate = reader.Read();
            if (duplicate && (DirectoryName(reader, 0) != owner.Account || DirectoryName(reader, 1) != identity.InstanceId.ToString("N") ||
                reader.GetInt64(2) != identity.QuestId || reader.GetInt64(3) != identity.TaskAttempt || reader.GetInt64(4) != identity.Epoch ||
                reader.GetInt64(5) != prepared.Result.Snapshot.CurrentMap.Id || reader.GetInt64(6) != death.MonsterKey ||
                reader.GetInt64(7) != death.CombatSequence || reader.GetInt64(8) != checked((long)amount) ||
                DirectoryName(reader, 9) != reward.RuleId || DirectoryName(reader, 10) != reward.ResourceSource ||
                reader.GetInt64(11) != reward.MonsterId || reader.GetInt64(12) != reward.MonsterLevel))
                throw new InvalidDataException("同一成长事件ID的来源或奖励被修改");
            if (duplicate)
            {
                gained = checked((uint)(reader.GetInt64(14) - reader.GetInt64(13)));
                proficiencyGained = checked((uint)reader.GetInt64(15));
            }
        }
        var current = duplicate || equipmentGrowth is not null || specialClearReward is not null
            ? Require(db, tx, owner.Account, expected.Name, duplicate ? null : expected.Inventory)
            : mariaPreflight?.Character ?? ReadDungeonGrowthCharacter(db, tx, owner.Account, expected, questDrops);
        if (current.Id != expected.Id)
            throw new InvalidOperationException("成长角色或账号已变化");
        // 同ID重读返回当前持久角色；不根据旧expected再次加经验，也不重发清图事实。
        if (duplicate)
        {
            VerifyFrozenDungeonLoot(db, tx, owner, expected.Id, prepared.Death.EventId, loot);
            CommitOrdinaryLukeDrop(db, tx, owner, run, prepared, loot, verifyOnly: true);
            VerifyQuestDrops(db,tx,owner.Account,expected.Id,prepared.Death.EventId,questDrops);
            current = ObserveMarriageClearInTransaction(db, tx, owner, run, prepared, current, MarriageResources, verifyOnly: true);
            SaveOrVerifyQuestClear(db, tx, owner, run, prepared, current, verifyOnly: true);
            var replayBonuses = ReadCommittedGuildExperience(db, tx, expected.Id, death.EventId, reward.Bonuses);
            var replayDirectPickup = ReadDirectPickupCommit(db, tx, owner, current, loot, directPickup);
            // 提交返回丢失时Session仍持有旧装备；仅回放与已落库结果完全一致的成长投影，不再次写资产。
            var replayEquipment = equipmentGrowth?.Changes.Where(change =>
                current.Inventory.Find(change.After.Position) == change.After).ToImmutableArray() ?? [];
            var replaySpecialSlots = specialClearReward is null ? [] :
                specialClearReward.Plan.ChangedSlots.Where(slot =>
                    current.Inventory.Find(slot)?.Core == specialClearReward.Plan.AfterIndex.Find(slot)?.Core).ToImmutableArray();
            return new DungeonGrowthCommit(current, true, gained, proficiencyGained)
            {
                CommittedBonuses = replayBonuses,
                EquipmentChanges = replayEquipment,
                DirectPickup = replayDirectPickup,
                SpecialClearRewardSlots = replaySpecialSlots,
                SpecialClearRewardMailOverflow = specialClearReward is { Plan.OverflowItems.IsEmpty: false }
            };
        }
        var committedBonuses = waveBatch is not null ? waveBatch.Recheck(reward.Bonuses) :
            mariaPreflight?.Bonuses ?? RevalidateGuildExperience(db, tx, owner.Account, expected.Id,
            reward.Bonuses, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (committedBonuses is not null) amount = committedBonuses.Total;
        var result = amount == 0 ? CharacterGrowthPlan.WithoutExperience(expected, catalog) : CharacterGrowthPlan.AddExperience(expected, amount, catalog);
        if (!result.Success)
            throw new InvalidDataException("成长候选被拒绝: " + result.Failure);
        var plan = result.Plan!;
        if (current.Revision != plan.Revision || current.Level != plan.PreviousLevel || current.Job != plan.Job ||
            current.GrowType != plan.GrowType || !SameLearning(current.Learning, plan.Before) ||
            !current.ActiveMainQuests.SequenceEqual(expected.ActiveMainQuests) ||
            !QuestCycle.Same(current,expected) ||
            !current.Skills.OrderBy(skill => skill.Id).SequenceEqual(expected.Skills.OrderBy(skill => skill.Id)))
            throw new InvalidOperationException("成长revision或完整学习前提已变化");
        command.Parameters.Clear();
        DirectoryBind(command, "@id", expected.Id);
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        var inventory = questDrops?.Inventory;
        if (inventory is not null)
            ValidateInventoryPlan(expected, inventory);
        var inventoryPlan = inventory;
        if (equipmentGrowth is not null)
        {
            ValidateInventoryPlan(expected, equipmentGrowth.Inventory);
            if (equipmentGrowth.Inventory.CharacterPrecondition?.IsExpired() == true ||
                inventoryPlan?.CharacterPrecondition?.IsExpired() == true)
                throw new DfoServer.Game.Inventory.Models.InventoryQualificationExpiredException();
            var after = inventoryPlan?.After ?? expected.Inventory;
            foreach (var change in equipmentGrowth.Changes)
            {
                if (after.Find(change.Before.Position) != change.Before || change.After.Uid != change.Before.Uid ||
                    change.After.Position != change.Before.Position)
                    throw new InvalidOperationException("装备成长不能覆盖同笔任务掉落或替换实例身份");
                after = after with { Items = after.Items.Replace(change.Before, change.After) };
            }
            inventoryPlan = new(expected.Inventory, after, "dungeon_equipment_growth", equipmentGrowth.Inventory.CharacterPrecondition);
        }
        var appliedDirectPickup = directPickup is { IsExpired: false } ? directPickup : null;
        if (appliedDirectPickup is not null)
        {
            if (!ReferenceEquals(appliedDirectPickup.Expected, expected) || !ReferenceEquals(appliedDirectPickup.Death, prepared) ||
                !ReferenceEquals(appliedDirectPickup.Loot, loot) ||
                !SameInventory(appliedDirectPickup.Before,
                    new DfoServer.Game.Inventory.Models.InventoryPlan(inventoryPlan?.After ?? expected.Inventory,
                        inventoryPlan?.After ?? expected.Inventory, "direct_pickup_before")))
                throw new InvalidDataException("直入包规划必须属于原死亡及同笔任务材料、装备成长之后的库存");
            if (!appliedDirectPickup.Entries.IsEmpty)
                inventoryPlan = inventoryPlan is null
                    ? new(expected.Inventory, appliedDirectPickup.After, "dungeon_direct_pickup", new(expected))
                    : inventoryPlan.WithAfter(appliedDirectPickup.After);
        }
        if (specialClearReward is not null)
        {
            var expectedBefore = inventoryPlan?.After ?? expected.Inventory;
            if (!ReferenceEquals(specialClearReward.Expected, expected) || !ReferenceEquals(specialClearReward.Death, prepared) ||
                !SameInventory(expectedBefore, specialClearReward.Plan) ||
                specialClearReward.Plan.CharacterPrecondition?.MatchesIdentity(expected) == false)
                throw new InvalidDataException("特殊地下城通关奖励规划必须基于同笔击杀的当前库存");
            if (specialClearReward.Plan.Changed)
                inventoryPlan = inventoryPlan is null
                    ? new(expected.Inventory, specialClearReward.Plan.After, specialClearReward.Plan.Reason,
                        specialClearReward.Plan.CharacterPrecondition, specialClearReward.Plan.OverflowItems)
                    {
                        OverflowMailSender = specialClearReward.Plan.OverflowMailSender,
                        OverflowMailText = specialClearReward.Plan.OverflowMailText
                    }
                    : inventoryPlan.WithAfter(specialClearReward.Plan.After,
                        overflowItems: inventoryPlan.OverflowItems.IsEmpty
                            ? specialClearReward.Plan.OverflowItems
                            : inventoryPlan.OverflowItems.AddRange(specialClearReward.Plan.OverflowItems),
                        overflowMailSender: specialClearReward.Plan.OverflowMailSender,
                        overflowMailText: specialClearReward.Plan.OverflowMailText);
        }
        if (!reward.AppliedVariousBuffs.IsDefaultOrEmpty)
        {
            var before = inventoryPlan?.After ?? expected.Inventory;
            var after = before with { VariousBuffs = Game.Inventory.Services.VariousBuffPolicy.Consume(before.VariousBuffs,
                Game.Inventory.Models.VariousBuffLifetime.EffectApplications, reward.AppliedVariousBuffs.ToHashSet()) };
            if (!after.VariousBuffs.SequenceEqual(before.VariousBuffs))
                inventoryPlan = inventoryPlan is null ? new(expected.Inventory, after, "various_buff_effect_application", new(expected)) : inventoryPlan.WithAfter(after);
        }
        var inventoryCharacter = inventoryPlan is null ? current : CommitInventoryInTransaction(db, tx, owner, current, expected, inventoryPlan,
            waveBatch: waveBatch);
        DirectoryBind(command, "@revision", inventoryCharacter.Revision);
        DirectoryBind(command, "@increment", inventoryPlan?.Changed == true ? 0 : 1);
        DirectoryBind(command, "@level", plan.TargetLevel);
        DirectoryBind(command, "@experience", checked((long)plan.Learning.Experience));
        command.CommandText = """
            UPDATE characters SET level=@level,experience=@experience,revision=revision+@increment
            WHERE id=@id AND account=@account AND revision=@revision
            """;
        bool mariaDb = db is MySqlConnection;
        MySqlBatchCommand? characterUpdateBatch = mariaDb && waveBatch is null ? ToMariaBatchCommand(command) : null;
        if (!mariaDb && command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("成长revision或账号已变化");
        // 自动等级、双树余额和既有主树投影随同一经验事实提交。
        bool learningChanged = !SameLearningSkills(current.Learning, plan.Learning);
        if (learningChanged)
            WriteLearning(db, tx, expected.Id, plan.Learning);
        bool skillsChanged = !current.Skills.SequenceEqual(plan.Learning.Trees.Single(tree => tree.Context == plan.Learning.ActiveContext).Skills
            .Select(skill => new CharacterSkill(skill.Id, skill.Level)).OrderBy(skill => skill.Id));
        if (skillsChanged)
            WriteCanonicalSkills(db, tx, expected.Id, plan.Learning);
        // 副本击杀经验计入冒险团：按角色更新前的有效位置推进里程，满级部分按资源倍率折算。
        AdventureProgressionCommit? adventureCommit = null;
        var mariaBatchState = mariaPreflight?.BatchState;
        if (mariaBatchState is null && db is MySqlConnection mariaConnection)
            mariaBatchState = ReadMariaGrowthAccountState(mariaConnection, (MySqlTransaction)tx, owner, expected);
        if (CreditAdventure(db, tx, owner.Account, expected.Id, AdventureCreditSource.Earned, amount,
                EffectivePosition(current.Level, current.Learning.Experience), current.Level, plan.TargetLevel,
                DateTimeOffset.UtcNow, mariaBatchState) is { } credit)
            adventureCommit = WriteAdventureCredit(db, tx, owner.Account, credit, AdventureCreditSource.Earned, adventureCatalog!, mariaBatchState);
        // 熟练度与角色经验同源：满级溢出全额、跨过95级入口线只计入口线以上部分。
        // 回执保存这笔经验里真正记入熟练度的额度，重复报告与显示层都按同一有效经验回放。
        bool proficiencyChanged = false;
        ProficiencyProgress? proficiencyAfter = null;
        ProficiencyProgress? proficiencyBefore = null;
        if (current.DungeonState is { } dungeonState)
        {
            var before = new ProficiencyProgress(dungeonState.ProficiencyLevel, dungeonState.ProficiencyExperience);
            proficiencyBefore = before;
            var proficiencyGain = ProficiencyProgression.Gain(plan.PreviousLevel, plan.Before.Experience, checked((uint)amount), catalog);
            if (ProficiencyProgression.Advance(before, proficiencyGain, catalog) is { } proficiency)
            {
                proficiencyAfter = proficiency.After;
                proficiencyChanged = true;
                proficiencyGained = checked((uint)proficiency.Credited);
            }
        }
        bool batchFrozenLoot = mariaDb && fiendwarTitle is null && questDrops is null && loot?.OrdinaryLukeDaily is null;
        bool batchQuestConditions = batchFrozenLoot && prepared.Result.ClearFact is null && prepared.Result.RoomClearFact is null;
        ActiveMainQuest[]? projectedActive = null;
        if (mariaBatchState is not null) ApplyGrowthBattlePass();
        if (mariaDb)
        {
            var growthWrites = waveBatch?.Writes ?? new MariaDbRowCountWrites();
            // 任务掉落回执引用成长回执，普通卢克先确认首掉资格。存在中间写入时保留原顺序。
            if (batchFrozenLoot && waveBatch is null) SaveFrozenDungeonLoot(db, tx, owner, expected, prepared, loot, growthWrites);
            if (batchQuestConditions && waveBatch is null) UpdateGrowthQuestConditions(growthWrites);
            ExecuteMariaDbGrowthWriteBatch(db, tx, characterUpdateBatch!, owner, expected, prepared, reward, plan,
                proficiencyBefore, proficiencyChanged ? proficiencyAfter : null, proficiencyGained, committedBonuses, mariaBatchState, growthWrites, waveBatch);
        }
        else
        {
            if (proficiencyChanged) WriteProficiency(db, tx, owner.Account, expected.Id, proficiencyBefore!.Value, proficiencyAfter!.Value);
            WriteDungeonGrowthReceipt(db, tx, owner, expected, prepared, reward, plan, proficiencyGained);
            SaveCommittedGuildExperience(db, tx, expected.Id, death.EventId, committedBonuses);
        }
        RecordFiendwarTitleDeath(db, tx, owner, fiendwarTitle);
        if (questDrops is not null) SaveQuestDrops(db,tx,owner.Account,questDrops,inventoryCharacter.Inventory, waveBatch?.Writes);
        CommitOrdinaryLukeDrop(db, tx, owner, run, prepared, loot);
        if (!batchFrozenLoot || waveBatch is not null) SaveFrozenDungeonLoot(db, tx, owner, expected, prepared, loot, waveBatch?.Writes);
        // 婚约与清图账本读取含本次死亡的成长回执，清图还可能直接修改任务条件。
        current = ObserveMarriageClearInTransaction(db, tx, owner, run, prepared, current, MarriageResources);
        bool questClearChanged = waveBatch is null && SaveOrVerifyQuestClear(db, tx, owner, run, prepared, current, verifyOnly: false);
        bool questConditionsChanged = (waveBatch is not null || !batchQuestConditions) && UpdateGrowthQuestConditions(waveBatch?.Writes);
        // 学习回读从主行取经验；仅跨级等需要回读时提前执行本段，仍不提交事务。
        if (learningChanged && waveBatch is not null)
            waveBatch.Flush(owner, inventoryCharacter with { Revision = checked(plan.Revision + 1), Level = plan.TargetLevel, Learning = plan.Learning });
        // 复用本事务实读的角色和库存提交结果，只重读成长及任务实际可变的字段。
        // 不能使用调用方旧expected替代current，也不能发布带临时UID的库存规划。
        var committedDungeonState = inventoryCharacter.DungeonState;
        if (proficiencyChanged)
        {
            if (mariaDb && committedDungeonState is { } mariaDungeonState && proficiencyAfter is { } mariaProficiencyAfter)
            {
                committedDungeonState = mariaDungeonState with
                {
                    ProficiencyLevel = mariaProficiencyAfter.Level,
                    ProficiencyExperience = mariaProficiencyAfter.Experience
                };
                committedDungeonState.Validate();
            }
            else committedDungeonState = ReadDungeonState(db, expected.Id, tx);
        }
        var committed = inventoryCharacter with
        {
            Marriage = current.Marriage,
            Level = plan.TargetLevel,
            Revision = checked(plan.Revision + 1),
            Learning = learningChanged ? ReadLearning(db, expected.Id, tx) : inventoryCharacter.Learning with { Experience = plan.Learning.Experience },
            Skills = skillsChanged ? ReadCharacterSkills(db, expected.Id, tx) : current.Skills,
            SkillSwitchInventory = skillsChanged ? ReadSkillSwitchInventory(db, expected.Id, tx) : inventoryCharacter.SkillSwitchInventory,
            DungeonState = committedDungeonState,
            ActiveMainQuests = questClearChanged || (!mariaDb && questConditionsChanged)
                ? ReadActiveMainQuests(db, expected.Id, tx)
                : projectedActive ?? inventoryCharacter.ActiveMainQuests
        };
        if (committed.Level != plan.TargetLevel || committed.Revision != plan.Revision + 1 || !SameLearning(committed.Learning, plan.Learning))
            throw new InvalidOperationException("持久成长结果与候选不一致");
        if (mariaBatchState is null) ApplyGrowthBattlePass();
        var directPickupCommit = SaveDirectPickupCommit(db, tx, owner, committed, appliedDirectPickup, waveBatch?.Writes);
        return new DungeonGrowthCommit(committed, false, checked((uint)plan.GainedExperience), proficiencyGained)
        {
            Adventure = adventureCommit,
            CommittedBonuses = committedBonuses,
            EquipmentChanges = equipmentGrowth?.Changes ?? [],
            DirectPickup = directPickupCommit,
            SpecialClearRewardSlots = specialClearReward?.Plan.ChangedSlots ?? [],
            SpecialClearRewardMailOverflow = specialClearReward is { Plan.OverflowItems.IsEmpty: false }
        };

        bool UpdateGrowthQuestConditions(MariaDbRowCountWrites? growthWrites = null)
        {
            if (quests is null) return false;
            var active = prepared.Monster.AiCharacter is null
                ? QuestHuntProgress.MonsterDeath(current.ActiveMainQuests,run.Entry,quests,prepared.Monster)
                : QuestHuntProgress.AiCharacterDeath(current.ActiveMainQuests,run.Entry,quests,prepared.Monster.MonsterId);
            active = QuestHuntProgress.QuestObjectRoomClear(active,run.Entry,quests,prepared.Result.ClearFact);
            if (inventoryPlan is not null) active = QuestInventoryProgress.Refresh(active,inventoryCharacter.Inventory,quests,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),QuestEligibility.Completed(current));
            active = QuestStateProgress.Refresh(active,current with { Level = plan.TargetLevel, Learning = plan.Learning,
                Inventory = inventoryCharacter.Inventory },quests);
            bool changed = WriteQuestConditions(db, tx, expected.Id, current.ActiveMainQuests, active, growthWrites);
            if (mariaDb && changed) projectedActive = active.OrderBy(row => row.Slot).ToArray();
            return changed;
        }

        void ApplyGrowthBattlePass()
        {
            ApplyBattlePassDungeonDeath(db,tx,owner.Account,run,prepared,mariaBatchState);
            ApplyBattlePassHellCosmoCompletion(db, tx, owner.Account, run, prepared, mariaBatchState);
            if (!run.Entry.IsPractice && !run.Entry.IsTrainingRoom && !run.Entry.IsTutorial &&
                !run.Entry.IsClassExperience && !run.Entry.IsQuestReplay && amount > 0)
                ApplyBattlePassExperienceGain(db, tx, owner.Account, "dungeon_growth",
                    FormattableString.Invariant($"{expected.Id}:{death.EventId:N}"), amount,
                    prepared.BattlePassActivity?.Clock.GetUtcNow(), mariaBatchState);
        }
    }

    static void WriteDungeonGrowthReceipt(DbConnection db, DbTransaction tx,
        AccountOwners.Lease owner, Character expected, PreparedDungeonDeath prepared,
        DungeonExperienceReward reward, CharacterGrowthPlan plan, uint proficiencyGained)
    {
        using var command = CreateDungeonGrowthReceiptCommand(db, tx, owner, expected, prepared, reward, plan, proficiencyGained);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("成长回执写入行数异常");
    }

    static DbCommand CreateDungeonGrowthReceiptCommand(DbConnection db, DbTransaction tx,
        AccountOwners.Lease owner, Character expected, PreparedDungeonDeath prepared,
        DungeonExperienceReward reward, CharacterGrowthPlan plan, uint proficiencyGained)
    {
        var death = prepared.Death;
        var identity = death.Identity;
        ulong amount = reward.Amount;
        var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", expected.Id);
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@event", death.EventId.ToString("N"));
        DirectoryBind(command, "@instance", identity.InstanceId.ToString("N"));
        DirectoryBind(command, "@quest", identity.QuestId);
        DirectoryBind(command, "@attempt", identity.TaskAttempt);
        DirectoryBind(command, "@epoch", identity.Epoch);
        DirectoryBind(command, "@map", prepared.Result.Snapshot.CurrentMap.Id);
        DirectoryBind(command, "@key", death.MonsterKey);
        DirectoryBind(command, "@sequence", death.CombatSequence);
        DirectoryBind(command, "@generation", owner.Generation);
        DirectoryBind(command, "@amount", checked((long)amount));
        DirectoryBind(command, "@rule", reward.RuleId);
        DirectoryBind(command, "@resource", reward.ResourceSource);
        DirectoryBind(command, "@monster", reward.MonsterId);
        DirectoryBind(command, "@monsterLevel", reward.MonsterLevel);
        DirectoryBind(command, "@beforeLevel", plan.PreviousLevel);
        DirectoryBind(command, "@afterLevel", plan.TargetLevel);
        DirectoryBind(command, "@beforeExperience", checked((long)plan.Before.Experience));
        DirectoryBind(command, "@afterExperience", checked((long)plan.Learning.Experience));
        DirectoryBind(command, "@revision", checked(plan.Revision + 1));
        DirectoryBind(command, "@proficiencyGained", proficiencyGained);
        command.CommandText = """
            INSERT INTO character_dungeon_growth_receipts(character_id,account,event_id,instance_id,quest_id,
              task_attempt,epoch,map_id,monster_key,combat_sequence,generation,amount,
              rule_id,resource_source,monster_id,monster_level,before_level,after_level,before_experience,after_experience,revision,
              proficiency_gain)
            VALUES(@id,@account,@event,@instance,@quest,@attempt,@epoch,@map,@key,@sequence,@generation,@amount,
              @rule,@resource,@monster,@monsterLevel,@beforeLevel,@afterLevel,@beforeExperience,@afterExperience,@revision,
              @proficiencyGained)
            """;
        return command;
    }

    static MySqlBatchCommand ToMariaBatchCommand(DbCommand command)
    {
        var batchCommand = new MySqlBatchCommand(command.CommandText + "; SELECT ROW_COUNT();");
        foreach (DbParameter parameter in command.Parameters)
            batchCommand.Parameters.Add(new MySqlParameter(parameter.ParameterName, parameter.Value) { DbType = parameter.DbType });
        return batchCommand;
    }

    static void ExecuteMariaDbGrowthWriteBatch(DbConnection db, DbTransaction tx, MySqlBatchCommand? characterUpdate,
        AccountOwners.Lease owner, Character expected, PreparedDungeonDeath prepared,
        DungeonExperienceReward reward, CharacterGrowthPlan plan, ProficiencyProgress? proficiencyBefore,
        ProficiencyProgress? proficiencyAfter, uint proficiencyGained, ExperienceBonuses? bonuses,
        MariaGrowthBatchState? batchState, MariaDbRowCountWrites writes, MariaWave? waveBatch)
    {
        using var receipt = CreateDungeonGrowthReceiptCommand(db, tx, owner, expected, prepared, reward, plan, proficiencyGained);
        using var immediate = waveBatch is null ? new MySqlBatch((MySqlConnection)db, (MySqlTransaction)tx) : null;
        var batch = waveBatch?.Batch ?? immediate!;
        var checks = waveBatch?.Checks ?? new List<Action<Func<int>>>();
        void ExpectOne(string failure) => checks.Add(read =>
        {
            if (read() != 1) throw new InvalidOperationException(failure);
        });

        if (characterUpdate is not null)
        {
            batch.BatchCommands.Add(characterUpdate);
            ExpectOne("成长revision或账号已变化");
        }
        MySqlBatchCommand? proficiency = null;
        if (proficiencyBefore is { } before && proficiencyAfter is { } after)
        {
            proficiency = new MySqlBatchCommand("""
                UPDATE character_dungeon_state SET proficiency_level=@level,proficiency_experience=@experience
                WHERE character_id=@id AND account=@account AND proficiency_level=@oldLevel AND proficiency_experience=@oldExperience;
                SELECT ROW_COUNT();
                """);
            AddParameter(proficiency, "@id", expected.Id);
            AddParameter(proficiency, "@account", DirectoryText(db, owner.Account));
            AddParameter(proficiency, "@level", after.Level);
            AddParameter(proficiency, "@experience", checked((long)after.Experience));
            AddParameter(proficiency, "@oldLevel", before.Level);
            AddParameter(proficiency, "@oldExperience", checked((long)before.Experience));
            batch.BatchCommands.Add(proficiency);
            ExpectOne("熟练度状态已变化");
        }
        var receiptBatch = ToMariaBatchCommand(receipt);
        batch.BatchCommands.Add(receiptBatch);
        ExpectOne("成长回执写入行数异常");
        MySqlBatchCommand? guildReceipt = null;
        if (bonuses?.GuildEntitlement is not null)
        {
            guildReceipt = new MySqlBatchCommand("""
                INSERT INTO guild_experience_receipts(character_id,event_id,bonuses) VALUES(@id,@event,@bonuses);
                SELECT ROW_COUNT();
                """);
            AddParameter(guildReceipt, "@id", expected.Id);
            AddParameter(guildReceipt, "@event", prepared.Death.EventId.ToString("N"));
            AddParameter(guildReceipt, "@bonuses", System.Text.Json.JsonSerializer.Serialize(bonuses));
            batch.BatchCommands.Add(guildReceipt);
            ExpectOne("公会经验回执写入行数异常");
        }
        batchState?.AppendWrites(batch, checks);
        if (waveBatch is not null)
        {
            waveBatch.Accounts = batchState?.NextDeath();
            return;
        }
        writes.AppendTo(batch, checks);
        ExecuteMariaDbCheckedWrites(batch, checks);
    }

    sealed class MariaDbRowCountWrites
    {
        readonly List<(MySqlBatchCommand Command, string Failure)> pending = [];

        public void Add(DbCommand command, string failure) => pending.Add((ToMariaBatchCommand(command), failure));

        public void AppendTo(MySqlBatch batch, List<Action<Func<int>>> checks)
        {
            foreach (var (command, failure) in pending)
            {
                batch.BatchCommands.Add(command);
                checks.Add(read =>
                {
                    if (read() != 1) throw new InvalidOperationException(failure);
                });
            }
        }

        public void Execute(DbConnection db, DbTransaction tx)
        {
            if (pending.Count == 0) return;
            using var batch = new MySqlBatch((MySqlConnection)db, (MySqlTransaction)tx);
            var checks = new List<Action<Func<int>>>();
            AppendTo(batch, checks);
            ExecuteMariaDbCheckedWrites(batch, checks);
        }
    }

    static void ExecuteMariaDbCheckedWrites(MySqlBatch batch, List<Action<Func<int>>> checks)
    {
        using var reader = batch.ExecuteReader();
        int ReadAffected()
        {
            while (true)
            {
                if (reader.FieldCount > 0 && reader.Read() && !reader.IsDBNull(0))
                    return checked(reader.GetInt32(0));
                if (!reader.NextResult())
                    throw new InvalidOperationException("MariaDB批量写入结果集不完整");
            }
        }
        foreach (var check in checks) check(ReadAffected);
    }
    static void AddParameter(MySqlBatchCommand command, string name, object value) =>
        command.Parameters.Add(new MySqlParameter(name, value));

}
