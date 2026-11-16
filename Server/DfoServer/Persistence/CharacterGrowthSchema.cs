using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

// 建角/保存/完整库存事务闭包；其余玩法与运行装配仍须迁移。
internal static class CharacterGrowthSchema
{
    internal const int PhysicalRevision = 9;
    internal const string Scope = "character_growth_quests";
    internal const string SourceObjectsSha256 = "8db5e5737fdda3c7306518026e8f14a7012e1223fe7d5d7a1ddc7eb2dbbcb409";
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Alias, string Ddl)[] Sources =
    [
        ("account_adventures","9c1e88481e976f57194bcf72dd6545233c9b08b2f0350051b9f9a30437e01173","account,revision,name,created_date,level,experience,remainder,capsule_experience,brave_experience,points,month,name_initialized,capsule_week,login_streak_days,last_login_day,opening_experience,excluded_experience",1,2,"", """
            CREATE TABLE account_adventures(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              revision BIGINT NOT NULL CHECK(revision>=0),
              name LONGBLOB NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(CONVERT(name USING utf8mb4),CHAR(0),1))>0),
              created_date BIGINT NOT NULL CHECK(created_date BETWEEN 19000101 AND 99991231),
              level BIGINT NOT NULL CHECK(level BETWEEN 1 AND 255),
              experience BIGINT NOT NULL CHECK(experience>=0),
              remainder LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              capsule_experience BIGINT NOT NULL CHECK(capsule_experience>=0),
              brave_experience BIGINT NOT NULL CHECK(brave_experience>=0),
              points LONGBLOB NOT NULL CHECK(OCTET_LENGTH(points)=20),
              month BIGINT NOT NULL CHECK(month BETWEEN 190001 AND 999912),
              name_initialized BIGINT NOT NULL DEFAULT 1 CHECK(name_initialized IN (0,1)),
              capsule_week BIGINT NOT NULL DEFAULT 0 CHECK(capsule_week>=0),
              login_streak_days BIGINT NOT NULL DEFAULT 0 CHECK(login_streak_days>=0),
              last_login_day BIGINT NOT NULL DEFAULT 0 CHECK(last_login_day>=0),
              opening_experience LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '0' CHECK(1=1),
              excluded_experience LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '0' CHECK(1=1),
              FOREIGN KEY(account) REFERENCES accounts(account_id),
              __r95_name_key LONGBLOB GENERATED ALWAYS AS (CONCAT(UNHEX(LPAD(HEX(OCTET_LENGTH(name)),16,'0')),REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(IF(LOCATE(0x00,name)=0,name,LEFT(name,LOCATE(0x00,name)-1)),0x41,0x61),0x42,0x62),0x43,0x63),0x44,0x64),0x45,0x65),0x46,0x66),0x47,0x67),0x48,0x68),0x49,0x69),0x4A,0x6A),0x4B,0x6B),0x4C,0x6C),0x4D,0x6D),0x4E,0x6E),0x4F,0x6F),0x50,0x70),0x51,0x71),0x52,0x72),0x53,0x73),0x54,0x74),0x55,0x75),0x56,0x76),0x57,0x77),0x58,0x78),0x59,0x79),0x5A,0x7A))) PERSISTENT
            ) ENGINE=InnoDB
            """),
        ("account_daily_attendance_claims","44dd9fc25567df6ce4f10bbcf147292ba69c1212c784147d3231ebb3d2b6830b","account,kind,reward_index,day,recipient_id,mail_id,item_id,item_count,claimed_at",0,1,"", """
            CREATE TABLE account_daily_attendance_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              kind BIGINT NOT NULL CHECK(kind IN(0,1)),
              reward_index BIGINT NOT NULL CHECK((kind=0 AND reward_index BETWEEN 0 AND 27) OR (kind=1 AND reward_index BETWEEN 0 AND 2)),
              day BIGINT NOT NULL CHECK(day BETWEEN 10101 AND 99991231),
              recipient_id BIGINT NOT NULL CHECK(recipient_id BETWEEN 1 AND 65535),
              mail_id BIGINT NOT NULL CHECK(mail_id>0),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              item_count BIGINT NOT NULL CHECK(item_count>0),
              claimed_at BIGINT NOT NULL CHECK(claimed_at>=0),
              PRIMARY KEY(account,kind,reward_index)
            ) ENGINE=InnoDB
            """),
        ("account_daily_attendance_days","05fb43732f2fc14601a7e2ae98fa3e65d9cbb2be9ec76e93702d0c18b7deca7a","account,day,clears",0,1,"", """
            CREATE TABLE account_daily_attendance_days(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day BETWEEN 10101 AND 99991231),
              clears BIGINT NOT NULL CHECK(clears BETWEEN 0 AND 2),
              PRIMARY KEY(account,day)
            ) ENGINE=InnoDB
            """),
        ("account_dazzlement_tower_bindings","ba9e81b64539744aee62bef74d58bbe56aaadd59d44b741a21559f399886644a","account,slot,week,character_id,last_entry_day",1,2,"", """
            CREATE TABLE account_dazzlement_tower_bindings(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              slot BIGINT NOT NULL CHECK(slot BETWEEN 1 AND 5),
              week BIGINT NOT NULL CHECK(week BETWEEN 10000101 AND 99991231),
              character_id BIGINT UNIQUE,
              last_entry_day BIGINT NOT NULL CHECK(last_entry_day>=0),
              PRIMARY KEY(account,slot),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE SET NULL
            ) ENGINE=InnoDB
            """),
        ("account_endless_adventure_days","9b4fb45f449429c0ec28a2e359769b39c5eb4e738a6d23b593908f1c4811c848","account,day,earned",0,1,"", """
            CREATE TABLE account_endless_adventure_days(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day BETWEEN 0 AND 3652058),
              earned BIGINT NOT NULL CHECK(earned BETWEEN 0 AND 200),
              PRIMARY KEY(account,day)
            ) ENGINE=InnoDB
            """),
        ("account_grief_tower","5fd082e4b7757349f0fbb20925685b8c75b73d32171d56e31afdaffefb5f8061","account,game_day,used",0,1,"", """
            CREATE TABLE account_grief_tower(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              game_day BIGINT NOT NULL CHECK(game_day>0),
              used BIGINT NOT NULL CHECK(used>=0)
            ) ENGINE=InnoDB
            """),
        ("account_monster_mock_battle","231ad8546fe5662a0cee81ecd66a6067f063d33a80285115a8269caa438473ae","account,revision,display_name,lineup_stars,state",0,3,"", """
            CREATE TABLE account_monster_mock_battle(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              revision BIGINT NOT NULL CHECK(revision>0),
              display_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              lineup_stars BIGINT NOT NULL CHECK(lineup_stars BETWEEN 0 AND 25),
              state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state) AND JSON_TYPE(state)='OBJECT')
            ) ENGINE=InnoDB
            """),
        ("account_monster_mock_battle_runs","8d73e9b4e0fcc5ff27b2df03ee34c1f702c4e741598c610f3b5a1acf7c996e44","run_id,account,character_id,world_id,opened_at,paid_revision,state",0,2,"", """
            CREATE TABLE account_monster_mock_battle_runs(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              run_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(run_id,CHAR(0),1))=32),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              world_id BIGINT NOT NULL CHECK(world_id>=0),
              opened_at BIGINT NOT NULL CHECK(opened_at>=0),
              paid_revision BIGINT NOT NULL CHECK(paid_revision>0),
              state BIGINT NOT NULL CHECK(state BETWEEN 0 AND 2),
              __r95_active_account VARBINARY(192) GENERATED ALWAYS AS (CASE WHEN state=0 THEN account ELSE NULL END) PERSISTENT
            ) ENGINE=InnoDB
            """),
        ("account_returning_mission_progress","04f9ed9913aa1bbba71fcac0d381a668e5b020da2d36c3e5cc1ab02de18449fe","account,period_until,mission_id,progress",0,1,"", """
            CREATE TABLE account_returning_mission_progress(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              period_until BIGINT NOT NULL CHECK(period_until BETWEEN 1 AND 4294967295),
              mission_id BIGINT NOT NULL CHECK(mission_id BETWEEN 1 AND 100),
              progress BIGINT NOT NULL CHECK(progress BETWEEN 0 AND 4294967295),
              PRIMARY KEY(account,period_until,mission_id)
            ) ENGINE=InnoDB
            """),
        ("account_weekly_attendance","1e2473dc96ac6a7665af816d4631af735fb3277d9164156a13f15d1264a34d6c","account,season_start,state",0,1,"", """
            CREATE TABLE account_weekly_attendance(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_start BIGINT NOT NULL CHECK(season_start>=0),
              state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state) AND JSON_TYPE(state)='OBJECT'),
              PRIMARY KEY(account,season_start)
            ) ENGINE=InnoDB
            """),
        ("character_anton_normal_progress","3a91c2b405390e908ea706ff675855468bc3d1934594f42215c6c389b9af9a83","character_id,account,day,branch,progress",2,0,"character_id", """
            CREATE TABLE character_anton_normal_progress(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day BETWEEN 10000101 AND 99991231),
              branch BIGINT NOT NULL CHECK(branch BETWEEN 1 AND 4),
              progress BIGINT NOT NULL CHECK(progress BETWEEN 0 AND 6),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_growth_receipts","94bd303d1bca0dc4d88864af3ea1859956f2d1f155a6d20d58f34d4a7a6302f9","character_id,account,event_id,instance_id,quest_id,task_attempt,epoch,map_id,monster_key,combat_sequence,generation,amount,rule_id,resource_source,monster_id,monster_level,before_level,after_level,before_experience,after_experience,revision,proficiency_gain",2,3,"", """
            CREATE TABLE character_dungeon_growth_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id>=0),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              map_id BIGINT NOT NULL,
              monster_key BIGINT NOT NULL CHECK(monster_key BETWEEN 0 AND 65535),
              combat_sequence BIGINT NOT NULL CHECK(combat_sequence>0),
              generation BIGINT NOT NULL CHECK(generation>0),
              amount BIGINT NOT NULL CHECK(amount>=0),
              rule_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              resource_source LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              monster_id BIGINT NOT NULL,
              monster_level BIGINT NOT NULL CHECK(monster_level BETWEEN 1 AND 255),
              before_level BIGINT NOT NULL CHECK(before_level BETWEEN 1 AND 95),
              after_level BIGINT NOT NULL CHECK(after_level BETWEEN before_level AND 95),
              before_experience BIGINT NOT NULL CHECK(before_experience>=0),
              after_experience BIGINT NOT NULL CHECK(after_experience>=before_experience AND after_experience<=before_experience+amount),
              revision BIGINT NOT NULL CHECK(revision>0),
              proficiency_gain BIGINT NOT NULL DEFAULT 0 CHECK(proficiency_gain BETWEEN 0 AND 4294967295),
              PRIMARY KEY(character_id,event_id),
              UNIQUE(character_id,instance_id,monster_key),
              UNIQUE(character_id,instance_id,combat_sequence),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_ekern_cycle","e0c08e5e03c8fc163f905961adf2d24096d0dc16c4153e80ff4a8e31ffffcda9","character_id,account,service_day,normal_clears,trial_clears",2,0,"", """
            CREATE TABLE character_ekern_cycle(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              service_day BIGINT NOT NULL CHECK(service_day>=0),
              normal_clears BIGINT NOT NULL CHECK(normal_clears BETWEEN 0 AND 3),
              trial_clears BIGINT NOT NULL CHECK(trial_clears BETWEEN 0 AND 1),
              PRIMARY KEY(character_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_fiendwar_title_facts","5e0e6e5e3916a5539e7aef69e385906aaea28ac6cf91f65c7ec406da416e9e2c","character_id,account,quest_id,total,applied",2,1,"", """
            CREATE TABLE character_fiendwar_title_facts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 7003 AND 7008),
              total BIGINT NOT NULL CHECK(total BETWEEN 1 AND 65535),
              applied BIGINT NOT NULL DEFAULT 0 CHECK(applied>=0 AND applied<=total),
              PRIMARY KEY(character_id,quest_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_grief_tower","7f2262454e733ef357b28494dd7bf548289b637fb9eeb2f2322f8248c3f7bce6","character_id,account,game_day,cleared,layer,instance_id,task_attempt",2,0,"character_id", """
            CREATE TABLE character_grief_tower(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              game_day BIGINT NOT NULL CHECK(game_day>0),
              cleared BIGINT NOT NULL CHECK(cleared IN(0,1)),
              layer BIGINT NOT NULL CHECK(layer BETWEEN 1 AND 101),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_grief_tower_entries","27c277cca43c45317e51ecb8356c1b5dc13433282e052f994721313ea114a207","character_id,account,instance_id,task_attempt,game_day,layer,dungeon_id,invitation,account_used,account_limit,revision",2,2,"", """
            CREATE TABLE character_grief_tower_entries(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              game_day BIGINT NOT NULL CHECK(game_day>0),
              layer BIGINT NOT NULL CHECK(layer BETWEEN 1 AND 100),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              invitation BIGINT NOT NULL CHECK(invitation IN(0,1)),
              account_used BIGINT NOT NULL CHECK(account_used>=0),
              account_limit BIGINT NOT NULL CHECK(account_limit>0),
              revision BIGINT NOT NULL CHECK(revision>0),
              PRIMARY KEY(character_id,instance_id),
              UNIQUE(character_id,task_attempt),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_luke_normal_drop_claims","5f77342a7a207303eac5414ec07b22acf0ee84ce658b31ca06c36e9bf2d90dc2","character_id,account,day,source_monster_id,first_event_id,first_instance_id",2,2,"", """
            CREATE TABLE character_luke_normal_drop_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day BETWEEN 10000101 AND 99991231),
              source_monster_id BIGINT NOT NULL CHECK(source_monster_id>0),
              first_event_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(first_event_id,CHAR(0),1))=32),
              first_instance_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(first_instance_id,CHAR(0),1))=32),
              PRIMARY KEY(character_id,day,source_monster_id),
              UNIQUE(character_id,first_event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_luke_normal_progress","4bebe58cc0acb0b07c268e4e02808811dd36dfc7c4f4abf94cef599d7beddd93","character_id,account,day,progress",2,0,"character_id", """
            CREATE TABLE character_luke_normal_progress(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day BETWEEN 10000101 AND 99991231),
              progress BIGINT NOT NULL CHECK(progress BETWEEN 0 AND 6),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_prey_normal_progress","b7231ed0049c53c7237f41fd1c63e826921d07b8bf33b21fb2f2c54e49d2db88","character_id,account,day,branch,progress",2,0,"character_id", """
            CREATE TABLE character_prey_normal_progress(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day BETWEEN 10000101 AND 99991231),
              branch BIGINT NOT NULL CHECK(branch BETWEEN 1 AND 6),
              progress BIGINT NOT NULL CHECK(progress BETWEEN 0 AND 5),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_pvp_ratings","265621891dca1ce0562d86e6df07681add0cf903938c32db6397d0a124b414bb","character_id,account,revision,state_json",2,0,"character_id", """
            CREATE TABLE character_pvp_ratings(
              character_id BIGINT NOT NULL NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              revision BIGINT NOT NULL CHECK(revision>0),
              state_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state_json) AND JSON_TYPE(state_json)='OBJECT'),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_quest_daily_clear","d39c81d4267393abc9235b4565a9d7721084115378aa2e4eceb42e7f6f1a370d","character_id,account,quest_id,day,event_id,revision",2,1,"", """
            CREATE TABLE character_quest_daily_clear(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id IN(13200,8683)),
              day BIGINT NOT NULL CHECK(day BETWEEN 19000101 AND 99991231),
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(event_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              revision BIGINT NOT NULL CHECK(revision>0),
              PRIMARY KEY(character_id,quest_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_quest_effect_receipts","c9d627c2bdba2a4b515f6448a9762e7e4857f29ef8b1663b29b3f399d69349d0","character_id,operation_id,before_revision,revision,claimed_quests,changed_items",1,1,"", """
            CREATE TABLE character_quest_effect_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              operation_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(operation_id,CHAR(0),1))=32),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              claimed_quests LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(claimed_quests) AND JSON_TYPE(claimed_quests)='ARRAY'),
              changed_items LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(changed_items) AND JSON_TYPE(changed_items)='ARRAY'),
              PRIMARY KEY(character_id,operation_id),
              FOREIGN KEY(character_id) REFERENCES characters(id)
            ) ENGINE=InnoDB
            """),
        ("character_quest_lifecycle_receipts","08672b6e2daf62b0e721dc482bff880e0358b62dd1103d043cc4c4f2ba6f5dad","character_id,account,operation_id,action,quest_id,acceptance_id,before_revision,revision,before_active,after_active,changed_items,scene_event,before_completed,after_completed",2,1,"", """
            CREATE TABLE character_quest_lifecycle_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              operation_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(operation_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(operation_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND operation_id<>'00000000000000000000000000000000'),
              action LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(action IN ('Accept','Giveup','Condition')),
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 0 AND 29999 AND (quest_id<>0 OR (action='Condition' AND scene_event IS NOT NULL AND before_active=after_active AND changed_items='[]'))),
              acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(acceptance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(acceptance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND ((quest_id=0 AND acceptance_id='00000000000000000000000000000000') OR (quest_id<>0 AND acceptance_id<>'00000000000000000000000000000000'))),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              before_active LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(before_active) AND JSON_TYPE(before_active)='ARRAY'),
              after_active LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(after_active) AND JSON_TYPE(after_active)='ARRAY'),
              changed_items LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(changed_items) AND JSON_TYPE(changed_items)='ARRAY'),
              scene_event LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(scene_event IS NULL OR json_valid(scene_event)),
              before_completed LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(before_completed IS NULL OR (json_valid(before_completed) AND JSON_TYPE(before_completed)='ARRAY')),
              after_completed LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(after_completed IS NULL OR (json_valid(after_completed) AND JSON_TYPE(after_completed)='ARRAY')),
              PRIMARY KEY(character_id,operation_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_quest_skip_receipts","d412e541f23250f531bfb857b7ef5a2bad13e391e2b95af68b30400edb4557d8","character_id,account,acceptance_id,parent_key,question_quest,before_revision,revision,plan_snapshot,operation_id,operation_kind",2,2,"", """
            CREATE TABLE character_quest_skip_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(CHAR_LENGTH(SUBSTRING_INDEX(acceptance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(acceptance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND acceptance_id<>'00000000000000000000000000000000'),
              parent_key BIGINT CHECK(parent_key BETWEEN 0 AND 2147483647),
              question_quest BIGINT CHECK(question_quest BETWEEN 1 AND 29999),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              plan_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_snapshot) AND JSON_TYPE(plan_snapshot)='OBJECT'),
              operation_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(operation_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(operation_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND operation_id<>'00000000000000000000000000000000'),
              operation_kind LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(operation_kind IN('QuickClear','Manual','Ticket')),
              CHECK((operation_kind='QuickClear' AND acceptance_id IS NOT NULL AND operation_id=acceptance_id AND parent_key IS NOT NULL AND question_quest IS NOT NULL) OR (operation_kind IN('Manual','Ticket') AND acceptance_id IS NULL AND parent_key IS NULL AND question_quest IS NULL)),
              PRIMARY KEY(character_id,operation_id),
              UNIQUE(character_id,acceptance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("guild_benefits","b2f4bcf17ba0d91af046c47e8c97c415becdfd47f5330358dbea36db9ba659f2","guild_id,type,value,expires_unix",1,1,"", """
            CREATE TABLE guild_benefits(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              type BIGINT NOT NULL CHECK(type IN (1,3,5,7)),
              value BIGINT NOT NULL CHECK(value BETWEEN 0 AND 4294967295),
              expires_unix BIGINT NOT NULL CHECK(expires_unix BETWEEN 0 AND 2147483647),
              PRIMARY KEY(guild_id,type),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_contribution_events","72fca564b041b0534fe0076a76b084463b808bc33ea811be9788cd3db3c89dc0","event_id,character_id,guild_id,joined_at_unix,source,business_day_unix,week_start_unix,points,created_at_unix",2,4,"", """
            CREATE TABLE guild_contribution_events(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY,
              character_id BIGINT NOT NULL,
              guild_id BIGINT,
              joined_at_unix BIGINT NOT NULL CHECK(joined_at_unix>=0),
              source BIGINT NOT NULL CHECK(source BETWEEN 1 AND 7),
              business_day_unix BIGINT NOT NULL,
              week_start_unix BIGINT NOT NULL,
              points BIGINT NOT NULL CHECK(points>=0),
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix>0),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE,
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE SET NULL,
              __r95_daily_source BIGINT GENERATED ALWAYS AS (CASE WHEN source IN(1,2) THEN source ELSE NULL END) PERSISTENT
            ) ENGINE=InnoDB
            """),
        ("guild_dungeon_clear_receipts","6c44b366aa780f17450453878402d2b2b0512eb297defb024ffba9205a12bf4d","guild_id,instance_id,dungeon_id,character_id,joined_at_unix,committed_at_unix",1,1,"", """
            CREATE TABLE guild_dungeon_clear_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(instance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 1 AND 4294967295),
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              joined_at_unix BIGINT NOT NULL CHECK(joined_at_unix>=0),
              committed_at_unix BIGINT NOT NULL CHECK(committed_at_unix>0),
              PRIMARY KEY(guild_id,instance_id),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_dungeon_progress","6d4d0ba1aa4b102b4200e6fc5d52f41d9d455498d9fcceb224c8626c665868cc","guild_id,dungeon_id,clear_count,last_clear_unix",1,1,"", """
            CREATE TABLE guild_dungeon_progress(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 1 AND 4294967295),
              clear_count BIGINT NOT NULL CHECK(clear_count BETWEEN 0 AND 4294967295),
              last_clear_unix BIGINT NOT NULL CHECK(last_clear_unix>0),
              PRIMARY KEY(guild_id,dungeon_id),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_dungeon_reward_receipts","3b1054bfa0f646c2642fd8cbcf9bdcdf6f6f86c6ffc2748b1df9f18b6e0098fd","character_id,account,guild_id,instance_id,event_id,dungeon_id,reward_json,mail_id",0,2,"", """
            CREATE TABLE guild_dungeon_reward_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              account VARBINARY(192) NOT NULL,
              guild_id BIGINT NOT NULL CHECK(guild_id>0),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json) AND JSON_TYPE(reward_json)='OBJECT'),
              mail_id BIGINT NOT NULL CHECK(mail_id>=0),
              PRIMARY KEY(character_id,instance_id)
            ) ENGINE=InnoDB
            """),
        ("guild_economy_events","0d8d58192681f41f678785402153bd427c7af848c952af9c537707e472129a53","event_id,character_id,guild_id,amount",0,1,"", """
            CREATE TABLE guild_economy_events(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              amount BIGINT NOT NULL CHECK(amount BETWEEN 0 AND 2147483647)
            ) ENGINE=InnoDB
            """),
        ("guild_experience_receipts","cef78d93237bb1adb9d6b41694a5f84ea322451dc29e7de8f9c0e525b44d966a","character_id,event_id,bonuses",0,1,"", """
            CREATE TABLE guild_experience_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              bonuses LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              PRIMARY KEY(character_id,event_id)
            ) ENGINE=InnoDB
            """),
        ("guild_mileage_history","c63fe8b01a153b1d623f8d0e7eaebb087706613ddae6b797a446a82c8bfe7874","id,guild_id,character_id,character_name,kind,content_id,amount,created_at_unix",1,1,"id", """
            CREATE TABLE guild_mileage_history(
              id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              guild_id BIGINT NOT NULL,
              character_id BIGINT NOT NULL,
              character_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              kind BIGINT NOT NULL CHECK(kind IN (3,5,8)),
              content_id BIGINT NOT NULL,
              amount BIGINT NOT NULL CHECK(amount BETWEEN 1 AND 2147483647),
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix BETWEEN 1 AND 2147483647),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_ranking_party_clears","155bbf950ce2d4fc50a721467a549f932e3062a134c851b6008658ab86cd6ffe","guild_id,instance_id,dungeon_id,members,created_at",1,2,"", """
            CREATE TABLE guild_ranking_party_clears(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              members BIGINT NOT NULL CHECK(members BETWEEN 2 AND 4),
              created_at BIGINT NOT NULL CHECK(created_at>0),
              PRIMARY KEY(guild_id,instance_id),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_recommended_channels","5c78952e0349a64a7377573d5e502a8d062b68cce94d115728eec7ff78b7d522","guild_id,region,channel",1,0,"guild_id", """
            CREATE TABLE guild_recommended_channels(
              guild_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              region BIGINT NOT NULL CHECK(region BETWEEN 0 AND 249),
              channel BIGINT NOT NULL CHECK(channel BETWEEN 1 AND 255),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_roles","2e8484fded09239ebda5aa2b3295bde625b04432fc1f82e5ac4d8fc05d64184c","guild_id,grade,permissions,name",1,1,"", """
            CREATE TABLE guild_roles(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              grade BIGINT NOT NULL CHECK(grade BETWEEN 1 AND 5),
              permissions BIGINT NOT NULL CHECK(permissions BETWEEN 0 AND 524287),
              name LONGBLOB NOT NULL,
              PRIMARY KEY(guild_id,grade),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_settings","62176df7925765813ff588e822844bdf9796def6e183fad6fb6e6da524e0cc77","guild_id,revision,promotion,tags,join_mode,webpage",1,0,"guild_id", """
            CREATE TABLE guild_settings(
              guild_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0),
              promotion LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              tags BIGINT NOT NULL DEFAULT 0 CHECK(tags>=0 AND tags<=4294967295),
              join_mode BIGINT NOT NULL DEFAULT 0 CHECK(join_mode IN(0,1)),
              webpage BIGINT NOT NULL DEFAULT 0 CHECK(webpage IN(0,1)),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("weekly_attendance_season","606b588dd02e4c1b35ca58c1fb2bc103cfb174a5d8e35a776918d4d4a88eba10","id,starts_at,ends_at,activated_at,weeks",0,0,"id", """
            CREATE TABLE weekly_attendance_season(
              id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              starts_at BIGINT NOT NULL CHECK(starts_at>=0),
              ends_at BIGINT NOT NULL CHECK(ends_at>starts_at),
              activated_at BIGINT NOT NULL CHECK(activated_at>=starts_at AND activated_at<ends_at),
              weeks BIGINT NOT NULL CHECK(weeks BETWEEN 1 AND 20),
              CHECK(ends_at-starts_at=weeks*604800)
            ) ENGINE=InnoDB
            """),
        ("account_adventure_purchases","2f94743c02ed5147c42d3a76da99308a264e33e63cf9eea9107f9659aecf60d8","account,item_id,count",1,1,"", """
            CREATE TABLE account_adventure_purchases(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              item_id BIGINT NOT NULL CHECK(item_id>0),
              count BIGINT NOT NULL CHECK(count BETWEEN 1 AND 4294967295),
              PRIMARY KEY(account,item_id),
              FOREIGN KEY(account) REFERENCES account_adventures(account)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_drop_batches","267a83ac8eda7d99d0f1f6feb0dad7dd5ad7a7a84371d16396b493ca074e1adf","character_id,account,event_id,instance_id,quest_id,task_attempt,epoch,map_id,monster_key,rule_id,resource_source,object_count,freeze_format,combat_sequence,committed_epoch,map_snapshot,uses_collection",4,3,"", """
            CREATE TABLE character_dungeon_drop_batches(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id>=0),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              map_id BIGINT NOT NULL,
              monster_key BIGINT NOT NULL CHECK(monster_key BETWEEN 1 AND 65535),
              rule_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              resource_source LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              object_count BIGINT NOT NULL CHECK(object_count BETWEEN 0 AND 500),
              freeze_format BIGINT NOT NULL DEFAULT 0 CHECK(freeze_format IN(0,1)),
              combat_sequence BIGINT CHECK(combat_sequence IS NULL OR combat_sequence>0),
              committed_epoch BIGINT CHECK(committed_epoch IS NULL OR committed_epoch>0),
              map_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(map_snapshot IS NULL OR (json_valid(map_snapshot) AND JSON_TYPE(map_snapshot)='OBJECT')),
              uses_collection BIGINT CHECK(uses_collection IS NULL OR uses_collection IN(0,1)),
              PRIMARY KEY(character_id,event_id),
              UNIQUE(character_id,event_id,instance_id),
              UNIQUE(character_id,instance_id,monster_key),
              FOREIGN KEY(character_id,event_id) REFERENCES character_dungeon_growth_receipts(character_id,event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_scene_clear_receipts","64e55ad1e9d12578436e45de688f4fa73fcc0a48f0ef6327f660335e0f7c0f14","character_id,account,operation_id,source_type,instance_id,quest_id,task_attempt,before_epoch,epoch,dungeon_id,map_id,template_id,source_ordinal,fingerprint,death_events,generation,revision",4,2,"", """
            CREATE TABLE character_dungeon_scene_clear_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              operation_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              source_type LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(source_type='PassiveObject'),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 0 AND 29999),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              before_epoch BIGINT NOT NULL CHECK(before_epoch>0),
              epoch BIGINT NOT NULL CHECK(epoch=before_epoch+1),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              map_id BIGINT NOT NULL CHECK(map_id>0),
              template_id BIGINT NOT NULL CHECK(template_id>0),
              source_ordinal BIGINT NOT NULL CHECK(source_ordinal>=0),
              fingerprint LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(fingerprint,CHAR(0),1))=64),
              death_events LONGBLOB NOT NULL CHECK(OCTET_LENGTH(death_events)%16=0),
              generation BIGINT NOT NULL CHECK(generation>0),
              revision BIGINT NOT NULL CHECK(revision>0),
              PRIMARY KEY(character_id,operation_id),
              UNIQUE(character_id,instance_id),
              FOREIGN KEY(character_id,operation_id) REFERENCES character_quest_lifecycle_receipts(character_id,operation_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_grief_tower_clears","cd0e50d9e0c6f71962d56c2372785593e8ad52aa19ac6511b4e8aeb4d715bf3e","character_id,account,instance_id,event_id,task_attempt,game_day,layer,dungeon_id,reward_json,mail_id,revision",5,2,"", """
            CREATE TABLE character_grief_tower_clears(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              game_day BIGINT NOT NULL CHECK(game_day>0),
              layer BIGINT NOT NULL CHECK(layer BETWEEN 1 AND 100),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json)),
              mail_id BIGINT,
              revision BIGINT NOT NULL CHECK(revision>0),
              PRIMARY KEY(character_id,instance_id),
              UNIQUE(character_id,event_id),
              FOREIGN KEY(character_id,instance_id) REFERENCES character_grief_tower_entries(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(mail_id) REFERENCES mailbox_messages(mail_id)
            ) ENGINE=InnoDB
            """),
        ("character_quest_drop_receipts","2e7b1fed2e5cc4cd2d020b0346078677a73b16e0e8258d38ab4dd906b91bc437","character_id,account,event_id,before_revision,revision,plan_snapshot,changed_items",4,1,"", """
            CREATE TABLE character_quest_drop_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(event_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              plan_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_snapshot)),
              changed_items LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(changed_items) AND JSON_TYPE(changed_items)='ARRAY'),
              PRIMARY KEY(character_id,event_id),
              FOREIGN KEY(character_id,event_id) REFERENCES character_dungeon_growth_receipts(character_id,event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("guild_dungeon_effective_progress","4105c12d1e8b404eaccde9f79ce268e7def3094412e346ff1a866e249ede6e15","guild_id,dungeon_id,effective_clear_units,decay_anchor_unix",2,1,"", """
            CREATE TABLE guild_dungeon_effective_progress(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              dungeon_id BIGINT NOT NULL,
              effective_clear_units BIGINT NOT NULL CHECK(effective_clear_units BETWEEN 0 AND 4294967295),
              decay_anchor_unix BIGINT NOT NULL CHECK(decay_anchor_unix>0),
              PRIMARY KEY(guild_id,dungeon_id),
              FOREIGN KEY(guild_id,dungeon_id) REFERENCES guild_dungeon_progress(guild_id,dungeon_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_drop_objects","bc857eff032d13e7a15a9d8fb585ef11324ebb68616fb072bb092d261b9323b7","character_id,event_id,instance_id,ordinal,ground_key,core,gold_amount,x,y,record_slot",3,3,"", """
            CREATE TABLE character_dungeon_drop_objects(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              ordinal BIGINT NOT NULL CHECK(ordinal BETWEEN 0 AND 499),
              ground_key BIGINT NOT NULL CHECK(ground_key BETWEEN 1 AND 65535),
              core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(core IS NULL OR (json_valid(core) AND JSON_TYPE(core)='OBJECT')),
              gold_amount BIGINT NOT NULL CHECK(gold_amount BETWEEN 0 AND 2147483647),
              x BIGINT NOT NULL CHECK(x BETWEEN 0 AND 65535),
              y BIGINT NOT NULL CHECK(y BETWEEN 0 AND 65535),
              record_slot BIGINT NOT NULL CHECK(record_slot BETWEEN -32768 AND 32767),
              CHECK((core IS NULL AND gold_amount>0) OR (core IS NOT NULL AND gold_amount=0)),
              PRIMARY KEY(character_id,instance_id,ground_key),
              UNIQUE(character_id,event_id,ordinal),
              UNIQUE(character_id,event_id,instance_id,ground_key),
              FOREIGN KEY(character_id,event_id,instance_id) REFERENCES character_dungeon_drop_batches(character_id,event_id,instance_id)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_settlement_receipts","4f9485a7079a08d42eee6bb12ab4ed312878f21a13dca4288aa82519397ee522","character_id,account,event_id,instance_id,quest_id,task_attempt,epoch,dungeon_id,map_id,death_events,report_body,generation,base_experience,rank_experience,total_experience,rank_bonus_index,rule_id,resource_source,before_level,after_level,before_experience,after_experience,revision,scene_operation_id,growth_contract_experience,potion_experience,adventure_experience,other_bonus_experience,bonus_json,proficiency_gain",4,2,"", """
            CREATE TABLE character_dungeon_settlement_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id>=0),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              map_id BIGINT NOT NULL,
              death_events LONGBLOB NOT NULL CHECK(OCTET_LENGTH(death_events)%16=0),
              report_body LONGBLOB NOT NULL CHECK(OCTET_LENGTH(report_body) BETWEEN 1 AND 4096),
              generation BIGINT NOT NULL CHECK(generation>0),
              base_experience BIGINT NOT NULL CHECK(base_experience BETWEEN 0 AND 4294967295),
              rank_experience BIGINT NOT NULL CHECK(rank_experience BETWEEN 0 AND 4294967295),
              total_experience BIGINT NOT NULL CHECK(total_experience BETWEEN 0 AND 4294967295 AND total_experience=base_experience+rank_experience+growth_contract_experience+potion_experience+adventure_experience+other_bonus_experience),
              rank_bonus_index BIGINT NOT NULL CHECK(rank_bonus_index BETWEEN -1 AND 4),
              rule_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              resource_source LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              before_level BIGINT NOT NULL CHECK(before_level BETWEEN 1 AND 95),
              after_level BIGINT NOT NULL CHECK(after_level BETWEEN before_level AND 95),
              before_experience BIGINT NOT NULL CHECK(before_experience>=0),
              after_experience BIGINT NOT NULL CHECK(after_experience>=before_experience AND after_experience<=before_experience+total_experience),
              revision BIGINT NOT NULL CHECK(revision>0),
              scene_operation_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              growth_contract_experience BIGINT NOT NULL DEFAULT 0 CHECK(growth_contract_experience BETWEEN 0 AND 4294967295),
              potion_experience BIGINT NOT NULL DEFAULT 0 CHECK(potion_experience BETWEEN 0 AND 4294967295),
              adventure_experience BIGINT NOT NULL DEFAULT 0 CHECK(adventure_experience BETWEEN 0 AND 4294967295),
              other_bonus_experience BIGINT NOT NULL DEFAULT 0 CHECK(other_bonus_experience BETWEEN 0 AND 4294967295),
              bonus_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '[]' CHECK(json_valid(bonus_json) AND JSON_TYPE(bonus_json)='ARRAY'),
              proficiency_gain BIGINT NOT NULL DEFAULT 0 CHECK(proficiency_gain BETWEEN 0 AND 4294967295),
              CHECK(OCTET_LENGTH(death_events)>0 OR scene_operation_id IS NOT NULL),
              PRIMARY KEY(character_id,event_id),
              UNIQUE(character_id,instance_id),
              FOREIGN KEY(character_id,scene_operation_id) REFERENCES character_dungeon_scene_clear_receipts(character_id,operation_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_quest_clear_receipts","2d13658b4bb137dc6e48c0e76bd4f0545b9cd179e55a84f084f866503c003a85","character_id,account,acceptance_id,quest_id,quest_slot,event_id,instance_id,task_attempt,epoch,dungeon_id,map_id,generation,revision,source_type,growth_event_id,scene_operation_id",6,1,"", """
            CREATE TABLE character_quest_clear_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(acceptance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(acceptance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND acceptance_id<>'00000000000000000000000000000000'),
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),
              quest_slot BIGINT NOT NULL CHECK(quest_slot BETWEEN 0 AND 29),
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              dungeon_id BIGINT NOT NULL,
              map_id BIGINT NOT NULL,
              generation BIGINT NOT NULL CHECK(generation>0),
              revision BIGINT NOT NULL CHECK(revision>0),
              source_type LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(source_type IN('MonsterDeath','PassiveObject')),
              growth_event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              scene_operation_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              CHECK((source_type='MonsterDeath' AND growth_event_id=event_id AND growth_event_id IS NOT NULL AND scene_operation_id IS NULL) OR (source_type='PassiveObject' AND scene_operation_id=event_id AND scene_operation_id IS NOT NULL AND growth_event_id IS NULL)),
              PRIMARY KEY(character_id,acceptance_id),
              FOREIGN KEY(character_id,growth_event_id) REFERENCES character_dungeon_growth_receipts(character_id,event_id),
              FOREIGN KEY(character_id,scene_operation_id) REFERENCES character_dungeon_scene_clear_receipts(character_id,operation_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_card_rewards","51fde1316d3c233b754ba92f06a783f2baf8dbce19bf759cea163cb58c6da558","character_id,account,instance_id,plan_json,reward_json,mail_id,revision,claimed",5,1,"", """
            CREATE TABLE character_dungeon_card_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              plan_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_json) AND JSON_TYPE(plan_json)='OBJECT'),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json) AND JSON_TYPE(reward_json)='OBJECT'),
              mail_id BIGINT,
              revision BIGINT NOT NULL CHECK(revision>=0),
              claimed BIGINT NOT NULL DEFAULT 1 CHECK(claimed IN(0,1)),
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(character_id,instance_id) REFERENCES character_dungeon_settlement_receipts(character_id,instance_id),
              FOREIGN KEY(mail_id) REFERENCES mailbox_messages(mail_id)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_drop_pickups","f33748db2989de74e86ed8723398ddb4728e872e0dc131278e3e3274e41eb1b2","character_id,account,event_id,ground_key,instance_id,task_attempt,epoch,destination_slot,item_uid,after_core,currency_kind,amount,after_balance,account_revision,revision,receipt_format,destination_list,epic_piece,account_material",6,1,"", """
            CREATE TABLE character_dungeon_drop_pickups(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              ground_key BIGINT NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              destination_slot BIGINT,
              item_uid BIGINT,
              after_core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              currency_kind BIGINT,
              amount BIGINT NOT NULL CHECK(amount>0),
              after_balance BIGINT,
              account_revision BIGINT,
              revision BIGINT NOT NULL CHECK(revision>0),
              receipt_format BIGINT NOT NULL DEFAULT 0 CHECK(receipt_format IN(0,1)),
              destination_list BIGINT CHECK(destination_list IS NULL OR destination_list BETWEEN 0 AND 255),
              epic_piece LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(epic_piece IS NULL OR (json_valid(epic_piece) AND JSON_TYPE(epic_piece)='OBJECT')),
              account_material LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(account_material IS NULL OR (json_valid(account_material) AND JSON_TYPE(account_material)='OBJECT')),
              CHECK((account_material IS NULL AND ((epic_piece IS NULL AND ((destination_slot IS NOT NULL AND item_uid IS NOT NULL AND destination_slot BETWEEN 0 AND 351 AND item_uid>0 AND after_core IS NOT NULL AND json_valid(after_core) AND JSON_TYPE(after_core)='OBJECT' AND currency_kind IS NULL AND after_balance IS NULL AND account_revision IS NULL) OR (destination_slot IS NULL AND item_uid IS NULL AND after_core IS NULL AND currency_kind IS NOT NULL AND currency_kind BETWEEN 0 AND 18 AND after_balance IS NOT NULL AND after_balance>=0 AND account_revision IS NOT NULL AND account_revision>=0))) OR (epic_piece IS NOT NULL AND destination_slot IS NULL AND item_uid IS NULL AND after_core IS NULL AND currency_kind IS NULL AND after_balance IS NULL AND account_revision IS NULL AND (JSON_TYPE(JSON_EXTRACT(epic_piece,'$.Index')) <=> 'INTEGER') AND json_extract(epic_piece,'$.Index')>=0 AND (JSON_TYPE(JSON_EXTRACT(epic_piece,'$.PieceId')) <=> 'INTEGER') AND json_extract(epic_piece,'$.PieceId')>0 AND (JSON_TYPE(JSON_EXTRACT(epic_piece,'$.Amount')) <=> 'INTEGER') AND json_extract(epic_piece,'$.Amount')=amount AND (JSON_TYPE(JSON_EXTRACT(epic_piece,'$.Balance')) <=> 'INTEGER') AND json_extract(epic_piece,'$.Balance')>=amount AND (JSON_TYPE(JSON_EXTRACT(epic_piece,'$.BookRevision')) <=> 'INTEGER') AND json_extract(epic_piece,'$.BookRevision')>0))) OR (account_material IS NOT NULL AND epic_piece IS NULL AND destination_slot IS NULL AND item_uid IS NULL AND after_core IS NULL AND currency_kind IS NULL AND after_balance IS NULL AND account_revision IS NULL AND destination_list IS NULL AND receipt_format=1 AND (JSON_TYPE(JSON_EXTRACT(account_material,'$.ItemId')) <=> 'INTEGER') AND json_extract(account_material,'$.ItemId')>0 AND (JSON_TYPE(JSON_EXTRACT(account_material,'$.Amount')) <=> 'INTEGER') AND json_extract(account_material,'$.Amount')=amount AND (JSON_TYPE(JSON_EXTRACT(account_material,'$.Balance')) <=> 'INTEGER') AND json_extract(account_material,'$.Balance') BETWEEN amount AND 2147483647 AND (JSON_TYPE(JSON_EXTRACT(account_material,'$.WalletRevision')) <=> 'INTEGER') AND json_extract(account_material,'$.WalletRevision')>0)),
              PRIMARY KEY(character_id,instance_id,ground_key),
              FOREIGN KEY(character_id,event_id,instance_id,ground_key) REFERENCES character_dungeon_drop_objects(character_id,event_id,instance_id,ground_key),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_quest_completion_receipts","0ed2a10c2a118bebc863614d2f48d24b5119edeb9aa599fd2d3e9a9029339896","character_id,account,acceptance_id,quest_id,event_id,instance_id,task_attempt,epoch,generation,rule_id,resource_source,quest_source,native_index,base_experience,raw_additional_percent,difficulty_key,difficulty_weight,experience_amount,gold_amount,before_level,after_level,before_experience,after_experience,before_revision,revision,rewards,clear_acceptance_id,condition_type,selector,multiplier,consumed,changed_items,plan_snapshot",4,1,"", """
            CREATE TABLE character_quest_completion_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(acceptance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(acceptance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND acceptance_id<>'00000000000000000000000000000000'),
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              task_attempt BIGINT CHECK(task_attempt>0),
              epoch BIGINT CHECK(epoch>0),
              generation BIGINT NOT NULL CHECK(generation>0),
              rule_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              resource_source LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              quest_source LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              native_index BIGINT NOT NULL CHECK(native_index>=0),
              base_experience BIGINT NOT NULL CHECK(base_experience>=0),
              raw_additional_percent BIGINT NOT NULL,
              difficulty_key LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              difficulty_weight BIGINT NOT NULL CHECK(difficulty_weight>=0),
              experience_amount BIGINT NOT NULL CHECK(experience_amount BETWEEN 0 AND 2147483647),
              gold_amount BIGINT NOT NULL CHECK(gold_amount BETWEEN 0 AND 2147483647),
              before_level BIGINT NOT NULL CHECK(before_level BETWEEN 1 AND 95),
              after_level BIGINT NOT NULL CHECK(after_level BETWEEN before_level AND 95),
              before_experience BIGINT NOT NULL CHECK(before_experience>=0),
              after_experience BIGINT NOT NULL CHECK(after_experience>=before_experience AND after_experience<=before_experience+experience_amount),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              rewards LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(rewards) AND JSON_TYPE(rewards)='ARRAY' AND JSON_LENGTH(rewards)<=255),
              clear_acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              condition_type BIGINT NOT NULL DEFAULT 3 CHECK(condition_type IN(0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,52,53,54,55,56,57,58,59,60,62,63,64,65,66,67,68,69,70,71)),
              selector BIGINT NOT NULL DEFAULT 65535 CHECK(selector BETWEEN 0 AND 65535),
              multiplier BIGINT NOT NULL DEFAULT 1 CHECK(multiplier BETWEEN 1 AND 65535),
              consumed LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '[]' CHECK(json_valid(consumed) AND JSON_TYPE(consumed)='ARRAY' AND JSON_LENGTH(consumed)<=255),
              changed_items LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '[]' CHECK(json_valid(changed_items) AND JSON_TYPE(changed_items)='ARRAY'),
              plan_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(plan_snapshot IS NULL OR (json_valid(plan_snapshot) AND JSON_TYPE(plan_snapshot)='OBJECT')),
              CHECK((condition_type IN(1,3,45) AND (condition_type<>45 OR (clear_acceptance_id IS NOT NULL AND plan_snapshot IS NOT NULL)) AND clear_acceptance_id=acceptance_id AND event_id IS NOT NULL AND instance_id IS NOT NULL AND task_attempt IS NOT NULL AND epoch IS NOT NULL) OR (condition_type IN(0,2,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,46,47,48,49,52,53,54,55,56,57,58,59,60,62,63,64,65,66,67,68,69,70,71) AND clear_acceptance_id IS NULL AND event_id IS NULL AND instance_id IS NULL AND task_attempt IS NULL AND epoch IS NULL AND plan_snapshot IS NOT NULL)),
              PRIMARY KEY(character_id,acceptance_id),
              FOREIGN KEY(character_id,clear_acceptance_id) REFERENCES character_quest_clear_receipts(character_id,acceptance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_card_options","dcb080a53f4f6057e82499987a93f86d67e19f7d74b106baf4a2ab878732ecec","character_id,account,instance_id,options_json,black_diamond_reward_json,bonus_mail_id,paid_reward_json,paid_mail_id,paid_cost,paid_revision,paid_day",6,1,"", """
            CREATE TABLE character_dungeon_card_options(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              options_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(options_json) AND JSON_TYPE(options_json)='OBJECT'),
              black_diamond_reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(black_diamond_reward_json IS NULL OR json_valid(black_diamond_reward_json)),
              bonus_mail_id BIGINT,
              paid_reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(paid_reward_json IS NULL OR json_valid(paid_reward_json)),
              paid_mail_id BIGINT,
              paid_cost BIGINT CHECK(paid_cost IS NULL OR paid_cost>=0),
              paid_revision BIGINT,
              paid_day BIGINT,
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(character_id,instance_id) REFERENCES character_dungeon_card_rewards(character_id,instance_id),
              FOREIGN KEY(bonus_mail_id) REFERENCES mailbox_messages(mail_id),
              FOREIGN KEY(paid_mail_id) REFERENCES mailbox_messages(mail_id)
            ) ENGINE=InnoDB
            """),
        ("character_quest_stage_witnesses","f9c81f0729a0217fa1bbb39bdb8d0425ee79c2b0423f6bdad034960eb15e7cb5","character_id,account,source_acceptance_id,source_quest_id,source_revision,target_level,rule_version,status,proof",4,1,"", """
            CREATE TABLE character_quest_stage_witnesses(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              source_acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(source_acceptance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(source_acceptance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              source_quest_id BIGINT NOT NULL CHECK(source_quest_id BETWEEN 1 AND 29999),
              source_revision BIGINT NOT NULL CHECK(source_revision>0),
              target_level BIGINT NOT NULL CHECK(target_level BETWEEN 1 AND 95),
              rule_version BIGINT NOT NULL CHECK(rule_version>0),
              status LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(status IN('Deferred','Granted','Satisfied','Invalidated')),
              proof LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(proof) AND JSON_TYPE(proof)='OBJECT'),
              PRIMARY KEY(character_id,source_acceptance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(character_id,source_acceptance_id) REFERENCES character_quest_completion_receipts(character_id,acceptance_id)
            ) ENGINE=InnoDB
            """),
        ("character_quest_stage_claims","f4eabc9d6382df8ac905955e74b399dff23f4dd7d94ce8b2870584532f2c9ed3","character_id,account,source_acceptance_id,trigger_acceptance_id,target_level,before_experience,after_experience,amount,revision",6,2,"", """
            CREATE TABLE character_quest_stage_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              source_acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              trigger_acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              target_level BIGINT NOT NULL CHECK(target_level BETWEEN 1 AND 95),
              before_experience BIGINT NOT NULL CHECK(before_experience>=0),
              after_experience BIGINT NOT NULL CHECK(after_experience>=before_experience),
              amount BIGINT NOT NULL CHECK(amount BETWEEN 0 AND 2147483647 AND after_experience-before_experience=amount),
              revision BIGINT NOT NULL CHECK(revision>0),
              UNIQUE(character_id,target_level),
              UNIQUE(character_id,source_acceptance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(character_id,source_acceptance_id) REFERENCES character_quest_stage_witnesses(character_id,source_acceptance_id),
              FOREIGN KEY(character_id,trigger_acceptance_id) REFERENCES character_quest_completion_receipts(character_id,acceptance_id)
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Indexes =>
    [
        """
        CREATE INDEX account_adventure_name ON account_adventures(__r95_name_key(192))
        """,
        """
        CREATE UNIQUE INDEX account_mock_battle_active ON account_monster_mock_battle_runs(__r95_active_account)
        """,
        """
        CREATE INDEX account_mock_battle_matching ON account_monster_mock_battle(lineup_stars,account)
        """,
        """
        CREATE INDEX account_mock_battle_name ON account_monster_mock_battle(display_name(192))
        """,
        """
        CREATE INDEX guild_dungeon_reward_instance ON guild_dungeon_reward_receipts(guild_id,instance_id)
        """,
        """
        CREATE INDEX guild_mileage_history_recent ON guild_mileage_history(guild_id,id DESC)
        """,
        """
        CREATE INDEX guild_ranking_party_period ON guild_ranking_party_clears(created_at,guild_id)
        """,
        """
        CREATE INDEX ix_guild_contribution_daily_cap ON guild_contribution_events(character_id,business_day_unix,source)
        """,
        """
        CREATE INDEX ix_guild_contribution_week ON guild_contribution_events(guild_id,character_id,joined_at_unix,week_start_unix)
        """,
        """
        CREATE UNIQUE INDEX ux_guild_contribution_daily ON guild_contribution_events(character_id,business_day_unix,__r95_daily_source)
        """,
    ];
    internal static string[] Triggers =>
    [
        """
        CREATE TRIGGER read_weekly_attendance_season_insert AFTER INSERT ON weekly_attendance_season FOR EACH ROW BEGIN IF NOT (NEW.id=1) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_weekly_attendance_season_update BEFORE UPDATE ON weekly_attendance_season FOR EACH ROW BEGIN IF NOT (NEW.id=1) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
    ];
    internal static string[] Tables => [.. CharacterWriteSchema.Tables, .. Sources.Select(s => s.Ddl), .. Indexes];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Concat(CharacterReadSchema.Triggers).Concat(CharacterWriteSchema.Triggers).Concat(Triggers).Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
