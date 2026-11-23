using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

internal static class GameSchema219
{
    internal const int BusinessVersion = 219;
    internal const int PhysicalRevision = 13;
    internal const int BusinessTableCount = 269;
    internal const string DazzlementProgress = "character_dazzlement_tower_progress";

    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Ddl)[] Sources =
    [
        ("character_dungeon_best_clear_times", "007319248c6de2b8d1d5ea9cfad48ff5df057a825facaf8bcef004e8481e3fb5",
            "character_id,account,dungeon_id,difficulty,best_clear_time_ms,updated_instance_id,updated_is_new_record", 2, 1, """
            CREATE TABLE character_dungeon_best_clear_times(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              account VARBINARY(192) NOT NULL CHECK(OCTET_LENGTH(account)>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 1 AND 4294967295),
              difficulty BIGINT NOT NULL CHECK(difficulty BETWEEN 0 AND 255),
              best_clear_time_ms BIGINT NOT NULL CHECK(best_clear_time_ms BETWEEN 0 AND 4294967295),
              updated_instance_id VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL CHECK(updated_instance_id REGEXP BINARY '^[0-9a-f]{32}$'),
              updated_is_new_record BIGINT NOT NULL CHECK(updated_is_new_record IN(0,1)),
              PRIMARY KEY(character_id,dungeon_id,difficulty),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        (DazzlementProgress, "814945331889ddef877add4f1b6d76dbf288d5f10644bcb2138b8b084cafca06",
            "character_id,account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json", 1, 0, """
            CREATE TABLE character_dazzlement_tower_progress(
              character_id BIGINT NOT NULL PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              week BIGINT NOT NULL CHECK(week BETWEEN 10000101 AND 99991231),
              cleared_floors BIGINT NOT NULL CHECK(cleared_floors>=0),
              basic_reward_count BIGINT NOT NULL CHECK(basic_reward_count>=0),
              basic_reward_claimed BIGINT NOT NULL CHECK(basic_reward_claimed IN(0,1)),
              slots_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              stash_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              FOREIGN KEY(character_id) REFERENCES characters(id)
            ) ENGINE=InnoDB
            """),
        ("character_dazzlement_tower_clears", "4cc1bd4fa90a7a76fc4831e40a3c6c3548cfa730ce0a057397b2a64018e43a8e",
            "character_id,instance_id,account,event_id,task_attempt,week,game_day,floor,dungeon_id,basic_reward_count,unlocked_slot,drops_json", 1, 1, """
            CREATE TABLE character_dazzlement_tower_clears(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              task_attempt BIGINT NOT NULL,
              week BIGINT NOT NULL CHECK(week BETWEEN 10000101 AND 99991231),
              game_day BIGINT NOT NULL CHECK(game_day>=0),
              floor BIGINT NOT NULL CHECK(floor>=1),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              basic_reward_count BIGINT NOT NULL CHECK(basic_reward_count>=0),
              unlocked_slot BIGINT NOT NULL CHECK(unlocked_slot BETWEEN 0 AND 3),
              drops_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id) REFERENCES characters(id)
            ) ENGINE=InnoDB
            """),
        ("account_epic_collection", "ebcc53a67b1cd9980384443401e11c2d5914ea46bcc7cfb727f13696be2220a5",
            "account,item_id,acquired_at", 0, 1, """
            CREATE TABLE account_epic_collection(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              item_id BIGINT NOT NULL CHECK(item_id>0),
              acquired_at LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT (DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m-%d %H:%i:%s')),
              PRIMARY KEY(account,item_id)
            ) ENGINE=InnoDB
            """),
        ("retired_accounts", "00d0064a3e6922799a63ddd13997dc20536b13fa4ffdaa0fa6c9af778af474ba",
            "account_id", 1, 1, """
            CREATE TABLE retired_accounts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account_id VARBINARY(192) NOT NULL PRIMARY KEY,
              FOREIGN KEY(account_id) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """)
    ];

    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        RemainingGameSchema.MappingSha256 + "\n" + string.Join("\n", Sources.Select(row => row.Ddl)))));
}
