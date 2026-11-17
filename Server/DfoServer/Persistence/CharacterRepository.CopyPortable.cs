using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.Game.Quests;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static readonly HashSet<string> CopyPhysicalGeneratedColumns = new(StringComparer.Ordinal)
    {
        "__r95_name_key", "__r95_acceptance", "__r95_active_account", "__r95_active_npc", "__r95_active_raid",
        "__r95_daily_source", "__r95_pending_character", "__r95_shared_list"
    };

    // SQLite仍沿原连接UDF；Maria在同一外层事务投影实际行，不安装全局/持久函数。
    static void CopyCharacterRows(DbConnection db, DbTransaction tx, Character source,
        ushort target, string account, IReadOnlyDictionary<long, long> uids)
    {
        if (db is SqliteConnection sqlite)
        {
            CopyCharacterRows(sqlite, (SqliteTransaction)tx, source, target, account, uids);
            return;
        }
        var guids = new Dictionary<Guid, Guid>();
        Guid NewGuid(Guid value)
        {
            if (value == Guid.Empty) return value;
            if (!guids.TryGetValue(value, out var result)) guids.Add(value, result = Guid.NewGuid());
            return result;
        }
        string GuidText(string text) => Guid.TryParse(text, out var value) ? NewGuid(value).ToString(text.Length == 36 ? "D" : "N") : text;
        static string Text(object value) => value is byte[] bytes ? new UTF8Encoding(false, true).GetString(bytes) : (string)value;
        string Snapshot(string json)
        {
            var root = JsonNode.Parse(json) ?? throw new InvalidDataException("阶段来源快照缺失");
            JsonNode? Rewrite(JsonNode? node, string key = "")
            {
                if (node is JsonObject obj)
                {
                    foreach (string name in obj.Select(pair => pair.Key).ToArray()) obj[name] = Rewrite(obj[name]?.DeepClone(), name);
                    return obj;
                }
                if (node is JsonArray array) return new JsonArray(array.Select(child => Rewrite(child?.DeepClone())).ToArray());
                if (node is JsonValue value)
                {
                    if (value.TryGetValue<string>(out var text) && Guid.TryParse(text, out _)) return JsonValue.Create(GuidText(text));
                    if (value.TryGetValue<long>(out long number))
                    {
                        if (key == "CharacterId" && number == source.Id) return JsonValue.Create(target);
                        if (key is "Uid" or "ItemUid" or "ClearAvatarSourceUid" && uids.TryGetValue(number, out long uid)) return JsonValue.Create(uid);
                    }
                }
                return node;
            }
            return Rewrite(root)!.ToJsonString();
        }
        string Quote(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";
        var ordered = CopyTables.OrderBy(table => table.Name switch
        {
            "character_quest_effect_receipts" or "character_quest_lifecycle_receipts" or "character_dungeon_growth_receipts" or
                "character_skill_points" or "character_skill_switch_inventory" or "character_fatigue" => 0,
            "character_dungeon_scene_clear_receipts" => 1,
            "character_quest_clear_receipts" => 2,
            "character_quest_completion_receipts" => 3,
            "character_quest_stage_witnesses" => 4,
            "character_quest_special_reward_claims" or "character_quest_stage_claims" or "character_skill_switch_inventory_items" => 5,
            _ => 3
        });
        foreach (var table in ordered)
        {
            string[] columns = table.Fields.Split(',');
            string filter = table.Owner + "=@source" + (columns.Contains("account") ? " AND account=@account" : "");
            if (table.Name == "character_quest_effect_receipts") filter += " AND operation_id IN(SELECT operation_id FROM character_quest_special_reward_claims WHERE character_id=@source)";
            const string completions = "SELECT * FROM character_quest_completion_receipts WHERE character_id=@source AND acceptance_id IN(SELECT source_acceptance_id FROM character_quest_stage_witnesses WHERE character_id=@source UNION SELECT trigger_acceptance_id FROM character_quest_stage_claims WHERE character_id=@source)";
            string clears = "SELECT * FROM character_quest_clear_receipts WHERE character_id=@source AND acceptance_id IN(SELECT clear_acceptance_id FROM (" + completions + ") AS copy_completions)";
            string scenes = "SELECT * FROM character_dungeon_scene_clear_receipts WHERE character_id=@source AND operation_id IN(SELECT scene_operation_id FROM (" + clears + ") AS copy_clears)";
            if (table.Name == "character_quest_completion_receipts") filter += " AND acceptance_id IN(SELECT acceptance_id FROM (" + completions + ") AS copy_completions)";
            if (table.Name == "character_quest_clear_receipts") filter += " AND acceptance_id IN(SELECT acceptance_id FROM (" + clears + ") AS copy_clears)";
            if (table.Name == "character_dungeon_scene_clear_receipts") filter += " AND operation_id IN(SELECT operation_id FROM (" + scenes + ") AS copy_scenes)";
            if (table.Name == "character_quest_lifecycle_receipts") filter += " AND operation_id IN(SELECT operation_id FROM (" + scenes + ") AS copy_scenes)";
            if (table.Name == "character_dungeon_growth_receipts") filter += " AND event_id IN(SELECT growth_event_id FROM (" + clears + ") AS copy_clears)";
            var rows = new List<object[]>();
            using (var query = db.CreateCommand())
            {
                query.Transaction = tx; query.CommandText = "SELECT " + string.Join(',', columns.Select(Quote)) + " FROM " + Quote(table.Name) + " WHERE " + filter;
                GuildBind(query, "@source", source.Id); GuildBind(query, "@account", account);
                using var reader = query.ExecuteReader();
                while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue).ToArray());
            }
            using var insert = db.CreateCommand(); insert.Transaction = tx;
            insert.CommandText = "INSERT INTO " + Quote(table.Name) + "(" + string.Join(',', columns.Select(Quote)) + ") VALUES(" + string.Join(',', Enumerable.Range(0, columns.Length).Select(i => "@p" + i)) + ")";
            for (int i = 0; i < columns.Length; i++) DirectoryBind(insert, "@p" + i, DBNull.Value);
            foreach (var row in rows)
            {
                if (table.Name == "character_skill_switch_inventory_items" && uids.GetValueOrDefault(Convert.ToInt64(row[Array.IndexOf(columns, "item_uid")], CultureInfo.InvariantCulture)) <= 0) continue;
                for (int i = 0; i < columns.Length; i++)
                {
                    string column = columns[i]; object value = row[i];
                    if (column == table.Owner) value = target;
                    else if (value is not DBNull)
                    {
                        if (table.Name == "character_skill_switch_inventory_items" && column == "item_uid") value = uids.GetValueOrDefault(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                        else if (column is "acceptance_id" or "source_acceptance_id" or "trigger_acceptance_id" or "operation_id" or "instance_id" or "first_event_id" or "first_instance_id" or "event_id" or "clear_acceptance_id" or "growth_event_id" or "scene_operation_id") value = GuidText(Text(value));
                        else if (table.Name == "character_quest_stage_witnesses" && column == "proof")
                        {
                            var witness = JsonSerializer.Deserialize<QuestStageWitness>(Text(value)) ?? throw new InvalidDataException("阶段见证缺失");
                            value = JsonSerializer.Serialize(witness with { SourceAcceptanceId = NewGuid(witness.SourceAcceptanceId) });
                        }
                        else if (table.Name == "character_pvp_training_skills" && column == "state_json")
                        {
                            var training = JsonSerializer.Deserialize<PvpTrainingSkills>(Text(value)) ?? throw new InvalidDataException("训练技能状态缺失");
                            value = JsonSerializer.Serialize(training with { AcceptanceId = NewGuid(training.AcceptanceId), CopyAcceptanceId = NewGuid(training.CopyAcceptanceId) });
                        }
                        else if (table.Name == "character_quest_effect_receipts" && column == "changed_items") value = "[]";
                        else if ((table.Name == "character_quest_completion_receipts" && column is "plan_snapshot" or "consumed" or "changed_items" or "rewards") ||
                            (table.Name == "character_quest_lifecycle_receipts" && column is "before_active" or "after_active" or "changed_items")) value = Snapshot(Text(value));
                        else if (table.Name == "character_adventure_credits" && column == "baseline_experience") value = row[Array.IndexOf(columns, "position_experience")];
                    }
                    insert.Parameters[i].Value = value is string text ? DirectoryText(db, text) : value;
                }
                insert.ExecuteNonQuery();
            }
        }
    }

    static bool HasUnsettledDeletionGift(DbConnection db, DbTransaction? tx, ushort id)
    {
        using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = "SELECT aggregate_json FROM marriage_records";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            using var document = JsonDocument.Parse(DirectoryName(reader, 0)); var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Wedding", out var wedding) || wedding.ValueKind != JsonValueKind.Object || !wedding.TryGetProperty("Gifts", out var gifts)) continue;
            IEnumerable<JsonElement> entries = gifts.ValueKind == JsonValueKind.Array ? gifts.EnumerateArray() :
                gifts.ValueKind == JsonValueKind.Object ? gifts.EnumerateObject().Select(pair => pair.Value) : [];
            foreach (var gift in entries)
                if (gift.ValueKind == JsonValueKind.Object && gift.TryGetProperty("CharacterId", out var character) &&
                    gift.TryGetProperty("Settled", out var settled) && DeletionJsonNumber(character, true) == id && DeletionJsonNumber(settled, false) == 0) return true;
        }
        return false;
    }

    static double? DeletionJsonNumber(JsonElement value, bool numericText) => value.ValueKind switch
    {
        JsonValueKind.Number => value.TryGetDouble(out double number) ? number : null,
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.String when numericText && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) => number,
        _ => null
    };
}
