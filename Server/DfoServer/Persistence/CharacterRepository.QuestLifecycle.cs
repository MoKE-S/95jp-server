using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Quests;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public QuestLifecycleCommit CommitQuestLifecycle(AccountOwners.Lease owner, QuestLifecyclePlan plan) => owner.Execute(() =>
    {
        ValidateCommitQuestLifecycle(owner, plan);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitQuestLifecycle", deferred: true);
        using var tx = write.Transaction;
        var result = CommitQuestLifecycleInTransaction(db, tx, owner, plan);
        tx.Commit();
        return result;
    });

    internal void ValidateCommitQuestLifecycle(AccountOwners.Lease owner, QuestLifecyclePlan plan)
    {
        var expected = plan.Expected;
        if (expected.Id == 0 || plan.OperationId == Guid.Empty || plan.AcceptanceId == Guid.Empty && !plan.IsPartySceneOnly ||
            plan.ActiveAfter.Length > 30 || plan.ActiveAfter.Any(active => active.Slot >= 30 || active.QuestId is 0 or >= 30000 || active.AcceptanceId == Guid.Empty) ||
            plan.ActiveAfter.Select(active => active.Slot).Distinct().Count() != plan.ActiveAfter.Length ||
            plan.ActiveAfter.Select(active => active.QuestId).Distinct().Count() != plan.ActiveAfter.Length ||
            plan.ActiveAfter.Select(active => active.AcceptanceId).Distinct().Count() != plan.ActiveAfter.Length ||
            !plan.CompletedAfter.SequenceEqual(expected.CompletedQuests.Where(id => plan.CompletedAfter.Contains(id))) ||
            expected.CompletedQuests.Except(plan.CompletedAfter).Any(id => plan.Action != QuestLifecycleAction.Accept || id != plan.QuestId))
            throw new InvalidDataException("任务生命周期规划的身份或活动槽无效");
        if (!plan.AccountCompletedAfter.SequenceEqual(expected.AccountCompletedQuests.Where(plan.AccountCompletedAfter.Contains)) ||
            expected.AccountCompletedQuests.Except(plan.AccountCompletedAfter).Any(id => plan.Action != QuestLifecycleAction.Accept || id != plan.QuestId))
            throw new InvalidDataException("任务生命周期不能改变无关账号完成位");
        ValidateInventoryPlan(expected, plan.Inventory);
    }

    // 复用原入口校验；只参加传入事务，提交后的发布仍归调用方。
    internal QuestLifecycleCommit CommitQuestLifecycleInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, QuestLifecyclePlan plan)
    {
        ValidateCommitQuestLifecycle(owner, plan);
        var expected = plan.Expected;
        var current = Require(db, tx, owner.Account, expected.Name);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", expected.Id);
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@operation", plan.OperationId.ToString("N"));
        string beforeActive = JsonSerializer.Serialize(expected.ActiveMainQuests);
        string afterActive = JsonSerializer.Serialize(plan.ActiveAfter);
        string beforeCompleted = JsonSerializer.Serialize(expected.CompletedQuests);
        string afterCompleted = JsonSerializer.Serialize(plan.CompletedAfter);
        string? sceneEvent = plan.SceneEvent is null ? null : JsonSerializer.Serialize(plan.SceneEvent);
        command.CommandText = """
            SELECT action,quest_id,acceptance_id,before_revision,revision,before_active,after_active,changed_items,scene_event,before_completed,after_completed
            FROM character_quest_lifecycle_receipts WHERE character_id=@id AND account=@account AND operation_id=@operation
            """;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (DirectoryName(reader, 0) != plan.Action.ToString() || reader.GetInt32(1) != plan.QuestId ||
                    DirectoryName(reader, 2) != plan.AcceptanceId.ToString("N") || reader.GetInt64(3) != expected.Revision ||
                    DirectoryName(reader, 5) != beforeActive || DirectoryName(reader, 6) != afterActive ||
                    (reader.IsDBNull(8) ? null : DirectoryName(reader, 8)) != sceneEvent ||
                    !reader.IsDBNull(9) && DirectoryName(reader, 9) != beforeCompleted ||
                    !reader.IsDBNull(10) && DirectoryName(reader, 10) != afterCompleted)
                    throw new InvalidDataException("相同任务操作身份的规划发生变化");
                var changedItems = JsonSerializer.Deserialize<ImmutableArray<InventoryItem>>(DirectoryName(reader, 7));
                var changedIndex = changedItems.ToDictionary(item => item.Position);
                var after = plan.Inventory.After with { Items = plan.Inventory.After.Items.Select(item =>
                    changedIndex.GetValueOrDefault(item.Position, item)).ToImmutableArray() };
                // 原库存提交只在实际账号钱包变化时推进一次版本；按冻结计划恢复，不能借用后续钱包版本。
                if (plan.Inventory.Changed && !plan.Inventory.Before.AccountWallet.Same(after.AccountWallet))
                    after = after with { AccountWallet = after.AccountWallet with
                        { Revision = checked(plan.Inventory.Before.AccountWallet.Revision + 1) } };
                bool projectionCurrent = current.Id == expected.Id && current.Revision == reader.GetInt64(4) &&
                    current.ActiveMainQuests.SequenceEqual(plan.ActiveAfter) && current.Level == expected.Level &&
                    current.Job == expected.Job && current.GrowType == expected.GrowType && current.Position == expected.Position &&
                    current.AcceptedStoryLevel == expected.AcceptedStoryLevel && current.CompletedQuests.SequenceEqual(plan.CompletedAfter) &&
                    current.AccountCompletedQuests.SequenceEqual(plan.AccountCompletedAfter) &&
                    current.Skills.SequenceEqual(expected.Skills) && SameLearning(current.Learning, expected.Learning) &&
                    SameInventory(current.Inventory, new(after, after, "quest_receipt_projection"));
                reader.Close();
                SaveOrVerifySceneClear(db,tx,owner,plan,true);
                SaveOrVerifyReportedClear(db, tx, owner, plan, true);
                return new QuestLifecycleCommit(current, plan, true, projectionCurrent);
            }
        }
        if (plan.RequiredEvent is { } required &&
            !required.Matches(ServerEventRepository.Read(db, tx, required.Schedule.EventId)))
            throw new InvalidOperationException("任务活动计划的原时间表已变化或已停用");
        VerifyQuestPvpRating(db,tx,owner.Account,expected.Id,plan.PvpRating);
        if (current.Id != expected.Id || current.Revision != expected.Revision || current.Level != expected.Level ||
            current.Job != expected.Job || current.GrowType != expected.GrowType || current.Position != expected.Position ||
            current.AcceptedStoryLevel != expected.AcceptedStoryLevel || !current.Skills.SequenceEqual(expected.Skills) ||
            !current.CompletedQuests.SequenceEqual(expected.CompletedQuests) ||
            !current.ActiveMainQuests.SequenceEqual(expected.ActiveMainQuests) || !SameLearning(current.Learning, expected.Learning) ||
            !QuestCycle.Same(current, expected))
            throw new InvalidOperationException("任务原角色、场景、进度或revision已变化");
        var inventory = CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory);
        DirectoryBind(command, "@beforeRevision", expected.Revision);
        if (!plan.Inventory.Changed)
        {
            command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@beforeRevision";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("任务提交revision已变化");
        }
        command.CommandText = "DELETE FROM character_active_main_quests WHERE character_id=@id";
        command.ExecuteNonQuery();
        foreach (var active in plan.ActiveAfter)
        {
            DirectoryBind(command, "@slot", active.Slot);
            DirectoryBind(command, "@quest", active.QuestId);
            DirectoryBind(command, "@scalar", (long)active.ConditionState);
            DirectoryBind(command, "@acceptance", active.AcceptanceId.ToString("N"));
            command.CommandText = """
                INSERT INTO character_active_main_quests(character_id,slot,quest_id,condition_state,acceptance_id)
                VALUES(@id,@slot,@quest,@scalar,@acceptance)
                """;
            command.ExecuteNonQuery();
            foreach (string name in new[] { "@slot", "@quest", "@scalar", "@acceptance" }) command.Parameters.RemoveAt(name);
        }
        foreach (int id in expected.CompletedQuests.Except(plan.CompletedAfter))
        {
            DirectoryBind(command, "@removed", id);
            command.CommandText = "DELETE FROM character_completed_quests WHERE character_id=@id AND quest_id=@removed";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("重复接取的原完成投影已变化");
            command.Parameters.RemoveAt("@removed");
        }
        foreach (int id in expected.AccountCompletedQuests.Except(plan.AccountCompletedAfter))
        {
            DirectoryBind(command, "@removed", id);
            command.CommandText = "DELETE FROM account_completed_quests WHERE account=@account AND quest_id=@removed";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("重复接取的账号完成投影已变化");
            command.Parameters.RemoveAt("@removed");
        }
        var changed = plan.Inventory.ChangedSlots.Select(inventory.Inventory.Find).Where(item => item is not null).Cast<InventoryItem>().ToImmutableArray();
        DirectoryBind(command, "@action", plan.Action.ToString());
        DirectoryBind(command, "@quest", plan.QuestId);
        DirectoryBind(command, "@acceptance", plan.AcceptanceId.ToString("N"));
        DirectoryBind(command, "@revision", checked(expected.Revision + 1));
        DirectoryBind(command, "@beforeActive", beforeActive);
        DirectoryBind(command, "@afterActive", afterActive);
        DirectoryBind(command, "@changed", JsonSerializer.Serialize(changed));
        DirectoryBind(command, "@scene", (object?)sceneEvent ?? DBNull.Value);
        DirectoryBind(command, "@beforeCompleted", beforeCompleted);
        DirectoryBind(command, "@afterCompleted", afterCompleted);
        command.CommandText = """
            INSERT INTO character_quest_lifecycle_receipts(character_id,account,operation_id,action,quest_id,acceptance_id,
                before_revision,revision,before_active,after_active,changed_items,scene_event,before_completed,after_completed)
            VALUES(@id,@account,@operation,@action,@quest,@acceptance,@beforeRevision,@revision,@beforeActive,@afterActive,@changed,@scene,@beforeCompleted,@afterCompleted)
            """;
        command.ExecuteNonQuery();
        SaveOrVerifySceneClear(db,tx,owner,plan,false);
        SaveOrVerifyReportedClear(db, tx, owner, plan, false);
        var committed = Require(db, tx, owner.Account, expected.Name);
        if (committed.Revision != expected.Revision + 1 || !committed.ActiveMainQuests.SequenceEqual(plan.ActiveAfter) ||
            !committed.CompletedQuests.SequenceEqual(plan.CompletedAfter) || !committed.AccountCompletedQuests.SequenceEqual(plan.AccountCompletedAfter))
            throw new InvalidOperationException("持久任务槽与原规划不同");
        return new QuestLifecycleCommit(committed, plan, false, true);
    }

    public Character AdvanceQuestCycle(AccountOwners.Lease owner, Character expected, int day, QuestAutoDailyPlan? daily = null) => owner.Execute(() =>
    {
        ValidateAdvanceQuestCycle(owner, expected, day, daily);
        if (day < expected.QuestCycleDay || day == expected.QuestCycleDay && daily is null) return expected;
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.AdvanceQuestCycle", deferred: true);
        using var tx = write.Transaction;
        var result = AdvanceQuestCycleInTransaction(db, tx, owner, expected, day, daily);
        tx.Commit();
        return result;
    });

    internal void ValidateAdvanceQuestCycle(AccountOwners.Lease owner, Character expected, int day, QuestAutoDailyPlan? daily)
    {
        if (day is < 19000101 or > 99991231)
            throw new InvalidDataException("任务游戏日范围无效");
        // 时钟回拨不阻止选角，也不倒退已保存周期或重新分配已领取的每日资格。
        if (day < expected.QuestCycleDay) return;
        if (daily is not null && (!ReferenceEquals(daily.Expected,expected) || daily.Day != day))
            throw new InvalidOperationException("自动每日规划不属于本次角色和游戏日");
        if (day == expected.QuestCycleDay && daily is null) return;
    }

    // 复用原入口校验；只参加传入事务，提交后的发布仍归调用方。
    internal Character AdvanceQuestCycleInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, Character expected, int day, QuestAutoDailyPlan? daily)
    {
        ValidateAdvanceQuestCycle(owner, expected, day, daily);
        if (day < expected.QuestCycleDay || day == expected.QuestCycleDay && daily is null) return expected;
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.Revision != expected.Revision || !QuestCycle.Same(current, expected) ||
            !current.CompletedQuests.SequenceEqual(expected.CompletedQuests) || !current.ActiveMainQuests.SequenceEqual(expected.ActiveMainQuests))
            throw new InvalidOperationException("任务周期的原角色或进度快照已失效");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", current.Id); DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@revision", current.Revision); DirectoryBind(command, "@day", day);
        command.CommandText = "DELETE FROM character_completed_quests WHERE character_id=@id AND daily_period>0 AND daily_period<@day";
        command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM account_completed_quests WHERE account=@account AND daily_period>0 AND daily_period<@day";
        command.ExecuteNonQuery();
        if (daily is not null)
        {
            // 只替换本次规划改变的自动每日槽；其它活动任务的接取身份和中间进度保持。
            var changed = current.ActiveMainQuests.Except(daily.ActiveAfter).Select(row => row.QuestId)
                .Concat(daily.ActiveAfter.Except(current.ActiveMainQuests).Select(row => row.QuestId)).Distinct().ToHashSet();
            DirectoryBind(command, "@quest", 0);
            foreach (ushort questId in changed)
            {
                command.Parameters["@quest"].Value = questId;
                command.CommandText = "DELETE FROM character_active_main_quests WHERE character_id=@id AND quest_id=@quest";
                command.ExecuteNonQuery();
            }
            DirectoryBind(command, "@slot", 0);
            DirectoryBind(command, "@scalar", 0);
            DirectoryBind(command, "@acceptance", "");
            foreach (var assigned in daily.ActiveAfter.Where(row => changed.Contains(row.QuestId)))
            {
                command.Parameters["@quest"].Value = assigned.QuestId;
                command.Parameters["@slot"].Value = assigned.Slot;
                command.Parameters["@scalar"].Value = assigned.ConditionState;
                command.Parameters["@acceptance"].Value = assigned.AcceptanceId.ToString("N");
                command.CommandText = "INSERT INTO character_active_main_quests(character_id,slot,quest_id,condition_state,acceptance_id) VALUES(@id,@slot,@quest,@scalar,@acceptance)";
                command.ExecuteNonQuery();
            }
        }
        command.CommandText = "UPDATE characters SET quest_cycle_day=@day,revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("任务周期revision已变化");
        var committed = Require(db, tx, owner.Account, expected.Name);
        if (daily is not null && !committed.ActiveMainQuests.SequenceEqual(daily.ActiveAfter))
            throw new InvalidOperationException("每日任务提交与规划的接取身份不符");
        return committed;
    }
}
