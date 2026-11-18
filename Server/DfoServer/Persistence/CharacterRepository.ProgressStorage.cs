using System.Data.Common;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    internal static void InsertInitialProgress(DbConnection db, DbTransaction transaction, ushort id,
        IReadOnlyList<int> completed, IReadOnlyList<CharacterSkill> skills, IReadOnlyList<ActiveMainQuest> active)
    {
        // 接取身份由调用方冻结；这里不生成新GUID、不提交、不重放已执行的初始化。
        using var command = db.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO character_completed_quests(character_id,quest_id) VALUES(@id,@quest)";
        DirectoryBind(command, "@id", id); DirectoryBind(command, "@quest", 0);
        foreach (int quest in completed) { command.Parameters["@quest"].Value = quest; command.ExecuteNonQuery(); }
        command.Parameters.Clear();
        command.CommandText = "INSERT INTO character_skills(character_id,skill_id,level) VALUES(@id,@skill,@level)";
        DirectoryBind(command, "@id", id); DirectoryBind(command, "@skill", 0); DirectoryBind(command, "@level", 0);
        foreach (var skill in skills)
        {
            command.Parameters["@skill"].Value = skill.Id; command.Parameters["@level"].Value = skill.Level; command.ExecuteNonQuery();
        }
        command.Parameters.Clear();
        command.CommandText = "INSERT INTO character_active_main_quests(character_id,slot,quest_id,condition_state,acceptance_id) VALUES(@id,@slot,@quest,@state,@acceptance)";
        DirectoryBind(command, "@id", id); DirectoryBind(command, "@slot", 0); DirectoryBind(command, "@quest", 0);
        DirectoryBind(command, "@state", 0); DirectoryBind(command, "@acceptance", "");
        foreach (var quest in active)
        {
            command.Parameters["@slot"].Value = quest.Slot; command.Parameters["@quest"].Value = quest.QuestId;
            command.Parameters["@state"].Value = quest.ConditionState; command.Parameters["@acceptance"].Value = quest.AcceptanceId.ToString("N");
            command.ExecuteNonQuery();
        }
    }

    internal static Character ReadQuestProgress(DbConnection db, Character character, DbTransaction? transaction,
        (int[] Completed, System.Collections.Immutable.ImmutableDictionary<int,int> Daily, System.Collections.Immutable.ImmutableDictionary<int,byte> Answers)? accountQuests = null)
    {
        using var query = db.CreateCommand();
        query.Transaction = transaction;
        DirectoryBind(query, "@id", character.Id);
        query.CommandText = "SELECT quest_id,daily_period,answer FROM character_completed_quests WHERE character_id=@id ORDER BY quest_id";
        var quests = new List<int>();
        var claims = System.Collections.Immutable.ImmutableDictionary.CreateBuilder<int,int>();
        var answers = System.Collections.Immutable.ImmutableDictionary.CreateBuilder<int,byte>();
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                quests.Add(reader.GetInt32(0));
                if (reader.GetInt32(1) != 0) claims.Add(reader.GetInt32(0), reader.GetInt32(1));
                if (!reader.IsDBNull(2)) answers.Add(reader.GetInt32(0), checked((byte)reader.GetInt32(2)));
            }
        }
        var accountProgress = accountQuests ?? ReadAccountQuests(db, character.Id, transaction);
        return character with
        {
            CompletedQuests = quests.ToArray(), QuestDailyClaims = claims.ToImmutable(), QuestAnswers = answers.ToImmutable(),
            AccountCompletedQuests = accountProgress.Completed, AccountQuestDailyClaims = accountProgress.Daily,
            AccountQuestAnswers = accountProgress.Answers
        };
    }

    internal static CharacterSkill[] ReadCharacterSkills(DbConnection db, ushort id, DbTransaction? transaction)
    {
        using var query = db.CreateCommand();
        query.Transaction = transaction;
        DirectoryBind(query, "@id", id);
        query.CommandText = "SELECT skill_id,level FROM character_skills WHERE character_id=@id ORDER BY skill_id";
        using var reader = query.ExecuteReader();
        var skills = new List<CharacterSkill>();
        while (reader.Read())
            skills.Add(new(checked((ushort)reader.GetInt32(0)), checked((byte)reader.GetInt32(1))));
        return skills.ToArray();
    }

    internal static ActiveMainQuest[] ReadActiveMainQuests(DbConnection db, ushort id, DbTransaction? transaction)
    {
        using var query = db.CreateCommand();
        query.Transaction = transaction;
        DirectoryBind(query, "@id", id);
        query.CommandText = "SELECT slot,quest_id,condition_state,acceptance_id FROM character_active_main_quests WHERE character_id=@id ORDER BY slot";
        using var reader = query.ExecuteReader();
        var active = new List<ActiveMainQuest>();
        while (reader.Read())
            active.Add(new(checked((byte)reader.GetInt32(0)), checked((ushort)reader.GetInt32(1)), checked((uint)reader.GetInt64(2)))
            {
                AcceptanceId = Guid.ParseExact(DirectoryName(reader, 3), "N")
            });
        return active.ToArray();
    }

    internal static (int[] Completed, System.Collections.Immutable.ImmutableDictionary<int,int> Daily, System.Collections.Immutable.ImmutableDictionary<int,byte> Answers) ReadAccountQuests(DbConnection db,
        ushort characterId, DbTransaction? transaction)
    {
        using var command = db.CreateCommand(); command.Transaction = transaction;
        DirectoryBind(command, "@id", characterId);
        command.CommandText = "SELECT q.quest_id,q.daily_period,q.answer FROM account_completed_quests q JOIN characters c ON c.account=q.account WHERE c.id=@id ORDER BY q.quest_id";
        using var reader = command.ExecuteReader();
        var completed = new List<int>(); var daily = System.Collections.Immutable.ImmutableDictionary.CreateBuilder<int,int>();
        var answers = System.Collections.Immutable.ImmutableDictionary.CreateBuilder<int,byte>();
        while (reader.Read())
        {
            int id = reader.GetInt32(0), period = reader.GetInt32(1);
            completed.Add(id); if (period != 0) daily.Add(id, period);
            if (!reader.IsDBNull(2)) answers.Add(id,checked((byte)reader.GetInt32(2)));
        }
        return (completed.ToArray(), daily.ToImmutable(),answers.ToImmutable());
    }
}
