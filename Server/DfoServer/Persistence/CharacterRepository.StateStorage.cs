using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Tutorials;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 钱包资格与业务日期由原外层在同连接确定；此参与者不另读钱包、不提交。
    internal static void InsertFatigueState(DbConnection db, DbTransaction tx, string account, ushort id, ushort maximum, int day)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO character_fatigue(character_id,account,used,maximum,used_maximum,remaining,context_auxiliary,selection_auxiliary) VALUES(@id,@account,0,@maximum,0,@maximum,0,0)";
        DirectoryBind(command, "@id", id); DirectoryBind(command, "@account", DirectoryText(db, account)); DirectoryBind(command, "@maximum", maximum);
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO character_fatigue_reset_days(character_id,service_day) VALUES(@id,@day)";
        DirectoryBind(command, "@day", day); command.ExecuteNonQuery();
    }

    internal static CharacterDungeonState? ReadDungeonState(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT s.account,s.next_object_key,s.last_attempt,s.capsule_experience,s.proficiency_level,
              s.proficiency_experience,c.account,s.practice_day,s.practice_used FROM character_dungeon_state s
            JOIN characters c ON c.id=s.character_id WHERE s.character_id=@id
            """;
        DirectoryBind(command, "@id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (DirectoryName(reader, 0) != DirectoryName(reader, 6))
            throw new InvalidDataException("副本owner账号归属损坏");
        var state = new CharacterDungeonState(checked((uint)reader.GetInt64(1)), reader.GetInt64(2),
            checked((uint)reader.GetInt64(3)), checked((uint)reader.GetInt64(4)), checked((ulong)reader.GetInt64(5)))
        { PracticeDay = reader.GetInt32(7), PracticeUsed = checked((byte)reader.GetInt32(8)) };
        state.Validate();
        return state;
    }

    internal static void CreateDungeonState(DbConnection db, DbTransaction tx, string account, ushort id, CharacterDungeonState? state)
    {
        if (state is null) return;
        state.Validate();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO character_dungeon_state(character_id,account,next_object_key,last_attempt,
              capsule_experience,proficiency_level,proficiency_experience,practice_day,practice_used)
            VALUES(@id,@account,@key,@attempt,@capsule,@level,@experience,@practiceDay,@practiceUsed)
            """;
        DirectoryBind(command, "@id", id);
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@key", state.NextObjectKey);
        DirectoryBind(command, "@attempt", state.LastAttempt);
        DirectoryBind(command, "@capsule", state.GrowthCapsuleExperience);
        DirectoryBind(command, "@level", state.ProficiencyLevel);
        DirectoryBind(command, "@experience", checked((long)state.ProficiencyExperience));
        DirectoryBind(command, "@practiceDay", state.PracticeDay);
        DirectoryBind(command, "@practiceUsed", state.PracticeUsed);
        command.ExecuteNonQuery();
    }

    // 熟练度仍使用原冻结旧值复验；0行是当前请求冲突，不重放整业务。
    internal static void WriteProficiency(DbConnection db, DbTransaction tx, string account, ushort id,
        ProficiencyProgress before, ProficiencyProgress after)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", id);
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@level", after.Level);
        DirectoryBind(command, "@experience", checked((long)after.Experience));
        DirectoryBind(command, "@oldLevel", before.Level);
        DirectoryBind(command, "@oldExperience", checked((long)before.Experience));
        command.CommandText = """
            UPDATE character_dungeon_state SET proficiency_level=@level,proficiency_experience=@experience
            WHERE character_id=@id AND account=@account AND proficiency_level=@oldLevel AND proficiency_experience=@oldExperience
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("熟练度状态已变化");
    }

    internal static CharacterTutorialState? ReadTutorial(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT dungeon_id,completed,reward_received FROM character_tutorial_state WHERE character_id=@id";
        DirectoryBind(query, "@id", id);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        var state = new CharacterTutorialState(checked((uint)reader.GetInt64(0)), reader.GetInt32(1) != 0, reader.GetInt32(2) != 0);
        state.Validate();
        return state;
    }

    internal static void CreateTutorial(DbConnection db, DbTransaction tx, string account, ushort id, CharacterTutorialState? state)
    {
        if (state is null) return;
        state.Validate();
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO character_tutorial_state(character_id,account,dungeon_id,completed,reward_received) VALUES(@id,@account,@dungeon,@completed,@reward)";
        DirectoryBind(command, "@id", id); DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@dungeon", state.DungeonId); DirectoryBind(command, "@completed", state.Completed);
        DirectoryBind(command, "@reward", state.RewardReceived); command.ExecuteNonQuery();
    }

    internal static CharacterFatigueState? ReadFatigue(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT f.used,f.maximum,f.used_maximum,f.remaining,f.context_auxiliary,f.selection_auxiliary,f.account,c.account,
              COALESCE(d.service_day,0),COALESCE(b.charging,0),COALESCE(b.buff,0)
            FROM character_fatigue f JOIN characters c ON c.id=f.character_id
              LEFT JOIN character_fatigue_reset_days d ON d.character_id=f.character_id
              LEFT JOIN character_fatigue_battery b ON b.character_id=f.character_id WHERE f.character_id=@id
            """;
        DirectoryBind(command, "@id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        if (DirectoryName(reader, 6) != DirectoryName(reader, 7))
            throw new InvalidDataException("疲劳owner账号归属损坏");
        var state = new CharacterFatigueState(checked((ushort)reader.GetInt32(0)), checked((ushort)reader.GetInt32(1)),
            checked((ushort)reader.GetInt32(2)), checked((ushort)reader.GetInt32(3)), checked((ushort)reader.GetInt32(4)),
            checked((ushort)reader.GetInt32(5))) { ResetDay = reader.GetInt32(8),
                BatteryCharging = checked((ushort)reader.GetInt32(9)), BatteryBuff = checked((ushort)reader.GetInt32(10)) };
        state.Validate();
        return state;
    }

    internal static PermanentStatBonuses ReadPermanentStats(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT max_hp,max_mp,strength,vitality,intelligence,spirit,move_speed,all_element_resistance FROM character_permanent_stats WHERE character_id=@id";
        DirectoryBind(query, "@id", id);
        using var row = query.ExecuteReader();
        if (!row.Read()) return PermanentStatBonuses.Empty;
        var value = new PermanentStatBonuses(checked((uint)row.GetInt64(0)), checked((uint)row.GetInt64(1)),
            row.GetInt32(2), row.GetInt32(3), row.GetInt32(4), row.GetInt32(5), checked((uint)row.GetInt64(6)), row.GetInt32(7));
        value.Validate();
        return value;
    }

    internal static (byte Type, int Experience, ImmutableHashSet<int> Recipes) ReadExpertJob(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT job_type,expertness,learned_recipes FROM character_expert_job WHERE character_id=@id";
        DirectoryBind(query, "@id", id);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return (0, 0, ImmutableHashSet<int>.Empty);
        int type = reader.GetInt32(0), experience = reader.GetInt32(1);
        if (type is < 1 or > 4 || experience < 0) throw new InvalidDataException("副职业类型超出已确认范围");
        int[] recipes = JsonSerializer.Deserialize<int[]>(DirectoryName(reader, 2)) ?? throw new InvalidDataException("副职业配方为空值");
        if (recipes.Length > byte.MaxValue || recipes.Any(id => id <= 0) || recipes.Distinct().Count() != recipes.Length)
            throw new InvalidDataException("副职业已学设计图集合非法");
        return ((byte)type, experience, recipes.ToImmutableHashSet());
    }

    internal static (int GiveUpState, int Grade, int Endurance) ReadExpertMeta(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT giveup_state,machine_grade,machine_endurance FROM character_expert_meta WHERE character_id=@id";
        DirectoryBind(query, "@id", id);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return (0, 1, 300);
        int giveUp = reader.GetInt32(0), grade = reader.GetInt32(1), endurance = reader.GetInt32(2);
        if (giveUp is < 0 or > 3 || grade is < 0 or > 11 || endurance < 0)
            throw new InvalidDataException("副职业元数据超出已确认范围");
        return (giveUp, grade, endurance);
    }

    internal static (long Until, int Permille) ReadExpBonus(DbConnection db, ushort id, DbTransaction? tx)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT until_unix,permille FROM character_exp_bonus WHERE character_id=@id";
        DirectoryBind(query, "@id", id);
        using var reader = query.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetInt32(1)) : (0, 0);
    }
}
