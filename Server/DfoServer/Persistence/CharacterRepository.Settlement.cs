using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Mailbox;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 通关只冻结牌面；经验、幸运星和冻结计划共事务，资产留到实际选牌。
    public DungeonSettlementCommit CommitDungeonSettlement(AccountOwners.Lease owner, Character expected,
        SinglePlayerDungeonRun run, PreparedDungeonSettlement prepared, CharacterGrowthCatalog catalog,
        InventoryPlan? cardInventory = null, bool mailCardItem = false, DungeonCardDelivery? premiumDelivery = null,
        bool grantLuckyStar = false, int luckyStarLimit = 0, bool recommendedClear = false) => owner.Execute(() =>
    {
        ValidateCommitDungeonSettlement(owner, expected, run, prepared, catalog, cardInventory, mailCardItem, premiumDelivery, grantLuckyStar, luckyStarLimit, recommendedClear);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitDungeonSettlement", deferred: true);
        using var tx = write.Transaction;
        var result = CommitDungeonSettlementInTransaction(db, tx, owner, expected, run, prepared, catalog, cardInventory, mailCardItem, premiumDelivery, grantLuckyStar, luckyStarLimit, recommendedClear);
        tx.Commit();
        if (result.Adventure is not null) owner.Display.GrowthCommitted();
        return result;
    });

    internal void ValidateCommitDungeonSettlement(AccountOwners.Lease owner, Character expected, SinglePlayerDungeonRun run, PreparedDungeonSettlement prepared, CharacterGrowthCatalog catalog, InventoryPlan? cardInventory, bool mailCardItem, DungeonCardDelivery? premiumDelivery, bool grantLuckyStar, int luckyStarLimit, bool recommendedClear)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(catalog);
        if (cardInventory is not null || mailCardItem || premiumDelivery is not null)
            throw new InvalidDataException("通关不能提前提交翻牌资产");
        if (!run.IsPendingSettlement(prepared) || prepared.Fact.Identity.CharacterId != expected.Id ||
            prepared.Fact.DungeonId != run.DungeonId ||
            prepared.Fact.ConfirmedDeathEvents.Count == 0 && prepared.Fact.PassiveSource is null)
            throw new InvalidDataException("通关提交需要本角色当前实例的冻结清图事实与首份报告");
        var identity = prepared.Fact.Identity;
        var reward = prepared.Reward;
        // 合并后账本仍保留秘药与冒险团分项列，CHECK 为六项之和：
        // other_bonus 只能放除成长契约、秘药、冒险团之外的分项，否则会重复计入秘药。
        uint otherBonus = checked(reward.ExtraExperience - reward.GrowthContractExperience -
            reward.PotionExperience - reward.AdventureExperience);
        string bonusJson = reward.BonusParts.IsDefault ? "[]" : JsonSerializer.Serialize(reward.BonusParts);
        byte[] deaths = prepared.Fact.ConfirmedDeathEvents.SelectMany(value => value.ToByteArray()).ToArray();
        string? sceneOperation = prepared.Fact.PassiveSource?.OperationId.ToString("N");
    }

    // 复用原入口校验；只参加传入事务，提交后的发布仍归调用方。
    internal DungeonSettlementCommit CommitDungeonSettlementInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, Character expected, SinglePlayerDungeonRun run, PreparedDungeonSettlement prepared, CharacterGrowthCatalog catalog, InventoryPlan? cardInventory, bool mailCardItem, DungeonCardDelivery? premiumDelivery, bool grantLuckyStar, int luckyStarLimit, bool recommendedClear)
    {
        ValidateCommitDungeonSettlement(owner, expected, run, prepared, catalog, cardInventory, mailCardItem, premiumDelivery, grantLuckyStar, luckyStarLimit, recommendedClear);
        var identity = prepared.Fact.Identity;
        var reward = prepared.Reward;
        // 合并后账本仍保留秘药与冒险团分项列，CHECK 为六项之和：
        // other_bonus 只能放除成长契约、秘药、冒险团之外的分项，否则会重复计入秘药。
        uint otherBonus = checked(reward.ExtraExperience - reward.GrowthContractExperience -
            reward.PotionExperience - reward.AdventureExperience);
        string bonusJson = reward.BonusParts.IsDefault ? "[]" : JsonSerializer.Serialize(reward.BonusParts);
        byte[] deaths = prepared.Fact.ConfirmedDeathEvents.SelectMany(value => value.ToByteArray()).ToArray();
        string? sceneOperation = prepared.Fact.PassiveSource?.OperationId.ToString("N");
        VerifySettlementSceneClear(db,tx,owner,prepared.Fact);
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.DungeonState?.LastAttempt != identity.TaskAttempt)
            throw new InvalidOperationException("通关角色、账号或副本尝试已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", expected.Id);
        DirectoryBind(command, "@instance", identity.InstanceId.ToString("N"));
        command.CommandText = """
            SELECT account,event_id,quest_id,task_attempt,epoch,dungeon_id,map_id,death_events,report_body,
              base_experience,rank_experience,total_experience,rank_bonus_index,rule_id,resource_source,before_experience,after_experience,
              scene_operation_id,growth_contract_experience,potion_experience,adventure_experience,
              other_bonus_experience,bonus_json,proficiency_gain
            FROM character_dungeon_settlement_receipts WHERE character_id=@id AND instance_id=@instance
            """;
        bool duplicate;
        uint gained = 0, proficiencyGained = 0;
        using (var reader = command.ExecuteReader())
        {
            duplicate = reader.Read();
            if (duplicate && (DirectoryName(reader, 0) != owner.Account || DirectoryName(reader, 1) != prepared.EventId.ToString("N") ||
                reader.GetInt64(2) != identity.QuestId || reader.GetInt64(3) != identity.TaskAttempt ||
                reader.GetInt64(4) != identity.Epoch || reader.GetInt64(5) != prepared.Fact.DungeonId ||
                reader.GetInt64(6) != prepared.MapId || !((byte[])reader[7]).AsSpan().SequenceEqual(deaths) ||
                !((byte[])reader[8]).AsSpan().SequenceEqual(prepared.ReportBody) ||
                reader.GetInt64(9) != reward.BaseExperience || reader.GetInt64(10) != reward.RankExperience ||
                reader.GetInt64(11) != reward.TotalExperience || reader.GetInt64(12) != reward.RankBonusIndex ||
                DirectoryName(reader, 13) != reward.RuleId || DirectoryName(reader, 14) != reward.ResourceSource ||
                (reader.IsDBNull(17) ? null : DirectoryName(reader, 17)) != sceneOperation || reader.GetInt64(18) != reward.GrowthContractExperience ||
                reader.GetInt64(19) != reward.PotionExperience || reader.GetInt64(20) != reward.AdventureExperience ||
                reader.GetInt64(21) != otherBonus || DirectoryName(reader, 22) != bonusJson))
                throw new InvalidDataException("同一通关实例的事实、报告或奖励被修改");
            if (duplicate)
            {
                gained = checked((uint)(reader.GetInt64(16) - reader.GetInt64(15)));
                proficiencyGained = checked((uint)reader.GetInt64(23));
            }
        }
        if (duplicate)
        {
            var replayedBestClearTime = prepared.PersistBestClearTime
                ? ReadBestClearTimeReplay(db, tx, owner.Account, expected.Id, run.DungeonId, prepared.Difficulty,
                    prepared.ClearTimeMilliseconds, identity.InstanceId)
                : new DungeonBestClearTimeRecord(prepared.ClearTimeMilliseconds, false);
            var restored = ReadCardCommit(db, tx, owner.Account, prepared, current, expected, true, gained, proficiencyGained);
            restored = restored with { LuckyStarTotal = ReadAccountWallet(db, owner.Account, tx).RentalPoints,
                GuildMileageGuildId = ReadGuildDungeonMileage(db, tx, prepared),
                GuildDungeon = RestoreGuildDungeonProgress(db, tx, prepared),
                BestClearTime = replayedBestClearTime };
            if (prepared.Grief is { } grief)
                restored = restored with { GriefReward = grief.Reward, MailId = ReadGriefClear(db,tx,owner,prepared),
                    Inventory = new(expected.Inventory,current.Inventory,"grief_tower_reward") };
            if (prepared.Dazzlement is { } dazzlementClear)
            {
                ReadDazzlementClear(db, tx, owner, prepared);
                restored = restored with { DazzlementClear = dazzlementClear };
            }
            if (prepared.BossRush is { } rush)
                restored = restored with { BossRushReward = rush,
                    Inventory = rush.Delivery.Inventory.Changed
                        ? new(expected.Inventory,current.Inventory,"boss_rush_reward") : restored.Inventory };
            if (ReadGuildDungeonReward(db, tx, owner, prepared) is { } guildMail)
                restored = restored with { MailId = guildMail == 0 ? null : guildMail,
                    Inventory = new(expected.Inventory, current.Inventory, "guild_dungeon_reward") };
            if (ReadMockBattleVictoryMail(db, tx, prepared) is { } mockMail)
                restored = restored with { MailId = mockMail };
            if (prepared.MockBattle?.Inventory.Changed == true)
                restored = restored with { Inventory = new(expected.Inventory, current.Inventory, "monster_mock_battle_reward") };
            return restored;
        }
        if (prepared.EkernDay is { } ekernDay)
        {
            if (run.DungeonId is not (5097 or 5098) || run.Entry.IsPractice || !run.Entry.IsOrdinary)
                throw new InvalidDataException("艾肯计数缺少正式通关事实");
            WriteEkernClear(db,tx,owner,expected.Id,run.DungeonId,ekernDay);
        }
        DungeonBestClearTimeRecord bestClearTime;
        if (prepared.PersistBestClearTime)
        {
            if (prepared.Difficulty != run.Entry.Difficulty || !DungeonBestClearTimePolicy.Applies(run.Entry))
                throw new InvalidDataException("最佳通关时间缺少正式副本准入事实");
            bestClearTime = CommitBestClearTime(db, tx, owner.Account, expected.Id, run.DungeonId, prepared.Difficulty,
                prepared.ClearTimeMilliseconds, identity.InstanceId);
        }
        else
        {
            bestClearTime = new DungeonBestClearTimeRecord(prepared.ClearTimeMilliseconds, false);
        }
        var creatureInventory = prepared.CreatureInventory;
        if (creatureInventory is not null)
        {
            ValidateInventoryPlan(expected, creatureInventory);
            var slot = Game.Creatures.CreatureRules.EquippedSlot;
            if (creatureInventory.Reason != "creature_experience" || creatureInventory.ChangedSlots.Any(value => value != slot) ||
                creatureInventory.ChangedCurrencies.Length != 0 || creatureInventory.AccountCargoChanged ||
                creatureInventory.BeforeIndex.Find(slot) is not { Creature: not null } source ||
                creatureInventory.AfterIndex.Find(slot) is not { Creature: not null } target || source.Uid != target.Uid ||
                target.Creature.Experience < source.Creature.Experience || target.Creature.Level < source.Creature.Level ||
                !SameInventory(current.Inventory, creatureInventory) || creatureInventory.CharacterPrecondition?.Matches(current) == false)
                throw new InvalidDataException("宠物通关成长不是同一角色当前装备实例的冻结计划");
            WriteInventory(db, tx, owner, expected.Id, creatureInventory, creatureInventory.After);
        }
        if (prepared.AncientGate is { } ancient)
        {
            if (prepared.Fact.DungeonId is < 7101 or > 7107 || run.Entry.IsPractice ||
                !DailyBoosterUsage.Same(current.Inventory.DailyBoosterUses, ancient.Before))
                throw new InvalidOperationException("远古奖励进度的角色快照已变化");
        }
        var result = reward.TotalExperience == 0 && run.Entry.AllowsZeroClearExperience
            ? CharacterGrowthPlan.WithoutExperience(expected, catalog) : CharacterGrowthPlan.AddExperience(expected, reward.TotalExperience, catalog);
        if (!result.Success)
            throw new InvalidDataException("通关成长候选被拒绝: " + result.Failure);
        var plan = result.Plan!;
        if (current.Revision != plan.Revision || current.Level != plan.PreviousLevel || current.Job != plan.Job ||
            current.GrowType != plan.GrowType || !SameLearning(current.Learning, plan.Before) ||
            !current.Skills.OrderBy(skill => skill.Id).SequenceEqual(expected.Skills.OrderBy(skill => skill.Id)))
            throw new InvalidOperationException("通关成长revision或完整学习前提已变化");
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@revision", plan.Revision);
        DirectoryBind(command, "@level", plan.TargetLevel);
        DirectoryBind(command, "@experience", checked((long)plan.Learning.Experience));
        DirectoryBind(command, "@dailyBooster", JsonSerializer.Serialize(prepared.AncientGate?.After ?? current.Inventory.DailyBoosterUses));
        command.CommandText = """
            UPDATE characters SET level=@level,experience=@experience,revision=revision+1,daily_booster_usage=@dailyBooster
            WHERE id=@id AND account=@account AND revision=@revision
            """;
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("通关成长revision或账号已变化");
        WriteLearning(db, tx, expected.Id, plan.Learning);
        WriteCanonicalSkills(db, tx, expected.Id, plan.Learning);
        // 通关结算经验计入冒险团；同一实例的重复报告在事务开头已返回，不会重复计入。
        AdventureProgressionCommit? adventureCommit = null;
        if (CreditAdventure(db, tx, owner.Account, expected.Id, AdventureCreditSource.Earned, reward.TotalExperience,
                EffectivePosition(current.Level, current.Learning.Experience), current.Level, plan.TargetLevel,
                DateTimeOffset.UtcNow) is { } credit)
        {
            adventureCommit = WriteAdventureCredit(db, tx, owner.Account, credit, AdventureCreditSource.Earned, adventureCatalog!);
        }
        // 熟练度与通关经验同源：满级溢出全额、跨过95级入口线只计入口线以上部分。
        // 回执保存这笔经验里真正记入熟练度的额度，重复报告与显示层都按同一有效经验回放。
        if (current.DungeonState is { } dungeonState)
        {
            var proficiencyBefore = new ProficiencyProgress(dungeonState.ProficiencyLevel, dungeonState.ProficiencyExperience);
            var proficiencyGain = ProficiencyProgression.Gain(plan.PreviousLevel, plan.Before.Experience, reward.TotalExperience, catalog);
            if (ProficiencyProgression.Advance(proficiencyBefore, proficiencyGain, catalog) is { } proficiency)
            {
                WriteProficiency(db, tx, owner.Account, expected.Id, proficiency.Before, proficiency.After);
                proficiencyGained = checked((uint)proficiency.Credited);
            }
        }
        if (!run.Entry.IsPractice && !run.Entry.IsTrainingRoom && !run.Entry.IsTutorial && !run.Entry.IsClassExperience &&
            !run.Entry.IsQuestReplay && run.Entry.MockBattle is null)
            RecordReturningEvent(db, tx, owner.Account, plan.TargetLevel, "dungeon clear", checked((int)prepared.Fact.DungeonId));
        // 推荐地下城通关按角色累计到u16上限，账号面板读取时求和；同一实例的重复报告已在上面提前返回。
        if (recommendedClear)
        {
            RecordWeeklyAttendanceClear(db, tx, owner);
            command.Parameters.Clear();
            DirectoryBind(command, "@id", expected.Id);
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            command.CommandText = """
                UPDATE character_dungeon_state
                SET recommended_dungeon_clears=CASE WHEN recommended_dungeon_clears<65535 THEN recommended_dungeon_clears+1 ELSE 65535 END
                WHERE character_id=@id AND account=@account
                """;
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("推荐地下城计数缺少角色副本状态");
        }
        if (quests is not null)
            WriteQuestConditions(db,tx,current.Id,current.ActiveMainQuests,DfoServer.Game.Quests.QuestStateProgress.Refresh(
                current.ActiveMainQuests,current with { Level = plan.TargetLevel, Learning = plan.Learning },quests));
        command.Parameters.Clear();
        DirectoryBind(command, "@id", expected.Id);
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@event", prepared.EventId.ToString("N"));
        DirectoryBind(command, "@instance", identity.InstanceId.ToString("N"));
        DirectoryBind(command, "@quest", identity.QuestId);
        DirectoryBind(command, "@attempt", identity.TaskAttempt);
        DirectoryBind(command, "@epoch", identity.Epoch);
        DirectoryBind(command, "@dungeon", prepared.Fact.DungeonId);
        DirectoryBind(command, "@map", prepared.MapId);
        DirectoryBind(command, "@deaths", deaths);
        DirectoryBind(command, "@report", prepared.ReportBody.ToArray());
        DirectoryBind(command, "@generation", owner.Generation);
        DirectoryBind(command, "@base", reward.BaseExperience);
        DirectoryBind(command, "@rank", reward.RankExperience);
        DirectoryBind(command, "@total", reward.TotalExperience);
        DirectoryBind(command, "@sceneOperation", (object?)sceneOperation ?? DBNull.Value);
        DirectoryBind(command, "@growthContract", reward.GrowthContractExperience);
        DirectoryBind(command, "@potion", reward.PotionExperience);
        DirectoryBind(command, "@adventure", reward.AdventureExperience);
        DirectoryBind(command, "@otherBonus", otherBonus);
        DirectoryBind(command, "@bonusJson", bonusJson);
        DirectoryBind(command, "@proficiencyGained", proficiencyGained);
        DirectoryBind(command, "@bonus", reward.RankBonusIndex);
        DirectoryBind(command, "@rule", reward.RuleId);
        DirectoryBind(command, "@resource", reward.ResourceSource);
        DirectoryBind(command, "@beforeLevel", plan.PreviousLevel);
        DirectoryBind(command, "@afterLevel", plan.TargetLevel);
        DirectoryBind(command, "@beforeExperience", checked((long)plan.Before.Experience));
        DirectoryBind(command, "@afterExperience", checked((long)plan.Learning.Experience));
        DirectoryBind(command, "@revision", checked(plan.Revision + 1));
        command.CommandText = """
            INSERT INTO character_dungeon_settlement_receipts(character_id,account,event_id,instance_id,quest_id,
              task_attempt,epoch,dungeon_id,map_id,death_events,report_body,generation,base_experience,rank_experience,
              total_experience,rank_bonus_index,rule_id,resource_source,before_level,after_level,
              before_experience,after_experience,revision,scene_operation_id,growth_contract_experience,potion_experience,adventure_experience,
              other_bonus_experience,bonus_json,proficiency_gain)
            VALUES(@id,@account,@event,@instance,@quest,@attempt,@epoch,@dungeon,@map,@deaths,@report,@generation,
              @base,@rank,@total,@bonus,@rule,@resource,@beforeLevel,@afterLevel,@beforeExperience,@afterExperience,@revision,@sceneOperation,@growthContract,@potion,@adventure,@otherBonus,@bonusJson,@proficiencyGained)
            """;
        command.ExecuteNonQuery();
        ApplyBattlePassTayberrsClear(db, tx, owner.Account, run, prepared);
        ApplyBattlePassFormalClear(db, tx, owner.Account, run, prepared);
        ApplyBattlePassDazzlementClear(db, tx, owner.Account, run, prepared);
        if (!run.Entry.IsPractice && !run.Entry.IsTrainingRoom && !run.Entry.IsTutorial &&
            !run.Entry.IsClassExperience && !run.Entry.IsQuestReplay && reward.TotalExperience > 0)
            ApplyBattlePassExperienceGain(db, tx, owner.Account, "dungeon_settlement",
                FormattableString.Invariant($"{expected.Id}:{identity.InstanceId:N}"), reward.TotalExperience,
                prepared.BattlePassFormalClear?.Clock.GetUtcNow());
        ClearOrdinaryLuke(db, tx, owner, run);
        ClearPreyNormal(db, tx, owner, run);
        ClearAntonNormal(db, tx, owner, run);
        uint? griefMail = CommitGriefClear(db,tx,owner,expected,prepared);
        CommitDazzlementClear(db, tx, owner, expected, prepared);
        uint? bossRushMail = CommitBossRushClear(db,tx,owner,expected,prepared);
        ApplyBattlePassBossRushReward(db,tx,owner.Account,run,prepared,bossRushMail);
        long guildNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var guildReward = CommitGuildDungeonReward(db, tx, owner, expected, prepared, guildNow);
        uint guildMileageGuildId = CommitGuildDungeonMileage(db, tx, owner, run, prepared);
        var guildContribution = CommitGuildDungeonContribution(db, tx, owner, prepared, guildReward.Contribution);
        var guildDungeon = CommitGuildDungeonProgress(db, tx, prepared, guildNow);
        CommitGuildRankingParty(db, tx, prepared);
        int endlessAdventureAmount = GrantEndlessAdventure(db, tx, owner, expected, prepared);
        var committed = Require(db, tx, owner.Account, expected.Name);
        if (committed.Level != plan.TargetLevel || committed.Revision != plan.Revision + 1 + (guildReward.Delivery?.Inventory.Changed == true ? 1 : 0) || !SameLearning(committed.Learning, plan.Learning))
            throw new InvalidOperationException("持久通关成长结果与候选不一致");
        if (prepared.Card is { } frozen)
        {
            frozen.Validate();
            command.Parameters.Clear();
            DirectoryBind(command, "@id", expected.Id);
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            DirectoryBind(command, "@instance", identity.InstanceId.ToString("N"));
            DirectoryBind(command, "@plan", JsonSerializer.Serialize(frozen));
            DirectoryBind(command, "@reward", JsonSerializer.Serialize(frozen));
            DirectoryBind(command, "@revision", committed.Revision);
            command.CommandText = """
                INSERT INTO character_dungeon_card_rewards(character_id,account,instance_id,plan_json,reward_json,revision,claimed)
                VALUES(@id,@account,@instance,@plan,@reward,@revision,0)
                """;
            command.ExecuteNonQuery();
            if (prepared.Options is { } options)
            {
                DirectoryBind(command, "@options",JsonSerializer.Serialize(options));
                command.CommandText = """
                    INSERT INTO character_dungeon_card_options(character_id,account,instance_id,options_json)
                    VALUES(@id,@account,@instance,@options)
                    """;
                command.ExecuteNonQuery();
            }
        }
        // 幸运星仍在通关事务发放；随后选牌使用实际更新后的钱包快照。
        var luckyStar = grantLuckyStar ? GrantDungeonLuckyStar(db, tx, owner.Account, luckyStarLimit) :
            new DungeonLuckyStarGrant(false, ReadAccountWallet(db, owner.Account, tx).RentalPoints);
        if (luckyStar.Granted)
            committed = committed with { Inventory = committed.Inventory with { AccountWallet = ReadAccountWallet(db, owner.Account, tx) } };
        uint attendanceMail = prepared.DailyAttendance is { } attendance
            ? ApplyDailyAttendance(db, tx, owner.Account, committed, attendance, claim: false).MailId : 0;
        var mockBattle = CommitMockBattleVictory(db, tx, owner, committed, run, prepared);
        committed = mockBattle.Character;
        return new DungeonSettlementCommit(committed, false, reward)
        {
            DailyAttendanceMailId = attendanceMail,
            GainedExperience = checked((uint)plan.GainedExperience),
            ProficiencyGained = proficiencyGained,
            Adventure = adventureCommit,
            EndlessAdventureAmount = endlessAdventureAmount,
            LuckyStarGained = luckyStar.Granted,
            LuckyStarTotal = luckyStar.Total,
            GuildMileageGuildId = guildMileageGuildId,
            GuildContribution = guildContribution,
            GuildDungeon = guildDungeon,
            BestClearTime = bestClearTime,
            Card = prepared.Card, Options = prepared.Options,
            GriefReward = prepared.Grief?.Reward,
            DazzlementClear = prepared.Dazzlement,
            MailId = guildReward.Mail ?? griefMail ?? bossRushMail ?? (mockBattle.Mail == 0 ? null : mockBattle.Mail),
            BossRushReward = prepared.BossRush,
            BlackDiamond = prepared.Options?.BlackDiamond,
            Inventory = guildReward.Delivery?.Inventory.Changed == true || prepared.MockBattle?.Inventory.Changed == true || prepared.AncientGate is not null || prepared.Grief?.Delivery.Inventory.Changed == true ||
                prepared.BossRush?.Delivery.Inventory.Changed == true || creatureInventory is { Changed: true } || endlessAdventureAmount > 0
                ? new(expected.Inventory, committed.Inventory, prepared.MockBattle is not null ? "monster_mock_battle_reward" : prepared.Grief is not null ? "grief_tower_reward" :
                    prepared.BossRush is not null ? "boss_rush_reward" : endlessAdventureAmount > 0 ? "endless_adventure" : "creature_experience") : null
        };
    }

    static DungeonLuckyStarGrant GrantDungeonLuckyStar(DbConnection db, DbTransaction tx, string account, int limit)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_wallets(account) VALUES(@account) ON CONFLICT(account) DO NOTHING" : "INSERT INTO account_wallets(account) SELECT @account WHERE NOT EXISTS(SELECT 1 FROM account_wallets WHERE account=@account)");
        command.ExecuteNonQuery();
        var wallet = ReadAccountWallet(db, account, tx);
        var grant = DungeonLuckyStarPolicy.Apply(wallet, limit);
        if (!grant.Granted) return grant;
        DirectoryBind(command, "@revision", wallet.Revision);
        DirectoryBind(command, "@points", grant.Total);
        command.CommandText = "UPDATE account_wallets SET revision=revision+1,rental_points=@points WHERE account=@account AND revision=@revision AND rental_points < @points";
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("通关幸运星账号钱包版本变化");
        return grant;
    }

    public uint? ReadBestClearTime(AccountOwners.Lease owner, ushort characterId, uint dungeonId, byte difficulty) => owner.Execute<uint?>(() =>
    {
        using var db = database.Open();
        using var command = db.CreateCommand();
        DirectoryBind(command, "@id", characterId);
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@dungeon", dungeonId);
        DirectoryBind(command, "@difficulty", difficulty);
        command.CommandText = """
            SELECT best_clear_time_ms FROM character_dungeon_best_clear_times
            WHERE character_id=@id AND account=@account AND dungeon_id=@dungeon AND difficulty=@difficulty
            """;
        return command.ExecuteScalar() is long milliseconds ? checked((uint)milliseconds) : null;
    });

    static DungeonBestClearTimeRecord CommitBestClearTime(DbConnection db, DbTransaction tx, string account,
        ushort characterId, uint dungeonId, byte difficulty, uint clearTimeMilliseconds, Guid instanceId)
    {
        string instanceText = instanceId.ToString("N");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", characterId);
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@dungeon", dungeonId);
        DirectoryBind(command, "@difficulty", difficulty);
        command.CommandText = """
            SELECT account,best_clear_time_ms FROM character_dungeon_best_clear_times
            WHERE character_id=@id AND dungeon_id=@dungeon AND difficulty=@difficulty
            """;
        uint? historicalBest = null;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (DirectoryName(reader, 0) != account)
                    throw new InvalidDataException("最佳通关时间账号归属不匹配");
                historicalBest = checked((uint)reader.GetInt64(1));
            }
        }
        if (historicalBest is null)
        {
            DirectoryBind(command, "@best", (long)clearTimeMilliseconds);
            DirectoryBind(command, "@instance", instanceText);
            command.CommandText = """
                INSERT INTO character_dungeon_best_clear_times(
                  character_id,account,dungeon_id,difficulty,best_clear_time_ms,updated_instance_id,updated_is_new_record)
                VALUES(@id,@account,@dungeon,@difficulty,@best,@instance,0)
                """;
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("首次最佳通关时间写入失败");
            return new(clearTimeMilliseconds, IsNewRecord: false);
        }
        if (clearTimeMilliseconds < historicalBest.Value)
        {
            DirectoryBind(command, "@best", (long)clearTimeMilliseconds);
            DirectoryBind(command, "@previous", (long)historicalBest.Value);
            DirectoryBind(command, "@instance", instanceText);
            command.CommandText = """
                UPDATE character_dungeon_best_clear_times
                SET best_clear_time_ms=@best,updated_instance_id=@instance,updated_is_new_record=1
                WHERE character_id=@id AND account=@account AND dungeon_id=@dungeon AND difficulty=@difficulty
                  AND best_clear_time_ms=@previous
                """;
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("最佳通关时间更新竞争失败");
            return new(clearTimeMilliseconds, IsNewRecord: true);
        }
        return new(historicalBest.Value, IsNewRecord: false);
    }

    static DungeonBestClearTimeRecord ReadBestClearTimeReplay(DbConnection db, DbTransaction tx, string account,
        ushort characterId, uint dungeonId, byte difficulty, uint clearTimeMilliseconds, Guid instanceId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", characterId);
        DirectoryBind(command, "@dungeon", dungeonId);
        DirectoryBind(command, "@difficulty", difficulty);
        command.CommandText = """
            SELECT account,best_clear_time_ms,updated_instance_id,updated_is_new_record
            FROM character_dungeon_best_clear_times
            WHERE character_id=@id AND dungeon_id=@dungeon AND difficulty=@difficulty
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return new(clearTimeMilliseconds, false);
        if (DirectoryName(reader, 0) != account)
            throw new InvalidDataException("最佳通关时间重放账号归属不匹配");
        uint bestMs = checked((uint)reader.GetInt64(1));
        bool sameInstance = reader.GetString(2) == instanceId.ToString("N");
        bool isNewRecord = sameInstance && reader.GetInt64(3) == 1;
        return new(bestMs, isNewRecord);
    }

    static DungeonSettlementCommit ReadCardCommit(DbConnection db, DbTransaction tx, string account,
        PreparedDungeonSettlement prepared, Character current, Character expected, bool duplicate, uint gained, uint proficiencyGained)
    {
        if (prepared.Card is null) return new(current, duplicate, prepared.Reward)
            { GainedExperience = gained, ProficiencyGained = proficiencyGained };
        using var query = db.CreateCommand();
        query.Transaction = tx;
        DirectoryBind(query, "@id", current.Id);
        DirectoryBind(query, "@instance", prepared.Fact.Identity.InstanceId.ToString("N"));
        query.CommandText = "SELECT account,plan_json,reward_json,mail_id FROM character_dungeon_card_rewards WHERE character_id=@id AND instance_id=@instance";
        using var reader = query.ExecuteReader();
        if (!reader.Read() || DirectoryName(reader, 0) != account || DirectoryName(reader, 1) != JsonSerializer.Serialize(prepared.Card))
            throw new InvalidDataException("通关免费牌回执缺失或冻结奖励被修改");
        var card = JsonSerializer.Deserialize<DungeonCardReward>(DirectoryName(reader, 2)) ?? throw new InvalidDataException("翻牌回执为空");
        card.Validate();
        if (card.Gold > prepared.Card.Gold || card with { Gold = prepared.Card.Gold } != prepared.Card)
            throw new InvalidDataException("翻牌实际回执与冻结来源不一致");
        uint? mail = reader.IsDBNull(3) ? null : checked((uint)reader.GetInt64(3));
        reader.Close();
        DungeonCardReward? bonus = null;
        if (prepared.Options is { } options)
        {
            query.CommandText = "SELECT options_json,black_diamond_reward_json FROM character_dungeon_card_options WHERE character_id=@id AND instance_id=@instance";
            using var extra = query.ExecuteReader();
            if (!extra.Read() || DirectoryName(extra, 0) != JsonSerializer.Serialize(options)) throw new InvalidDataException("付费及会员冻结计划缺失或变化");
            if (!extra.IsDBNull(1))
            {
                bonus = JsonSerializer.Deserialize<DungeonCardReward>(DirectoryName(extra, 1)) ?? throw new InvalidDataException("黑钻回执为空");
                VerifyActualCard(bonus,options.BlackDiamond ?? throw new InvalidDataException("没有黑钻冻结资格"));
            }
        }
        return new(current, duplicate, prepared.Reward)
        {
            GainedExperience = gained, ProficiencyGained = proficiencyGained,
            Card = card, MailId = mail, Options = prepared.Options, BlackDiamond = bonus,
            Inventory = null
        };
    }

    static void ValidateCardInventory(InventoryPlan plan, DungeonCardReward reward, bool mailItem)
    {
        if (plan.After.Expansion != plan.Before.Expansion || plan.After.CargoCapacity != plan.Before.CargoCapacity ||
            plan.After.GoldCarryLimit != plan.Before.GoldCarryLimit || plan.After.AuctionGoldLimit != plan.Before.AuctionGoldLimit ||
            plan.After.AccountCargo != plan.Before.AccountCargo || !plan.After.EpicPieces.Same(plan.Before.EpicPieces) ||
            !ShopPurchaseCount.Same(plan.After.ShopPurchases,plan.Before.ShopPurchases))
            throw new InvalidDataException("翻牌不能修改无关资产资格");
        if (mailItem || reward.Item is null)
        {
            if (plan.ChangedSlots.Length != 0) throw new InvalidDataException("邮件或空牌不能修改背包物品");
            return;
        }
        if (plan.ChangedSlots.Length != 1) throw new InvalidDataException("普通免费牌必须完整发放同一冻结物品");
        var slot = plan.ChangedSlots[0];
        var before = plan.BeforeIndex.Find(slot);
        var after = plan.AfterIndex.Find(slot);
        if (after is null || after.Core with { Value = reward.Item.Value } != reward.Item ||
            before is not null && (before.Uid != after.Uid || before.Core with { Value = reward.Item.Value } != reward.Item) ||
            after.Core.Count - (before?.Core.Count ?? 0) != reward.Item.Count)
            throw new InvalidDataException("翻牌新增量、完整核心或原UID与冻结奖励不一致");
    }

    public DungeonIncountUsage LoadClearRewardLimitUsage(AccountOwners.Lease owner, ushort characterId,
        DfoServer.GameWorld.Dungeons.ClearRewardDungeonLimit limit, DungeonIncountPeriod period, int? containerItemId = null) => owner.Execute<DungeonIncountUsage>(() =>
    {
        if (limit.Dungeons.IsEmpty) return default;
        using var db = database.Open();
        using var command = db.CreateCommand();
        GuildBind(command, "@id", characterId);
        GuildBind(command, "@account", owner.Account);
        string dungeonIn = string.Join(",", limit.Dungeons.Select((id, idx) =>
        {
            string name = "@d" + idx;
            GuildBind(command, name, id);
            return name;
        }));
        command.CommandText = $"""
            SELECT r.plan_json
            FROM character_dungeon_card_rewards r
            JOIN character_dungeon_settlement_receipts s
              ON s.character_id=r.character_id AND s.instance_id=r.instance_id
            WHERE r.character_id=@id AND r.account=@account AND s.dungeon_id IN({dungeonIn})
              AND NOT EXISTS(SELECT 1 FROM character_clear_reward_resets reset
                WHERE reset.character_id=r.character_id AND reset.instance_id=r.instance_id)
            """;
        int daily = 0, weekly = 0;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var card = JsonSerializer.Deserialize<DungeonCardReward>(DirectoryName(reader, 0));
                if (card?.Item is null) continue;
                var rowPeriod = DungeonIncountPolicy.Period(DateTimeOffset.FromUnixTimeSeconds(card.CreatedAt));
                if (rowPeriod.Day == period.Day) daily++;
                if (rowPeriod.Week == period.Week) weekly++;
            }
        }
        // 容器沿共享组的真实领奖历史计数，追加额度按券声明的具体容器独立读取。
        var extra = ReadRewardTicketExtra(db, null, owner.Account, characterId, containerItemId is null ? 0 : 1,
            containerItemId ?? limit.GroupId, period);
        return new(daily, weekly, extra.DailyExtra, extra.WeeklyExtra);
    });
}
