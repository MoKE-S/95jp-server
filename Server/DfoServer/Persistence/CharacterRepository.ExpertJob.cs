using System.Data.Common;
using DfoServer.Game.Quests;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IExpertJobSetter
{
    public Character CommitExpertJobClear(AccountOwners.Lease owner, Character expected) => owner.Execute(() =>
    {
        if (expected.ExpertJobType is < 1 or > 4)
            throw new InvalidDataException("没有可放弃的副职业资格");
        using var db = database.Open();
        using var command = db.CreateCommand();
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$account", owner.Account);
        command.CommandText = "SELECT revision FROM characters WHERE id=$id AND account=$account";
        if (command.ExecuteScalar() is not long revision || revision != expected.Revision)
            throw new InvalidOperationException("放弃副职业的角色快照已变化");
        var updated = expected with { ExpertJobType = 0, ExpertJobExperience = 0, ExpertJobRecipes = System.Collections.Immutable.ImmutableHashSet<int>.Empty, Revision = checked(expected.Revision + 1) };
        using var write = db.BeginWrite("CharacterRepository.CommitExpertJobClear");
        using var transaction = write.Transaction;

        var participantResult = CommitExpertJobClearInTransaction(db, transaction, out bool commit, owner, expected);
        if (commit) transaction.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitExpertJobClearInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, Character expected)
    {
        commit = false;
        if (expected.ExpertJobType is < 1 or > 4)
            throw new InvalidDataException("没有可放弃的副职业资格");
        using var command = db.CreateCommand(); command.Transaction = transaction;
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        command.CommandText = "SELECT revision FROM characters WHERE id=@id AND account=@account";
        if (command.ExecuteScalar() is not long revision || revision != expected.Revision)
            throw new InvalidOperationException("放弃副职业的角色快照已变化");
        var updated = expected with { ExpertJobType = 0, ExpertJobExperience = 0, ExpertJobRecipes = System.Collections.Immutable.ImmutableHashSet<int>.Empty, Revision = checked(expected.Revision + 1) };
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM character_expert_job WHERE character_id=@id AND account=@account AND job_type=@type
            """;
        GuildBind(command, "@type", expected.ExpertJobType);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业资格行已变化");
        command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision";
        GuildBind(command, "@revision", expected.Revision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("放弃副职业的角色快照已变化");
        commit = true;
        return updated;
    }

    // 开发GM：直接设置副职业类型与累计熟练度。没有资格时插入，已有资格时改类型与熟练度；
    // 已学附魔图沿用任务授职的语义保留在原行，不清空。
    public Character SetExpertJob(AccountOwners.Lease owner, Character expected, byte type, int experience,
        (int Grade, int Endurance)? machine = null)
    {
        if (type is < 1 or > 4 || experience < 0 ||
            machine is { } state && (type != 3 || state.Grade is < 1 or > 11 || state.Endurance <= 0))
            throw new InvalidDataException("副职业类型或累计熟练度超出已确认范围");
        return owner.Execute(() =>
        {
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.SetExpertJob");
            using var transaction = write.Transaction;

        var participantResult = SetExpertJobInTransaction(db, transaction, out bool commit, owner, expected, type, experience, machine);
        if (commit) transaction.Commit();
        return participantResult;
    });
    }

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character SetExpertJobInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, Character expected, byte type, int experience, (int Grade, int Endurance)? machine = null)
    {
        commit = false;
        if (type is < 1 or > 4 || experience < 0 ||
            machine is { } state && (type != 3 || state.Grade is < 1 or > 11 || state.Endurance <= 0))
            throw new InvalidDataException("副职业类型或累计熟练度超出已确认范围");
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            GuildBind(command, "@id", expected.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@type", type);
            GuildBind(command, "@exp", experience);
            command.CommandText = (db is SqliteConnection ? """
                INSERT INTO character_expert_job(character_id,account,job_type,expertness) VALUES(@id,@account,@type,@exp)
                ON CONFLICT(character_id) DO UPDATE SET
                  account=excluded.account,job_type=excluded.job_type,expertness=excluded.expertness
                WHERE character_expert_job.account=@account
                """ : "UPDATE character_expert_job SET account=@account,job_type=@type,expertness=@exp WHERE character_id=@id AND (character_expert_job.account=@account); INSERT INTO character_expert_job(character_id,account,job_type,expertness) SELECT @id,@account,@type,@exp WHERE NOT EXISTS(SELECT 1 FROM character_expert_job WHERE character_id=@id)");
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业资格没有写入当前角色");
            GuildBind(command, "@revision", expected.Revision);
            command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业资格的角色快照已变化");
            if (machine is { } requested)
                UpsertExpertMeta(command, owner.Account, expected.Id, expected.ExpertGiveUpState, requested.Grade, requested.Endurance);
            commit = true;
            return expected with { ExpertJobType = type, ExpertJobExperience = experience,
                ExpertMachineGrade = machine?.Grade ?? expected.ExpertMachineGrade,
                ExpertMachineEndurance = machine?.Endurance ?? expected.ExpertMachineEndurance,
                Revision = checked(expected.Revision + 1) };
    }
    public Character CommitExpertJobCraft(AccountOwners.Lease owner, Character expected, InventoryPlan inventory, int experience, QuestLifecyclePlan? tutorial = null) =>
        owner.Execute(() =>
        {
            if (expected.ExpertJobType is not (1 or 2 or 4) || experience < expected.ExpertJobExperience || !inventory.Changed)
                throw new InvalidDataException("副职业制作计划非法");
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.CommitExpertJobCraft");
            using var transaction = write.Transaction;

        var participantResult = CommitExpertJobCraftInTransaction(db, transaction, out bool commit, owner, expected, inventory, experience, tutorial);
        if (commit) transaction.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitExpertJobCraftInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, Character expected, InventoryPlan inventory, int experience, QuestLifecyclePlan? tutorial = null)
    {
        commit = false;
            if (expected.ExpertJobType is not (1 or 2 or 4) || experience < expected.ExpertJobExperience || !inventory.Changed)
                throw new InvalidDataException("副职业制作计划非法");
            var current = CommitInventoryInTransaction(db, transaction, owner, expected, inventory);
            current = CommitExpertJobTutorial(db, transaction, expected, current, tutorial);

            ValidateExpertJobQualification(current, expected);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE character_expert_job SET expertness=@exp WHERE character_id=@id AND account=@account AND job_type=@type";
            GuildBind(command, "@exp", experience);
            GuildBind(command, "@id", current.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@type", current.ExpertJobType);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业制作熟练度未写入");
            commit = true;
            return current with { ExpertJobExperience = experience };
    }

    public Character CommitExpertJobExperience(AccountOwners.Lease owner, Character expected, int experience)
    {
        if (experience < 0 || expected.ExpertJobType is < 1 or > 4)
            throw new InvalidDataException("副职业熟练度超出已确认范围");
        return owner.Execute(() =>
        {
            using var db = database.Open();
            using var command = db.CreateCommand();
            command.Parameters.AddWithValue("$id", expected.Id);
            command.Parameters.AddWithValue("$account", owner.Account);
            command.Parameters.AddWithValue("$type", expected.ExpertJobType);
            command.Parameters.AddWithValue("$exp", experience);
            command.Parameters.AddWithValue("$revision", expected.Revision);
            using var write = db.BeginWrite("CharacterRepository.CommitExpertJobExperience");
            using var transaction = write.Transaction;

        var participantResult = CommitExpertJobExperienceInTransaction(db, transaction, out bool commit, owner, expected, experience);
        if (commit) transaction.Commit();
        return participantResult;
    });
    }

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitExpertJobExperienceInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, Character expected, int experience)
    {
        commit = false;
        if (experience < 0 || expected.ExpertJobType is < 1 or > 4)
            throw new InvalidDataException("副职业熟练度超出已确认范围");
            using var command = db.CreateCommand(); command.Transaction = transaction;
            GuildBind(command, "@id", expected.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@type", expected.ExpertJobType);
            GuildBind(command, "@exp", experience);
            GuildBind(command, "@revision", expected.Revision);
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE character_expert_job SET expertness=@exp
                WHERE character_id=@id AND account=@account AND job_type=@type
                """;
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业熟练度没有写入当前角色");
            command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业熟练度的角色快照已变化");
            commit = true;
            return expected with { ExpertJobExperience = experience, Revision = checked(expected.Revision + 1) };
    }

    public Character CommitExpertJobGiveUp(AccountOwners.Lease owner, Character expected, InventoryPlan wallet, int giveUpState, CharacterLearningState learning,
        IReadOnlyList<int>? clearQuests = null)
    {
        if (expected.ExpertJobType is < 1 or > 4 || giveUpState is < 0 or > 3)
            throw new InvalidDataException("没有可放弃的副职业资格");
        learning.Validate();
        var cleared = (clearQuests ?? []).ToHashSet();
        if (cleared.Any(id => id is <= 0 or >= 30000)) throw new InvalidDataException("副职业清理任务编号非法");
        return owner.Execute(() =>
        {
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.CommitExpertJobGiveUp");
            using var transaction = write.Transaction;

        var participantResult = CommitExpertJobGiveUpInTransaction(db, transaction, out bool commit, owner, expected, wallet, giveUpState, learning, clearQuests);
        if (commit) transaction.Commit();
        return participantResult;
    });
    }

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitExpertJobGiveUpInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, Character expected, InventoryPlan wallet, int giveUpState, CharacterLearningState learning, IReadOnlyList<int>? clearQuests = null)
    {
        commit = false;
        if (expected.ExpertJobType is < 1 or > 4 || giveUpState is < 0 or > 3)
            throw new InvalidDataException("没有可放弃的副职业资格");
        learning.Validate();
        var cleared = (clearQuests ?? []).ToHashSet();
        if (cleared.Any(id => id is <= 0 or >= 30000)) throw new InvalidDataException("副职业清理任务编号非法");
            var committed = CommitInventoryInTransaction(db, transaction, owner, expected, wallet);
            ValidateExpertJobQualification(committed, expected);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            GuildBind(command, "@id", expected.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@type", expected.ExpertJobType);
            command.CommandText = "DELETE FROM character_expert_job WHERE character_id=@id AND account=@account AND job_type=@type";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业资格行已变化");
            GuildBind(command, "@quest", 0);
            foreach (int quest in cleared)
            {
                command.Parameters["@quest"].Value = quest;
                command.CommandText = "DELETE FROM character_active_main_quests WHERE character_id=@id AND quest_id=@quest";
                command.ExecuteNonQuery();
                command.CommandText = "DELETE FROM character_completed_quests WHERE character_id=@id AND quest_id=@quest";
                command.ExecuteNonQuery();
            }
            UpsertExpertMeta(command, owner.Account, expected.Id, giveUpState, 1, 300);
            if (!SameLearning(expected.Learning, learning))
            {
                WriteLearning(db, transaction, expected.Id, learning);
                WriteCanonicalSkills(db, transaction, expected.Id, learning);
            }
            commit = true;
            return committed with
            {
                ExpertJobType = 0,
                Learning = learning,
                Skills = learning.Initialized ? learning.Trees.Single(tree => tree.Context == learning.ActiveContext).Skills
                    .Select(skill => new CharacterSkill(skill.Id, skill.Level)).OrderBy(skill => skill.Id).ToArray() : committed.Skills,
                ExpertJobExperience = 0,
                ExpertJobRecipes = System.Collections.Immutable.ImmutableHashSet<int>.Empty,
                ExpertGiveUpState = giveUpState,
                ExpertMachineGrade = 1,
                ExpertMachineEndurance = 300,
                ActiveMainQuests = committed.ActiveMainQuests.Where(row => !cleared.Contains(row.QuestId)).ToArray(),
                CompletedQuests = committed.CompletedQuests.Where(id => !cleared.Contains(id)).ToArray(),
                QuestDailyClaims = committed.QuestDailyClaims.RemoveRange(cleared),
                QuestAnswers = committed.QuestAnswers.RemoveRange(cleared)
            };
    }

    public Character CommitExpertJobMachine(AccountOwners.Lease owner, Character expected, InventoryPlan wallet, int grade,
        int endurance)
    {
        if (expected.ExpertJobType is < 1 or > 4 || grade is < 0 or > 11 || endurance < 0)
            throw new InvalidDataException("副职业机械状态超出已确认范围");
        return owner.Execute(() =>
        {
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.CommitExpertJobMachine");
            using var transaction = write.Transaction;

        var participantResult = CommitExpertJobMachineInTransaction(db, transaction, out bool commit, owner, expected, wallet, grade, endurance);
        if (commit) transaction.Commit();
        return participantResult;
    });
    }

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitExpertJobMachineInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, Character expected, InventoryPlan wallet, int grade, int endurance)
    {
        commit = false;
        if (expected.ExpertJobType is < 1 or > 4 || grade is < 0 or > 11 || endurance < 0)
            throw new InvalidDataException("副职业机械状态超出已确认范围");
            var committed = CommitInventoryInTransaction(db, transaction, owner, expected, wallet);
            ValidateExpertJobQualification(committed, expected);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            UpsertExpertMeta(command, owner.Account, expected.Id, committed.ExpertGiveUpState, grade, endurance);
            commit = true;
            return committed with { ExpertMachineGrade = grade, ExpertMachineEndurance = endurance };
    }

    public Character CommitExpertJobAction(AccountOwners.Lease owner, DfoServer.Game.ExpertJob.ExpertJobActionPlan plan) =>
        owner.Execute(() =>
        {
            var expected = plan.Expected;
            if (expected.ExpertJobType is not (1 or 3) || plan.Experience < expected.ExpertJobExperience ||
                plan.Endurance < 0 || plan.Endurance >= expected.ExpertMachineEndurance || !plan.Inventory.Changed)
                throw new InvalidDataException("副职业操作计划非法");
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.CommitExpertJobAction");
            using var transaction = write.Transaction;

        var participantResult = CommitExpertJobActionInTransaction(db, transaction, out bool commit, owner, plan);
        if (commit) transaction.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitExpertJobActionInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, DfoServer.Game.ExpertJob.ExpertJobActionPlan plan)
    {
        commit = false;
            var expected = plan.Expected;
            if (expected.ExpertJobType is not (1 or 3) || plan.Experience < expected.ExpertJobExperience ||
                plan.Endurance < 0 || plan.Endurance >= expected.ExpertMachineEndurance || !plan.Inventory.Changed)
                throw new InvalidDataException("副职业操作计划非法");
            var current = CommitInventoryInTransaction(db, transaction, owner, expected, plan.Inventory);
            if (!plan.Succeeded && plan.Tutorial is not null) throw new InvalidDataException("失败操作不能推进副职业教程");
            current = CommitExpertJobTutorial(db, transaction, expected, current, plan.Tutorial);
            ValidateExpertJobQualification(current, expected);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE character_expert_job SET expertness=@exp WHERE character_id=@id AND account=@account AND job_type=@type";
            GuildBind(command, "@exp", plan.Experience);
            GuildBind(command, "@id", current.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@type", current.ExpertJobType);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业操作熟练度未写入");
            UpsertExpertMeta(command, owner.Account, current.Id, current.ExpertGiveUpState, current.ExpertMachineGrade, plan.Endurance);
            commit = true;
            return current with { ExpertJobExperience = plan.Experience, ExpertMachineEndurance = plan.Endurance };
    }

    public Character CommitExpertJobLearning(AccountOwners.Lease owner, DfoServer.Game.ExpertJob.ExpertJobLearningPlan plan) =>
        owner.Execute(() =>
        {
            var expected = plan.Expected;
            if (expected.ExpertJobType is not (1 or 2 or 4) || expected.ExpertJobRecipes.Contains(plan.RecipeId) ||
                expected.ExpertJobRecipes.Count >= byte.MaxValue || plan.RecipeId <= 0 || !plan.Inventory.Changed)
                throw new InvalidDataException("副职业设计图学习计划非法");
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.CommitExpertJobLearning");
            using var transaction = write.Transaction;

        var participantResult = CommitExpertJobLearningInTransaction(db, transaction, out bool commit, owner, plan);
        if (commit) transaction.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitExpertJobLearningInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction transaction, out bool commit, AccountOwners.Lease owner, DfoServer.Game.ExpertJob.ExpertJobLearningPlan plan)
    {
        commit = false;
            var expected = plan.Expected;
            if (expected.ExpertJobType is not (1 or 2 or 4) || expected.ExpertJobRecipes.Contains(plan.RecipeId) ||
                expected.ExpertJobRecipes.Count >= byte.MaxValue || plan.RecipeId <= 0 || !plan.Inventory.Changed)
                throw new InvalidDataException("副职业设计图学习计划非法");
            var committed = CommitInventoryInTransaction(db, transaction, owner, expected, plan.Inventory);
            ValidateExpertJobQualification(committed, expected);
            var recipes = committed.ExpertJobRecipes.Add(plan.RecipeId);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE character_expert_job SET learned_recipes=@recipes WHERE character_id=@id AND account=@account AND job_type=@type";
            GuildBind(command, "@recipes", System.Text.Json.JsonSerializer.Serialize(recipes.Order().ToArray()));
            GuildBind(command, "@id", expected.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@type", expected.ExpertJobType);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业配方没有写入当前角色");
            commit = true;
            return committed with { ExpertJobRecipes = recipes };
    }

    static Character CommitExpertJobTutorial(DbConnection db, DbTransaction transaction, Character expected,
        Character current, QuestLifecyclePlan? tutorial)
    {
        if (tutorial is null) return current;
        if (!ReferenceEquals(tutorial.Expected, expected) || tutorial.Action != QuestLifecycleAction.Condition ||
            tutorial.QuestId != QuestExpertJobProgress.TutorialQuest(expected.ExpertJobType) || tutorial.AcceptanceId == Guid.Empty ||
            tutorial.ActiveAfter.Single(row => row.AcceptanceId == tutorial.AcceptanceId).ConditionState != 0)
            throw new InvalidDataException("副职业教程计划非法");
        var target = current.ActiveMainQuests.Single(row => row.AcceptanceId == tutorial.AcceptanceId && row.QuestId == tutorial.QuestId);
        if (target.ConditionState != 1) throw new InvalidOperationException("副职业教程接取身份已变化");
        var active = current.ActiveMainQuests.Select(row => row == target ? row with { ConditionState = 0 } : row).ToArray();
        WriteQuestConditions(db, transaction, current.Id, current.ActiveMainQuests, active);
        return current with { ActiveMainQuests = active };
    }

    static void UpsertExpertMeta(DbCommand command, string account, ushort id, int giveUpState, int grade, int endurance)
    {
        command.Parameters.Clear();
        GuildBind(command, "@id", id);
        GuildBind(command, "@account", account);
        GuildBind(command, "@giveup", giveUpState);
        GuildBind(command, "@grade", grade);
        GuildBind(command, "@endurance", endurance);
        command.CommandText = (command.Connection is SqliteConnection ? """
            INSERT INTO character_expert_meta(character_id,account,giveup_state,machine_grade,machine_endurance)
            VALUES(@id,@account,@giveup,@grade,@endurance)
            ON CONFLICT(character_id) DO UPDATE SET
              account=excluded.account,
              giveup_state=excluded.giveup_state,
              machine_grade=excluded.machine_grade,
              machine_endurance=excluded.machine_endurance
            WHERE character_expert_meta.account=@account
            """ : "UPDATE character_expert_meta SET account=@account, giveup_state=@giveup, machine_grade=@grade, machine_endurance=@endurance WHERE character_id=@id AND (character_expert_meta.account=@account); INSERT INTO character_expert_meta(character_id,account,giveup_state,machine_grade,machine_endurance) SELECT @id,@account,@giveup,@grade,@endurance WHERE NOT EXISTS(SELECT 1 FROM character_expert_meta WHERE character_id=@id)");
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副职业元数据没有写入当前角色");
    }
}
