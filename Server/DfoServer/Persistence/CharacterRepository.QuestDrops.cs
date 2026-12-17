using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Quests;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static void SaveQuestDrops(DbConnection db, DbTransaction tx, string account, QuestDropPlan plan, InventorySnapshot actual, MariaDbRowCountWrites? writes = null)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            INSERT INTO character_quest_drop_receipts(character_id,account,event_id,before_revision,revision,plan_snapshot,changed_items)
            VALUES(@id,@account,@event,@before,@revision,@snapshot,@items)
            """;
        DirectoryBind(command, "@id",plan.Expected.Id); DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@event",plan.EventId.ToString("N")); DirectoryBind(command, "@before",plan.Expected.Revision);
        DirectoryBind(command, "@revision",plan.Expected.Revision + 1); DirectoryBind(command, "@snapshot",plan.Snapshot);
        DirectoryBind(command, "@items",JsonSerializer.Serialize(actual.Items.Where(item => plan.Inventory.ChangedSlots.Contains(item.Position)).ToImmutableArray()));
        if (writes is null) command.ExecuteNonQuery();
        else writes.Add(command, "任务掉落回执行数异常");
    }

    static void VerifyQuestDrops(DbConnection db, DbTransaction tx, string account, ushort characterId, Guid eventId, QuestDropPlan? plan)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT plan_snapshot FROM character_quest_drop_receipts WHERE character_id=@id AND account=@account AND event_id=@event";
        DirectoryBind(command, "@id",characterId); DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@event",eventId.ToString("N"));
        string? saved = DirectoryScalarText(command.ExecuteScalar()) as string;
        if (saved != plan?.Snapshot) throw new InvalidDataException("同一死亡事件的任务掉落结果发生变化");
    }
}
