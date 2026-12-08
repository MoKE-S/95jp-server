using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Quests;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public QuestClearReceipt? LoadQuestClear(AccountOwners.Lease owner, Character expected, ushort questId) => owner.Execute(() =>
    {
        if (questId is 0 or >= 30000 || expected.CompletedQuests.Contains(questId))
            return null;
        var active = expected.ActiveMainQuests.SingleOrDefault(quest => quest.QuestId == questId);
        if (active is not { ConditionState: 0 } || active.AcceptanceId == Guid.Empty)
            return null;
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.Revision != expected.Revision ||
            !current.ActiveMainQuests.SequenceEqual(expected.ActiveMainQuests) ||
            !current.CompletedQuests.SequenceEqual(expected.CompletedQuests))
            throw new InvalidOperationException("任务查询的角色revision或接取状态已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@id", current.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@acceptance", active.AcceptanceId.ToString("N"));
        GuildBind(command, "@slot", active.Slot);
        GuildBind(command, "@quest", questId);
        command.CommandText = """
            SELECT r.event_id,r.instance_id,r.task_attempt,r.epoch,r.revision,r.dungeon_id,r.map_id,r.source_type
            FROM character_quest_clear_receipts r LEFT JOIN character_dungeon_growth_receipts g
            ON g.character_id=r.character_id AND g.event_id=r.growth_event_id AND g.account=r.account
            LEFT JOIN character_dungeon_scene_clear_receipts s
            ON s.character_id=r.character_id AND s.operation_id=r.scene_operation_id AND s.account=r.account
            LEFT JOIN character_quest_lifecycle_receipts l
            ON l.character_id=s.character_id AND l.operation_id=s.operation_id AND l.account=s.account
            WHERE r.character_id=@id AND r.account=@account AND r.acceptance_id=@acceptance
              AND r.quest_id=@quest AND r.quest_slot=@slot
              AND ((r.source_type='MonsterDeath' AND g.event_id=r.event_id AND r.scene_operation_id IS NULL
                AND g.instance_id=r.instance_id AND g.task_attempt=r.task_attempt
                AND g.map_id=r.map_id AND g.epoch+1=r.epoch AND g.revision=r.revision)
               OR (r.source_type='PassiveObject' AND s.operation_id=r.event_id AND r.growth_event_id IS NULL
                AND s.source_type='PassiveObject' AND s.instance_id=r.instance_id AND s.task_attempt=r.task_attempt
                AND s.map_id=r.map_id AND s.dungeon_id=r.dungeon_id AND s.epoch=r.epoch AND s.revision=r.revision
                AND l.action='Condition' AND l.scene_event IS NOT NULL AND l.revision=s.revision))
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        long revision = reader.GetInt64(4);
        if (revision > current.Revision)
            throw new InvalidDataException("持久清图revision晚于实际角色");
        var receipt = new QuestClearReceipt(active.AcceptanceId, questId, active.Slot, Guid.ParseExact(DirectoryName(reader, 0), "N"),
            Guid.ParseExact(DirectoryName(reader, 1), "N"), reader.GetInt64(2), reader.GetInt64(3), revision)
            { DungeonId = reader.GetInt32(5), MapId = reader.GetInt32(6), SourceType = Enum.Parse<QuestClearSourceType>(DirectoryName(reader, 7)) };
        reader.Close();
        if (receipt.SourceType == QuestClearSourceType.PassiveObject)
            VerifySceneDeathLedger(db,tx,owner.Account,current.Id,receipt.EventId,receipt.InstanceId,receipt.TaskAttempt);
        return receipt;
    });

    // 清图事实与末次死亡经验共用事务；C2S33及诊断状态不能进入此入口。
    private bool SaveOrVerifyQuestClear(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        SinglePlayerDungeonRun run, PreparedDungeonDeath prepared, Character current, bool verifyOnly)
    {
        var entry = run.Entry;
        var clear = prepared.Result.ClearFact;
        var roomClear = prepared.Result.RoomClearFact;
        var clearIdentity = clear?.Identity ?? roomClear?.Identity;
        var clearMap = clear?.ClearMap ?? roomClear?.Map;
        uint? clearDungeon = clear?.DungeonId ?? roomClear?.DungeonId;
        var clearDeaths = clear?.ConfirmedDeathEvents ?? roomClear?.ConfirmedDeathEvents;
        using var command = db.CreateCommand(); command.Transaction = tx;
        DirectoryBind(command, "@id", current.Id);
        DirectoryBind(command, "@event", prepared.Death.EventId.ToString("N"));
        command.CommandText = """
            SELECT account,acceptance_id,quest_id,quest_slot,instance_id,task_attempt,epoch,dungeon_id,map_id,source_type
            FROM character_quest_clear_receipts WHERE character_id=@id AND event_id=@event
            """;
        var saved = new HashSet<Guid>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                Guid acceptance = Guid.ParseExact(DirectoryName(reader, 1), "N");
                if (clearIdentity is null || DirectoryName(reader, 0) != owner.Account || !entry.QuestAcceptances.Any(row =>
                    row.AcceptanceId == acceptance && row.QuestId == reader.GetInt32(2) && row.Slot == reader.GetInt32(3)) ||
                    DirectoryName(reader, 9) != nameof(QuestClearSourceType.MonsterDeath) ||
                    DirectoryName(reader, 4) != clearIdentity.InstanceId.ToString("N") || reader.GetInt64(5) != clearIdentity.TaskAttempt ||
                    reader.GetInt64(6) != clearIdentity.Epoch || reader.GetInt32(7) != clearDungeon || reader.GetInt32(8) != clearMap?.Id)
                    throw new InvalidDataException("清图重放的接取身份、实例或地图不一致");
                saved.Add(acceptance);
            }
        }
        if (clearIdentity is null) return false;
        // 接取身份在入场时冻结；资源缺失或玩法未支持不产生完成事实。
        var targets = current.ActiveMainQuests.Where(row => row.ConditionState > 0 && QuestHuntProgress.Bound(row, entry) &&
            quests is not null && quests.TryGet(row.QuestId, out var quest) && QuestCoverage.HasOrdinaryDeclarations(quest) &&
            (QuestClearEligibility.IsSingleMap(quest) && row.ConditionState == 1 && quest.IntData[0] == clearMap?.Id &&
                QuestClearEligibility.HasRequiredActors(quest,run,prepared.Result.Snapshot) &&
                (quest.DungeonIndex is null or < 0 || quest.DungeonIndex == entry.DungeonId) ||
             clear is not null && (QuestEligibility.InspectResource(quest).Entry is QuestResourceEntry.Ordinary or QuestResourceEntry.Dialogue or QuestResourceEntry.Creature ||
                    QuestAutoDailyPlan.Supports(quest)) &&
                QuestDungeonClearProgress.Matches(quest,entry,run) && QuestDungeonClearProgress.ValidScalar(quest,row.ConditionState))).ToArray();
        if (targets.Length == 0 && saved.Count == 0) return false;
        if (!(roomClear is null ? QuestClearEligibility.TryValidate(entry, prepared) : QuestClearEligibility.TryValidateRoom(run,prepared)))
            throw new InvalidDataException("任务清图需要同一正式实例的终点或目标房末次可信死亡事实");
        if (verifyOnly)
        {
            // 中间次数只有growth账本和持久scalar；最终归零才产生可领奖清图凭据。
            if (targets.Any(row => quests!.TryGet(row.QuestId,out var quest) && QuestClearEligibility.IsSingleMap(quest) &&
                !saved.Contains(row.AcceptanceId)))
                throw new InvalidDataException("已提交的末次死亡缺少同事务清图账本");
            return false;
        }
        if (saved.Count != 0) throw new InvalidDataException("新死亡不能覆盖已有清图账本");
        DirectoryBind(command, "@instance", clearIdentity.InstanceId.ToString("N"));
        DirectoryBind(command, "@attempt", clearIdentity.TaskAttempt);
        command.CommandText = """
            SELECT event_id FROM character_dungeon_growth_receipts
            WHERE character_id=@id AND instance_id=@instance AND task_attempt=@attempt
            """;
        var committedDeaths = new HashSet<Guid>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) committedDeaths.Add(Guid.ParseExact(DirectoryName(reader, 0), "N"));
        if (!committedDeaths.SetEquals(clearDeaths!))
            throw new InvalidDataException("清图事件集合与本实例已提交死亡不一致");
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@epoch", clearIdentity.Epoch);
        DirectoryBind(command, "@generation", owner.Generation);
        DirectoryBind(command, "@revision", checked(current.Revision + 1));
        DirectoryBind(command, "@dungeon", clearDungeon!.Value);
        DirectoryBind(command, "@map", clearMap!.Id);
        DirectoryBind(command, "@slot", 0); DirectoryBind(command, "@quest", 0);
        DirectoryBind(command, "@before", 0L); DirectoryBind(command, "@remaining", 0L);
        DirectoryBind(command, "@acceptance", "");
        bool changed = false;
        foreach (var target in targets)
        {
            if (QuestDungeonClearProgress.CountOncePerDay(quests!.Get(target.QuestId)))
            {
                using var daily = db.CreateCommand(); daily.Transaction = tx;
                DirectoryBind(daily, "@id",current.Id); DirectoryBind(daily, "@account", DirectoryText(db, owner.Account));
                DirectoryBind(daily, "@quest",target.QuestId); DirectoryBind(daily, "@day",current.QuestCycleDay);
                DirectoryBind(daily, "@event",prepared.Death.EventId.ToString("N"));
                DirectoryBind(daily, "@revision",checked(current.Revision+1));
                // 角色级账本不随放弃或重接删除；与原死亡和scalar共用事务，重登不能重置当天资格。
                daily.CommandText = (db is SqliteConnection ? """
                    INSERT INTO character_quest_daily_clear(character_id,account,quest_id,day,event_id,revision)
                    VALUES(@id,@account,@quest,@day,@event,@revision)
                    ON CONFLICT(character_id,quest_id) DO UPDATE SET day=excluded.day,event_id=excluded.event_id,revision=excluded.revision
                    WHERE account=excluded.account AND day<excluded.day
                    """ : "UPDATE character_quest_daily_clear SET day=@day,event_id=@event,revision=@revision WHERE character_id=@id AND quest_id=@quest AND (account=@account AND day<@day); INSERT INTO character_quest_daily_clear(character_id,account,quest_id,day,event_id,revision) SELECT @id,@account,@quest,@day,@event,@revision WHERE NOT EXISTS(SELECT 1 FROM character_quest_daily_clear WHERE character_id=@id AND quest_id=@quest)");
                if (daily.ExecuteNonQuery() == 0) continue;
            }
            command.Parameters["@slot"].Value = target.Slot; command.Parameters["@quest"].Value = target.QuestId;
            command.Parameters["@acceptance"].Value = target.AcceptanceId.ToString("N");
            command.Parameters["@before"].Value = (long)target.ConditionState;
            command.Parameters["@remaining"].Value = (long)target.ConditionState - 1;
            command.CommandText = """
                UPDATE character_active_main_quests SET condition_state=@remaining
                WHERE character_id=@id AND slot=@slot AND quest_id=@quest AND condition_state=@before AND acceptance_id=@acceptance
                """;
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("原任务条件不能原子达成");
            changed = true;
            if (target.ConditionState != 1) continue;
            command.CommandText = """
                INSERT INTO character_quest_clear_receipts(character_id,account,acceptance_id,quest_id,quest_slot,event_id,
                  instance_id,task_attempt,epoch,dungeon_id,map_id,generation,revision,source_type,growth_event_id,scene_operation_id)
                VALUES(@id,@account,@acceptance,@quest,@slot,@event,@instance,@attempt,@epoch,@dungeon,@map,@generation,@revision,
                  'MonsterDeath',@event,NULL)
                """;
            command.ExecuteNonQuery();
        }
        return changed;
    }
}
