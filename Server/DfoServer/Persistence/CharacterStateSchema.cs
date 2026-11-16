using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

internal static class CharacterStateSchema
{
    internal const int PhysicalRevision = 4;
    internal const string Scope = "character_state_only";
    // 逐表显式物理映射；不执行运行SQL翻译。char_id是原rowid别名。
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Ddl)[] Sources =
    [
        ("character_dungeon_state", "9ba48eaf6e108b8d5eeb3fb0fef6249e8c3446bfee2d9dfcc030862e3a0e460c", "character_id,account,next_object_key,last_attempt,capsule_experience,proficiency_level,proficiency_experience,recommended_dungeon_clears,practice_day,practice_used", 2, 0, """
            CREATE TABLE character_dungeon_state(
              character_id BIGINT NOT NULL PRIMARY KEY,account VARBINARY(192) NOT NULL,
              next_object_key BIGINT NOT NULL CHECK(next_object_key BETWEEN 1 AND 65536),last_attempt BIGINT NOT NULL CHECK(last_attempt>=0),
              capsule_experience BIGINT NOT NULL CHECK(capsule_experience BETWEEN 0 AND 4294967295),
              proficiency_level BIGINT NOT NULL CHECK(proficiency_level BETWEEN 0 AND 4294967295),proficiency_experience BIGINT NOT NULL CHECK(proficiency_experience>=0),
              recommended_dungeon_clears BIGINT NOT NULL DEFAULT 0 CHECK(recommended_dungeon_clears BETWEEN 0 AND 65535),
              practice_day BIGINT NOT NULL DEFAULT 0 CHECK(practice_day BETWEEN 0 AND 3652058),
              practice_used BIGINT NOT NULL DEFAULT 0 CHECK(practice_used BETWEEN 0 AND 3 AND (practice_day>0 OR practice_used=0)),FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_tutorial_state", "1e2d79288908c4162bc7c85e31a01da1507e366374daefc73c1aad84d7aa6a07", "character_id,account,dungeon_id,completed,reward_received", 2, 0, """
            CREATE TABLE character_tutorial_state(
              character_id BIGINT NOT NULL PRIMARY KEY,account VARBINARY(192) NOT NULL,dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              completed BIGINT NOT NULL CHECK(completed IN(0,1)),reward_received BIGINT NOT NULL CHECK(reward_received IN(0,1)),FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_fatigue", "1ae73acf7f1ea9e58d9abd5296264c027a899fb5001c6ea34b0407de7431d92f", "character_id,account,used,maximum,used_maximum,remaining,context_auxiliary,selection_auxiliary", 2, 0, """
            CREATE TABLE character_fatigue(
              character_id BIGINT NOT NULL PRIMARY KEY,account VARBINARY(192) NOT NULL,
              used BIGINT NOT NULL CHECK(used BETWEEN 0 AND maximum),maximum BIGINT NOT NULL CHECK(maximum BETWEEN 1 AND 65535),
              used_maximum BIGINT NOT NULL CHECK(used_maximum BETWEEN 0 AND 65535),remaining BIGINT NOT NULL CHECK(remaining BETWEEN 0 AND maximum),
              context_auxiliary BIGINT NOT NULL CHECK(context_auxiliary BETWEEN 0 AND 65535),selection_auxiliary BIGINT NOT NULL CHECK(selection_auxiliary BETWEEN 0 AND 65535),FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_fatigue_reset_days", "324642ba8c8c5642f6ba8f5c70e2e1da00ae259fa8fd61cc48b492099af8c7a3", "character_id,service_day", 1, 0, """
            CREATE TABLE character_fatigue_reset_days(
              character_id BIGINT NOT NULL PRIMARY KEY,service_day BIGINT NOT NULL CHECK(service_day BETWEEN 1 AND 3652058),
              FOREIGN KEY(character_id) REFERENCES character_fatigue(character_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_fatigue_battery", "bd8e8ec8b32f9ff7013d9b69cc47a5c779863521ba8a579d6abe77e50c5b49bd", "character_id,charging,buff", 1, 0, """
            CREATE TABLE character_fatigue_battery(
              character_id BIGINT NOT NULL PRIMARY KEY,charging BIGINT NOT NULL CHECK(charging BETWEEN 0 AND 32767),
              buff BIGINT NOT NULL CHECK(buff BETWEEN 0 AND 65535),FOREIGN KEY(character_id) REFERENCES character_fatigue(character_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_permanent_stats", "60ef2747bac5026ec1acdd24239a4f7500a928cd49024e58fca3795c51197816", "character_id,account,max_hp,max_mp,strength,vitality,intelligence,spirit,move_speed,all_element_resistance", 2, 0, """
            CREATE TABLE character_permanent_stats(
              character_id BIGINT NOT NULL PRIMARY KEY,account VARBINARY(192) NOT NULL,
              max_hp BIGINT NOT NULL CHECK(max_hp BETWEEN 0 AND 4294967295),max_mp BIGINT NOT NULL CHECK(max_mp BETWEEN 0 AND 4294967295),
              strength BIGINT NOT NULL CHECK(strength BETWEEN 0 AND 32767),vitality BIGINT NOT NULL CHECK(vitality BETWEEN 0 AND 32767),
              intelligence BIGINT NOT NULL CHECK(intelligence BETWEEN 0 AND 32767),spirit BIGINT NOT NULL CHECK(spirit BETWEEN 0 AND 32767),
              move_speed BIGINT NOT NULL CHECK(move_speed BETWEEN 0 AND 4294967295),all_element_resistance BIGINT NOT NULL CHECK(all_element_resistance BETWEEN 0 AND 32767),FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_expert_job", "4b67cb9c4880cd2a80da1739a7a3ad862ce5850465cc4ad83c5adab602097018", "character_id,account,job_type,expertness,learned_recipes", 2, 0, """
            CREATE TABLE character_expert_job(
              character_id BIGINT NOT NULL PRIMARY KEY,account VARBINARY(192) NOT NULL,
              job_type BIGINT NOT NULL CHECK(job_type BETWEEN 1 AND 4),expertness BIGINT NOT NULL DEFAULT 0 CHECK(expertness>=0),
              learned_recipes LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '[]'
              CHECK(JSON_VALID(learned_recipes) AND JSON_TYPE(learned_recipes)='ARRAY' AND JSON_LENGTH(learned_recipes)<=255),FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_expert_meta", "ef3117fa7f347dc922080e89afb0307fd6aa69e688411eafa88c82e3254f7c05", "character_id,account,giveup_state,machine_grade,machine_endurance", 2, 0, """
            CREATE TABLE character_expert_meta(
              character_id BIGINT NOT NULL PRIMARY KEY,account VARBINARY(192) NOT NULL,
              giveup_state BIGINT NOT NULL DEFAULT 0 CHECK(giveup_state BETWEEN 0 AND 3),machine_grade BIGINT NOT NULL DEFAULT 1 CHECK(machine_grade BETWEEN 0 AND 11),
              machine_endurance BIGINT NOT NULL DEFAULT 300 CHECK(machine_endurance>=0),FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_exp_bonus", "025e0a9a33626554d5cffa9c69e70c21ff1cc95cb56d3b1930f1edd454eee34c", "character_id,account,until_unix,permille", 2, 0, """
            CREATE TABLE character_exp_bonus(
              character_id BIGINT NOT NULL PRIMARY KEY,account VARBINARY(192) NOT NULL,
              until_unix BIGINT NOT NULL CHECK(until_unix>=0),permille BIGINT NOT NULL CHECK(permille BETWEEN 0 AND 10000),FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Tables => [.. CharacterProgressSchema.TablesFor(215), .. Sources.Select(s => s.Ddl)];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
