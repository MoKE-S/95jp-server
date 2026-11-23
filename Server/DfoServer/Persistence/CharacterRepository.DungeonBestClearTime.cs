using DfoServer.Game.Dungeons;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static DungeonBestClearTime? SaveBestClearTime(SqliteConnection db, SqliteTransaction tx, string account,
        SinglePlayerDungeonRun run, PreparedDungeonSettlement prepared, bool duplicate)
    {
        if (prepared.RecordableClearTime is not { } elapsed) return null;
        var identity = prepared.Fact.Identity;
        string instance = identity.InstanceId.ToString("N");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$character", identity.CharacterId);
        command.Parameters.AddWithValue("$dungeon", (long)run.DungeonId);
        command.Parameters.AddWithValue("$difficulty", run.Entry.Difficulty);
        command.CommandText = """
            SELECT account,best_clear_time_ms,updated_instance_id,updated_is_new_record
            FROM character_dungeon_best_clear_times
            WHERE character_id=$character AND dungeon_id=$dungeon AND difficulty=$difficulty
            """;
        uint? previous = null;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetString(0) != account) throw new InvalidDataException("最佳通关时间账号归属不匹配");
                previous = checked((uint)reader.GetInt64(1));
                if (duplicate) return new(previous.Value, reader.GetString(2) == instance && reader.GetBoolean(3));
            }
        }
        if (duplicate || (previous is { } best && elapsed >= best)) return new(previous ?? elapsed, false);
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$elapsed", (long)elapsed);
        command.Parameters.AddWithValue("$instance", instance);
        command.CommandText = previous.HasValue
            ? """
              UPDATE character_dungeon_best_clear_times
              SET best_clear_time_ms=$elapsed,updated_instance_id=$instance,updated_is_new_record=1
              WHERE character_id=$character AND account=$account AND dungeon_id=$dungeon AND difficulty=$difficulty
              """
            : """
              INSERT INTO character_dungeon_best_clear_times
              (character_id,account,dungeon_id,difficulty,best_clear_time_ms,updated_instance_id,updated_is_new_record)
              VALUES($character,$account,$dungeon,$difficulty,$elapsed,$instance,0)
              """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("最佳通关时间写入失败");
        return new(elapsed, previous.HasValue);
    }
}
