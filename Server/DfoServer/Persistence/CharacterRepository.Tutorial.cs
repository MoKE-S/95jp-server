using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Characters;
using DfoServer.Game.Tutorials;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{

    public TutorialCheckpointResult CommitTutorialCheckpoint(AccountOwners.Lease owner, TutorialCheckpointPlan plan) => owner.Execute(() =>
    {
        var expected = plan.Expected;
        plan.After.Validate();
        if (expected.Tutorial is not { } before || plan.EventId == Guid.Empty || plan.After.DungeonId != before.DungeonId ||
            before.Completed && !plan.After.Completed || before.RewardReceived && !plan.After.RewardReceived ||
            plan.Kind is not ("death" or "settlement" or "reward" or "skip" or "clear") ||
            plan.Identity is { } identity && (identity.CharacterId != expected.Id || identity.QuestId != 0 ||
                identity.TaskAttempt != expected.DungeonState?.LastAttempt || plan.MapId <= 0) ||
            plan.Experience == 0 && plan.Growth is not null && plan.Kind != "death" ||
            (plan.Experience > 0 || plan.Kind == "death") && (plan.Growth is not { } growth ||
                growth.CharacterId != expected.Id || growth.Revision != expected.Revision ||
                growth.RequestedExperience != plan.Experience || !SameLearning(growth.Before, expected.Learning)))
            throw new InvalidDataException("训练检查点不是原角色、实例和完整规划");
        if (plan.Kind != "reward" && (plan.Inventory.Changed || plan.After.RewardReceived != before.RewardReceived) ||
            plan.Kind == "reward" && (before.Completed || before.RewardReceived || !plan.After.RewardReceived ||
                plan.After.Completed != before.Completed || plan.Experience != 0 || plan.Position != expected.Position) ||
            plan.Kind is "skip" or "clear" && (!plan.After.Completed || plan.Experience != 0) ||
            plan.Kind == "death" && (plan.Death is null || plan.Death.Death.EventId != plan.EventId ||
                plan.Death.Death.Identity != plan.Identity || plan.Death.Death.MonsterKey != plan.Subject ||
                plan.Growth is null || plan.DeathReward is not { } reward || reward.Amount != plan.Experience ||
                reward.MonsterId != plan.Death.Monster.MonsterId || reward.MonsterLevel != plan.Death.Monster.CandidateLevel ||
                reward.ResourceSource != DungeonKillExperienceCatalog.ResourcePath || string.IsNullOrWhiteSpace(reward.RuleId) || reward.RuleId.Length > 128 ||
                plan.After.Completed != (before.Completed || plan.Death.Result.ClearFact is not null)) ||
            plan.Kind != "death" && (plan.Death is not null || plan.DeathReward is not null || plan.Loot is not null) ||
            plan.Kind == "settlement" && !plan.After.Completed)
            throw new InvalidDataException("训练检查点类型与状态或资产变化不一致");
        ValidateInventoryPlan(expected, plan.Inventory);
        if (plan.Inventory.ChangedSlots.Any(slot => slot.List != InventoryListType.Main) ||
            !SameInventory(plan.Inventory.After, new InventoryPlan(plan.Inventory.Before with { Items = plan.Inventory.After.Items },
                plan.Inventory.After, "tutorial_metadata")))
            throw new InvalidDataException("训练检查点不能修改钱包、仓库、容量或其他非物品资产");
        string snapshot = JsonSerializer.Serialize(new
        {
            Before = before, plan.After, plan.Position, plan.Growth, plan.DeathReward,
            plan.Inventory.Reason,
            Slots = plan.Inventory.ChangedSlots.Select(slot => new
            {
                Slot = slot, Before = plan.Inventory.BeforeIndex.Find(slot), After = plan.Inventory.AfterIndex.Find(slot)
            }),
            Currencies = plan.Inventory.ChangedCurrencies.Select(kind => new
            {
                Kind = kind, Before = DfoServer.Game.Currency.CurrencyWallet.Get(plan.Inventory.Before, kind),
                After = DfoServer.Game.Currency.CurrencyWallet.Get(plan.Inventory.After, kind)
            })
        });
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitTutorialCheckpoint", deferred: true);
        using var tx = write.Transaction;
        var current = Require(db, tx, owner.Account, expected.Name);
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@id", expected.Id); GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@event", plan.EventId.ToString("N")); GuildBind(command, "@kind", plan.Kind);
        GuildBind(command, "@instance", (plan.Identity?.InstanceId ?? Guid.Empty).ToString("N"));
        GuildBind(command, "@attempt", plan.Identity?.TaskAttempt ?? 0); GuildBind(command, "@epoch", plan.Identity?.Epoch ?? 0);
        GuildBind(command, "@map", plan.MapId); GuildBind(command, "@subject", plan.Subject);
        GuildBind(command, "@experience", plan.Experience); GuildBind(command, "@before", expected.Revision);
        GuildBind(command, "@snapshot", snapshot);
        command.CommandText = """
            SELECT account,kind,instance_id,task_attempt,epoch,map_id,subject,experience,before_revision,plan_snapshot
            FROM character_tutorial_receipts WHERE character_id=@id AND event_id=@event
            """;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (DirectoryName(reader, 0) != owner.Account || DirectoryName(reader, 1) != plan.Kind ||
                    DirectoryName(reader, 2) != (plan.Identity?.InstanceId ?? Guid.Empty).ToString("N") ||
                    reader.GetInt64(3) != (plan.Identity?.TaskAttempt ?? 0) || reader.GetInt64(4) != (plan.Identity?.Epoch ?? 0) ||
                    reader.GetInt32(5) != plan.MapId || reader.GetInt64(6) != plan.Subject ||
                    reader.GetInt64(7) != plan.Experience || reader.GetInt64(8) != expected.Revision || DirectoryName(reader, 9) != snapshot)
                    throw new InvalidDataException("同一训练事件的来源或奖励发生变化");
                reader.Close();
                if (plan.Death is { } original) VerifyFrozenDungeonLoot(db, tx, owner, expected.Id, original.Death.EventId, plan.Loot);
                tx.Commit();
                if (plan.Death is { } replayed) CacheDungeonLoot(owner, expected, replayed, plan.Loot);
                return new TutorialCheckpointResult(current, true);
            }
        }
        if (current.Id != expected.Id || current.Revision != expected.Revision || current.Tutorial != before ||
            current.DungeonState != expected.DungeonState || current.Level != expected.Level || current.Job != expected.Job ||
            current.GrowType != expected.GrowType || current.Position != expected.Position || !SameLearning(current.Learning, expected.Learning))
            throw new InvalidOperationException("训练角色、revision、状态或成长前提已变化");
        current = CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory);
        GuildBind(command, "@revision", current.Revision);
        GuildBind(command, "@increment", plan.Inventory.Changed ? 0 : 1);
        GuildBind(command, "@level", plan.Growth?.TargetLevel ?? current.Level);
        GuildBind(command, "@targetExperience", checked((long)(plan.Growth?.Learning.Experience ?? current.Learning.Experience)));
        Bind(command, "", plan.Position);
        command.CommandText = """
            UPDATE characters SET revision=revision+@increment,level=@level,experience=@targetExperience,
              town=@town,area=@area,x=@x,y=@y,direction=@direction
            WHERE id=@id AND account=@account AND revision=@revision
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("训练提交角色revision变化");
        uint proficiencyGained = 0;
        AdventureProgressionCommit? adventureCommit = null;
        if (plan.Growth is { } progress)
        {
            WriteLearning(db, tx, expected.Id, progress.Learning);
            WriteCanonicalSkills(db, tx, expected.Id, progress.Learning);
            // 训练击杀经验同样累积熟练度；先按训练前快照推进，再随同一事务提交。
            if (expected.DungeonState is { } dungeonState)
            {
                var proficiencyGain = ProficiencyProgression.Gain(progress.PreviousLevel, progress.Before.Experience,
                    checked((uint)progress.RequestedExperience), progress.Catalog);
                if (ProficiencyProgression.Advance(new(dungeonState.ProficiencyLevel, dungeonState.ProficiencyExperience),
                        proficiencyGain, progress.Catalog) is { } proficiency)
                {
                    WriteProficiency(db, tx, owner.Account, expected.Id, proficiency.Before, proficiency.After);
                    proficiencyGained = checked((uint)proficiency.Credited);
                }
            }
            // 训练检查点击杀/通关经验属于经验获取，按同一模型计入冒险团。
            if (plan.Experience > 0 &&
                CreditAdventure(db, tx, owner.Account, expected.Id, AdventureCreditSource.Earned, plan.Experience,
                    EffectivePosition(expected.Level, expected.Learning.Experience), expected.Level, progress.TargetLevel,
                    DateTimeOffset.UtcNow) is { } credit)
                adventureCommit = WriteAdventureCredit(db, tx, owner.Account, credit, AdventureCreditSource.Earned, adventureCatalog!);
        }
        GuildBind(command, "@completed", plan.After.Completed); GuildBind(command, "@reward", plan.After.RewardReceived);
        command.CommandText = "UPDATE character_tutorial_state SET completed=@completed,reward_received=@reward WHERE character_id=@id AND account=@account";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("训练状态owner缺失");
        if (plan.Death is { } death)
        {
            WriteDungeonGrowthReceipt(db, tx, owner, expected, death, plan.DeathReward!, plan.Growth!, proficiencyGained);
            SaveFrozenDungeonLoot(db, tx, owner, expected, death, plan.Loot);
        }
        command.Parameters["@revision"].Value = checked(expected.Revision + 1);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_tutorial_receipts VALUES(@id,@account,@event,@kind,@instance,@attempt,@epoch,@map,@subject,@experience,@before,@revision,@snapshot)
            """ : "INSERT INTO character_tutorial_receipts(character_id,account,event_id,kind,instance_id,task_attempt,epoch,map_id,subject,experience,before_revision,revision,plan_snapshot) VALUES(@id,@account,@event,@kind,@instance,@attempt,@epoch,@map,@subject,@experience,@before,@revision,@snapshot)");
        command.ExecuteNonQuery();
        var committed = Require(db, tx, owner.Account, expected.Name);
        if (committed.Revision != expected.Revision + 1 || committed.Tutorial != plan.After || committed.Position != plan.Position)
            throw new InvalidOperationException("训练持久结果与规划不一致");
        tx.Commit();
        if (adventureCommit is not null) owner.Display.GrowthCommitted();
        if (plan.Death is { } savedDeath) CacheDungeonLoot(owner, expected, savedDeath, plan.Loot);
        return new TutorialCheckpointResult(committed, false) { Adventure = adventureCommit };
    });
}
