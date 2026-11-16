using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

// 完整角色读取及物品存储参与者；不表示其它玩法写链已可切换。
internal static class CharacterReadSchema
{
    internal const int PhysicalRevision = 7;
    internal const string Scope = "character_read_inventory";
    internal const string SourceObjectsSha256 = "8a284470b379f534d86910cb1b604c689c3c6649670f10a8bbbbe2726944d99f";
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Alias, string Ddl)[] Sources =
    [
        ("account_cargo","aa98246d1c1e169e89001315cb52853f9c6d57ebd868b51ff67a9f7c776fec27","account,revision,capacity,gold,inventory_items_revision",0,1,"", """
            CREATE TABLE account_cargo(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0),
              capacity BIGINT NOT NULL DEFAULT 0 CHECK(capacity BETWEEN 0 AND 240),
              gold BIGINT NOT NULL DEFAULT 0 CHECK(gold BETWEEN 0 AND 2147483647),
              inventory_items_revision BIGINT NOT NULL DEFAULT 0 CHECK(inventory_items_revision>=0)
            ) ENGINE=InnoDB
            """),
        ("account_client_settings","0bc0112e7ccdcdb6a0a5bea395ef2dd40557479105ca1107abfd6ab3e73a5b66","account,game_options",1,1,"", """
            CREATE TABLE account_client_settings(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL PRIMARY KEY,
              game_options LONGBLOB NOT NULL CHECK(OCTET_LENGTH(game_options)=204),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_epic_books","b50f7d8570d82540ad7d1615222e9ebceaaa8cff194b8071f5c52c38f17cfec4","account,revision,order_hash,counts",0,1,"", """
            CREATE TABLE account_epic_books(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              revision BIGINT NOT NULL CHECK(revision>=1),
              order_hash LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(order_hash,CHAR(0),1))=64),
              counts LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(counts) AND JSON_TYPE(counts)='ARRAY')
            ) ENGINE=InnoDB
            """),
        ("account_pvp_private_characters","376fb2eb9387e632c8c955e59409eddb8d02ae8fc5b8f7ad47634a11c5079314","account,job,grow_type,character_id,blocked_until,recreate_days",1,2,"", """
            CREATE TABLE account_pvp_private_characters(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              job BIGINT NOT NULL CHECK(job BETWEEN 0 AND 15),
              grow_type BIGINT NOT NULL CHECK(grow_type BETWEEN 0 AND 5),
              character_id BIGINT UNIQUE,
              blocked_until BIGINT NOT NULL CHECK(blocked_until>=0),
              recreate_days BIGINT NOT NULL CHECK(recreate_days BETWEEN 0 AND 36500),
              PRIMARY KEY(account,job,grow_type),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE SET NULL
            ) ENGINE=InnoDB
            """),
        ("account_skin_storage","83a540f327cf401661d99db23ab1ab5929914b8213b717cdb5d03c9aacdf34cf","account,state_json",0,1,"", """
            CREATE TABLE account_skin_storage(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              state_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '{"Owned":[]}' CHECK(json_valid(state_json) AND JSON_TYPE(state_json)='OBJECT')
            ) ENGINE=InnoDB
            """),
        ("character_boss_selection_buff","e0b93a4bf78ca95c76e5dc584d4a525abc2a22d836530845eebed3e9e7217723","character_id,account,state_json",2,0,"character_id", """
            CREATE TABLE character_boss_selection_buff(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              state_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state_json) AND JSON_TYPE(state_json)='OBJECT'),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_collectbox_expirations","ef703d24aa97cf26d44836fe9b7f896cb5fde2390b891a4cfb631bafeb226015","character_id,account,box_index,expires_at",2,1,"", """
            CREATE TABLE character_collectbox_expirations(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              box_index BIGINT NOT NULL CHECK(box_index BETWEEN 1 AND 255),
              expires_at BIGINT NOT NULL CHECK(expires_at>0),
              PRIMARY KEY(character_id,box_index),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_collectbox_slots","9c6556dcbeb0c27a20b59e1086491f28209519c9b4795f5df6d9bbeb658eb2d1","character_id,account,box_index,slot_index,item_id",2,2,"", """
            CREATE TABLE character_collectbox_slots(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              box_index BIGINT NOT NULL CHECK(box_index BETWEEN 1 AND 255),
              slot_index BIGINT NOT NULL CHECK(slot_index BETWEEN 0 AND 65535),
              item_id BIGINT NOT NULL CHECK(item_id BETWEEN 1 AND 2147483647),
              PRIMARY KEY(character_id,box_index,slot_index),
              UNIQUE(character_id,box_index,item_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_collectbox_state","4654307c6dd54b375b89d110c076921e8099e0c044fa65df235f06cb1d47b7bd","character_id,account,selected_box",2,0,"character_id", """
            CREATE TABLE character_collectbox_state(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              selected_box BIGINT NOT NULL CHECK(selected_box BETWEEN 0 AND 255),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_consumable_states","656f6afae67f2571f14a5bb4f5a67e728f2b10198f7bff9674382689ce95a060","character_id,account,kind,item_id,until_ms,maintenance,cool_group",2,1,"", """
            CREATE TABLE character_consumable_states(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              kind BIGINT NOT NULL CHECK(kind IN(0,1)),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              until_ms BIGINT NOT NULL CHECK(until_ms>0),
              maintenance BIGINT NOT NULL CHECK(maintenance BETWEEN 0 AND 15 AND (kind=0 OR maintenance<=7)),
              cool_group BIGINT NOT NULL,
              PRIMARY KEY(character_id,kind,item_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_epic_production","5f7fbc453693cd52b746e13a898714f0fe8588f6b12a53184f3dbd69d7b85643","character_id,weapon_id,charge,service_week,weekly_uses,since_big_chance,special_uses,additional_weekly_uses,intermediate_material_remainder,ordinary_material_remainder",1,0,"character_id", """
            CREATE TABLE character_epic_production(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              weapon_id BIGINT NOT NULL CHECK(weapon_id>=0),
              charge BIGINT NOT NULL CHECK(charge>=0 AND (weapon_id<>0 OR charge=0)),
              service_week BIGINT NOT NULL CHECK(service_week>=-1),
              weekly_uses BIGINT NOT NULL CHECK(weekly_uses BETWEEN 0 AND 255),
              since_big_chance BIGINT NOT NULL CHECK(since_big_chance>=0),
              special_uses BIGINT NOT NULL CHECK(special_uses>=0),
              additional_weekly_uses BIGINT NOT NULL CHECK(additional_weekly_uses>=0),
              intermediate_material_remainder BIGINT NOT NULL CHECK(intermediate_material_remainder>=0),
              ordinary_material_remainder BIGINT NOT NULL CHECK(ordinary_material_remainder>=0),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_epic_wishes","bdfe04ae1c3ecc598dd3b854de447dd576e599f9202b5b58407c55a458081f38","character_id,account,item_ids",2,0,"character_id", """
            CREATE TABLE character_epic_wishes(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              item_ids LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(item_ids) AND JSON_TYPE(item_ids)='ARRAY' AND JSON_LENGTH(item_ids)<=5),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_game_settings","e6911970ea8df49c019f384d5bdbbbb8f8d0d8cd411bda93d2bdc5eba0e3cf4a","character_id,account,game_options",2,0,"character_id", """
            CREATE TABLE character_game_settings(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              game_options LONGBLOB NOT NULL CHECK(OCTET_LENGTH(game_options)=204),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_inventory_items","9d2bdb12abe961ba00216bee05ad4a8400b8a9d3804b7b057066c2f7b3e1c5d4","item_uid,character_id,account,owner_character_id,item_core,created_at,updated_at",2,1,"item_uid", """
            CREATE TABLE character_inventory_items(
              item_uid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              character_id BIGINT,
              account VARBINARY(192) NOT NULL,
              owner_character_id BIGINT GENERATED ALWAYS AS (COALESCE(character_id,0)) PERSISTENT,
              item_core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(item_core)),
              created_at LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT (DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m-%d %H:%i:%s')),
              updated_at LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT (DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m-%d %H:%i:%s')),
              UNIQUE(account,owner_character_id,item_uid),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_privilege_service","a1cdf1fc87f631eba0fa91ecc140f6c40663ec26cf03598ad407e3c7b638125e","character_id,started_at,expires_at,purchase_season,reward_season,last_login_day,login_days,daily_claim_day,claimed_milestones",1,0,"character_id", """
            CREATE TABLE character_privilege_service(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              started_at BIGINT NOT NULL CHECK(started_at>0),
              expires_at BIGINT NOT NULL CHECK(expires_at>started_at AND expires_at<=4294967295),
              purchase_season BIGINT NOT NULL CHECK(purchase_season>=0),
              reward_season BIGINT NOT NULL CHECK(reward_season>=0),
              last_login_day BIGINT NOT NULL CHECK(last_login_day BETWEEN 1 AND 3652058),
              login_days BIGINT NOT NULL CHECK(login_days BETWEEN 1 AND last_login_day),
              daily_claim_day BIGINT NOT NULL CHECK(daily_claim_day BETWEEN 0 AND last_login_day),
              claimed_milestones BIGINT NOT NULL CHECK(claimed_milestones BETWEEN 0 AND 4294967295),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_pvp_training_skills","28fb269156063a1c03cdd314a176f748a217e3939fe727ee43c441d44d659a79","character_id,state_json,operation_id,before_revision",1,0,"character_id", """
            CREATE TABLE character_pvp_training_skills(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              state_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state_json) AND JSON_TYPE(state_json)='OBJECT'),
              operation_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(operation_id,CHAR(0),1))=32),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_server_item_usage","6ba551a74857eb57f616bd1ecb1bcc0c1541b0d356c3e02061162fa987a38525","character_id,state_json",1,0,"character_id", """
            CREATE TABLE character_server_item_usage(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              state_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state_json) AND JSON_TYPE(state_json)='OBJECT'),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_skill_switch_inventory","055ec338594ce0011d04d14970ff2dca6449e37d326f0ab46dcfe31ef155598d","character_id,account,skill_id",2,0,"character_id", """
            CREATE TABLE character_skill_switch_inventory(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              skill_id BIGINT NOT NULL CHECK(skill_id BETWEEN 0 AND 65534),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_teleport_cooldowns","fda5bb5dc0a82643594c697cf953091ae391c4677fac0a0cc38837efc776d80a","character_id,account,potion_until,aura_until,upgrade_aura_until,party_aura_until,privilege_until",2,0,"character_id", """
            CREATE TABLE character_teleport_cooldowns(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              potion_until BIGINT NOT NULL CHECK(potion_until>=0),
              aura_until BIGINT NOT NULL CHECK(aura_until>=0),
              upgrade_aura_until BIGINT NOT NULL DEFAULT 0 CHECK(upgrade_aura_until>=0),
              party_aura_until BIGINT NOT NULL DEFAULT 0 CHECK(party_aura_until>=0),
              privilege_until BIGINT NOT NULL DEFAULT 0 CHECK(privilege_until>=0),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_title_progress","d87b76e867a075066f076e7cccda84a68a93963472b3bacb925dea2bdc4997d9","character_id,account,quest_id,remaining1,remaining2,remaining3,completed_revision",2,1,"", """
            CREATE TABLE character_title_progress(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),
              remaining1 BIGINT NOT NULL CHECK(remaining1 BETWEEN 0 AND 65535),
              remaining2 BIGINT NOT NULL CHECK(remaining2 BETWEEN 0 AND 65535),
              remaining3 BIGINT NOT NULL CHECK(remaining3 BETWEEN 0 AND 65535),
              completed_revision BIGINT NOT NULL DEFAULT 0 CHECK(completed_revision>=0),
              PRIMARY KEY(character_id,quest_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              CHECK((remaining1+remaining2+remaining3=0 AND completed_revision>0) OR (remaining1+remaining2+remaining3>0 AND completed_revision=0))
            ) ENGINE=InnoDB
            """),
        ("character_title_sections","9b13f22149dd35ff69e0a61c3d787ae30446277fc9d3bcd8b71fb7fd1343047e","character_id,account,section_key,revision",2,1,"", """
            CREATE TABLE character_title_sections(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              section_key BIGINT NOT NULL CHECK(section_key BETWEEN 0 AND 1279),
              revision BIGINT NOT NULL CHECK(revision>0),
              PRIMARY KEY(character_id,section_key),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_various_buffs","5c7577c65cd76010239770cdad74765715399be33dbc68ff4b45273583c12b86","character_id,account,buffs",2,0,"character_id", """
            CREATE TABLE character_various_buffs(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              buffs LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(buffs)),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("cube_premium","26ff1e4b2fe4717f45fe2e59254d7dd397c05e707bdd084d40562f114fc84e4c","charac_no,selected,cube_type",1,0,"charac_no", """
            CREATE TABLE cube_premium(
              charac_no BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              selected BIGINT NOT NULL CHECK(selected IN (0,1)),
              cube_type BIGINT NOT NULL CHECK(cube_type BETWEEN -1 AND 5),
              FOREIGN KEY(charac_no) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guilds","6ef620baccac383b4fd800dec3c453172cb712a1b15c1deedbc9bea84efd90a7","guild_id,name,address,master_character_id,tier,level,experience,public_funds,guild_crystal,notice,memo,created_at_unix",0,2,"guild_id", """
            CREATE TABLE guilds(
              guild_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              name LONGBLOB NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(CONVERT(name USING utf8mb4),CHAR(0),1)) BETWEEN 1 AND 14),
              address LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(address,CHAR(0),1)) BETWEEN 1 AND 24),
              master_character_id BIGINT NOT NULL CHECK(master_character_id>0),
              tier BIGINT NOT NULL DEFAULT 0 CHECK(tier BETWEEN 0 AND 4),
              level BIGINT NOT NULL DEFAULT 1 CHECK(level BETWEEN 1 AND 50),
              experience BIGINT NOT NULL DEFAULT 0 CHECK(experience>=0),
              public_funds BIGINT NOT NULL DEFAULT 0 CHECK(public_funds BETWEEN 0 AND 2147483647),
              guild_crystal BIGINT NOT NULL DEFAULT 0 CHECK(guild_crystal BETWEEN 0 AND 2147483647),
              notice LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              memo LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix>=0)
            ) ENGINE=InnoDB
            """),
        ("inventory_audit_log","3351e2b0cd28d74e8de207144b592e21665ef355b5e87ab5123c0274f760ac89","audit_id,created_at,account,character_id,generation,action_name,list_type,slot_index,item_uid_before,item_uid_after,item_id_before,item_id_after,value_before,value_after,item_kind_before,item_kind_after,count_before,count_after,count_delta,core_hash_before,core_hash_after",0,0,"audit_id", """
            CREATE TABLE inventory_audit_log(
              audit_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              created_at LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT (DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m-%d %H:%i:%s')),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              generation BIGINT NOT NULL,
              action_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              list_type BIGINT NOT NULL,
              slot_index BIGINT NOT NULL,
              item_uid_before BIGINT,
              item_uid_after BIGINT,
              item_id_before BIGINT,
              item_id_after BIGINT,
              value_before BIGINT,
              value_after BIGINT,
              item_kind_before BIGINT,
              item_kind_after BIGINT,
              count_before BIGINT NOT NULL,
              count_after BIGINT NOT NULL,
              count_delta BIGINT NOT NULL,
              core_hash_before LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              core_hash_after LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin
            ) ENGINE=InnoDB
            """),
        ("item_making_skill_info","17aff231ba0c789c4487dcc2f2f77d1d6c7ff694f8bd302e93758c9708da063a","charac_no,account,weapon,cloth,leather,light_armor,heavy_armor,plate,amulet,wrist,ring,support,magic_stone",2,0,"charac_no", """
            CREATE TABLE item_making_skill_info(
              charac_no BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              weapon BIGINT NOT NULL DEFAULT 0 CHECK(weapon BETWEEN 0 AND 1000),
              cloth BIGINT NOT NULL DEFAULT 0 CHECK(cloth BETWEEN 0 AND 1000),
              leather BIGINT NOT NULL DEFAULT 0 CHECK(leather BETWEEN 0 AND 1000),
              light_armor BIGINT NOT NULL DEFAULT 0 CHECK(light_armor BETWEEN 0 AND 1000),
              heavy_armor BIGINT NOT NULL DEFAULT 0 CHECK(heavy_armor BETWEEN 0 AND 1000),
              plate BIGINT NOT NULL DEFAULT 0 CHECK(plate BETWEEN 0 AND 1000),
              amulet BIGINT NOT NULL DEFAULT 0 CHECK(amulet BETWEEN 0 AND 1000),
              wrist BIGINT NOT NULL DEFAULT 0 CHECK(wrist BETWEEN 0 AND 1000),
              ring BIGINT NOT NULL DEFAULT 0 CHECK(ring BETWEEN 0 AND 1000),
              support BIGINT NOT NULL DEFAULT 0 CHECK(support BETWEEN 0 AND 1000),
              magic_stone BIGINT NOT NULL DEFAULT 0 CHECK(magic_stone BETWEEN 0 AND 1000),
              FOREIGN KEY(charac_no,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("item_purchase_counts","ac33d90e4abb048bd3789dc7d8d20494d234a08cbd6e7eeaec887c694332e50e","account,character_id,item_id,period,day,count",0,1,"", """
            CREATE TABLE item_purchase_counts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 0 AND 65535),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              period BIGINT NOT NULL CHECK(period BETWEEN 1 AND 4),
              day BIGINT NOT NULL CHECK((period=4 AND day=0) OR (period BETWEEN 1 AND 3 AND day BETWEEN 1 AND 3652058)),
              count BIGINT NOT NULL CHECK(count BETWEEN 1 AND 2147483647),
              PRIMARY KEY(account,character_id,item_id,period)
            ) ENGINE=InnoDB
            """),
        ("mailbox_messages","0b236461f75c742a1e9f4cb2e4e524ef1f3f6cf718ae3f49352ecd7e4f4abc70","mail_id,revision,recipient_id,recipient_account,sender_id,sender_name,body,gold,created_at,expires_at,state,system_mail,delivery_key,delivery_content",2,2,"mail_id", """
            CREATE TABLE mailbox_messages(
              mail_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0),
              recipient_id BIGINT NOT NULL,
              recipient_account VARBINARY(192) NOT NULL,
              sender_id BIGINT NOT NULL CHECK(sender_id BETWEEN 0 AND 65535),
              sender_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              body LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              gold BIGINT NOT NULL CHECK(gold BETWEEN 0 AND 2147483647),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              expires_at BIGINT,
              state BIGINT NOT NULL DEFAULT 1 CHECK(state BETWEEN 0 AND 3),
              system_mail BIGINT NOT NULL CHECK(system_mail IN (0,1)),
              delivery_key LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin UNIQUE,
              delivery_content LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              FOREIGN KEY(recipient_id,recipient_account) REFERENCES characters(id,account),
              CHECK(expires_at IS NULL OR expires_at>created_at),
              CHECK((system_mail=0 AND delivery_key IS NULL AND delivery_content IS NULL) OR (system_mail=1 AND delivery_key IS NOT NULL AND delivery_content IS NOT NULL))
            ) ENGINE=InnoDB
            """),
        ("marriage_records","01c0844387af730adb349bccd522d2c098e838532887190e753b2665b20d5f46","marriage_id,context_id,revision,first_id,second_id,first_account,second_account,state,created_at,ended_at,aggregate_json",0,4,"", """
            CREATE TABLE marriage_records(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              marriage_id VARCHAR(764) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(marriage_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(marriage_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              context_id BIGINT NOT NULL UNIQUE CHECK(context_id BETWEEN 1 AND 4294967295),
              revision BIGINT NOT NULL CHECK(revision>0),
              first_id BIGINT NOT NULL CHECK(first_id BETWEEN 1 AND 65535),
              second_id BIGINT NOT NULL CHECK(second_id BETWEEN 1 AND 65535 AND second_id<>first_id),
              first_account VARBINARY(192) NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(first_account,CHAR(0),1))>0),
              second_account VARBINARY(192) NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(second_account,CHAR(0),1))>0),
              state BIGINT NOT NULL CHECK(state BETWEEN 0 AND 4),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              ended_at BIGINT NOT NULL CHECK(ended_at>=0),
              aggregate_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(aggregate_json) AND JSON_TYPE(aggregate_json)='OBJECT'),
              CHECK((state=0 AND ended_at>=created_at) OR (state<>0 AND ended_at=0))
            ) ENGINE=InnoDB
            """),
        ("shop_purchase_counts","44913e0816ade80d4f54772198fa2b79ee5f5e0844da12f5bb5e9913ab6be4f1","account,character_id,npc_id,item_id,reset_daily,day,count",0,1,"", """
            CREATE TABLE shop_purchase_counts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 0 AND 65535),
              npc_id BIGINT NOT NULL CHECK(npc_id>=0),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              reset_daily BIGINT NOT NULL CHECK(reset_daily IN (0,1)),
              day BIGINT NOT NULL CHECK(day>=0),
              count BIGINT NOT NULL CHECK(count BETWEEN 1 AND 2147483647),
              PRIMARY KEY(account,character_id,npc_id,item_id,reset_daily)
            ) ENGINE=InnoDB
            """),
        ("character_inventory_slots","dba7c3fc0d45dc9c68c693c6d64642744c2bc60d192c5f2cf0565f7452d0f9bf","character_id,account,list_type,owner_character_id,slot_index,item_uid",3,4,"", """
            CREATE TABLE character_inventory_slots(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT,
              account VARBINARY(192) NOT NULL,
              list_type BIGINT NOT NULL CHECK(list_type IN (0,1,2,3,7,12,38,45,46)),
              owner_character_id BIGINT GENERATED ALWAYS AS (COALESCE(character_id,0)) PERSISTENT,
              slot_index BIGINT NOT NULL CHECK(slot_index BETWEEN 0 AND 351 OR (list_type=1 AND slot_index BETWEEN 352 AND 419)),
              item_uid BIGINT NOT NULL UNIQUE,
              CHECK((list_type=12 AND character_id IS NULL AND slot_index<240) OR (list_type=45 AND character_id IS NULL AND slot_index<50) OR (list_type NOT IN(12,45) AND character_id IS NOT NULL AND (list_type<>2 OR slot_index<264))),
              CHECK(list_type<>1 OR slot_index<420),
              CHECK(list_type<>7 OR slot_index<240),
              CHECK(list_type<>38 OR slot_index<98),
              UNIQUE(character_id,list_type,slot_index),
              FOREIGN KEY(account,owner_character_id,item_uid) REFERENCES character_inventory_items(account,owner_character_id,item_uid) ON DELETE CASCADE,
              __r95_shared_list BIGINT GENERATED ALWAYS AS (CASE WHEN list_type IN(12,45) THEN list_type ELSE NULL END) PERSISTENT,
              UNIQUE KEY account_shared_slot(account,__r95_shared_list,slot_index)
            ) ENGINE=InnoDB
            """),
        ("character_skill_switch_inventory_items","5e10191d623885be8eaaa6f93a7a2cc9b7659a2e1b951a2f202837f6c00a0779","character_id,equipment_part,item_uid,item_id",2,2,"", """
            CREATE TABLE character_skill_switch_inventory_items(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              equipment_part BIGINT NOT NULL CHECK(equipment_part BETWEEN 0 AND 35),
              item_uid BIGINT NOT NULL CHECK(item_uid>0),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              PRIMARY KEY(character_id,equipment_part),
              UNIQUE(character_id,item_uid),
              FOREIGN KEY(character_id) REFERENCES character_skill_switch_inventory(character_id) ON DELETE CASCADE,
              FOREIGN KEY(item_uid) REFERENCES character_inventory_items(item_uid) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_title_book_slots","f0eb461233caabc92ef474504686b89de551fc791762e9481b4633e6c634b8b6","character_id,account,list_type,slot_index,item_uid",5,2,"", """
            CREATE TABLE character_title_book_slots(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              list_type BIGINT NOT NULL CHECK(list_type BETWEEN 18 AND 22),
              slot_index BIGINT NOT NULL CHECK(slot_index BETWEEN 0 AND 255),
              item_uid BIGINT NOT NULL UNIQUE,
              PRIMARY KEY(character_id,list_type,slot_index),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(account,character_id,item_uid) REFERENCES character_inventory_items(account,owner_character_id,item_uid) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_appearance","d5cf0a68f97fc9f4438e640086c78433443b021ab7e3a0e42d2561232eeed361","guild_id,mark,aura_mark,aura_frame",1,0,"guild_id", """
            CREATE TABLE guild_appearance(
              guild_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              mark BIGINT NOT NULL DEFAULT 0 CHECK(mark BETWEEN 0 AND 4294967295),
              aura_mark BIGINT NOT NULL DEFAULT 4294967295 CHECK(aura_mark BETWEEN 0 AND 4294967295),
              aura_frame BIGINT NOT NULL DEFAULT 4294967295 CHECK(aura_frame BETWEEN 0 AND 4294967295),
              CHECK((aura_mark=4294967295)=(aura_frame=4294967295)),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_cargo_state","f8997b7afab8ade63ce7c90cdd634e321b359421cc10a6c6bbe4b9de19b8fefd","guild_id,revision,capacity",1,0,"guild_id", """
            CREATE TABLE guild_cargo_state(
              guild_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0),
              capacity BIGINT NOT NULL DEFAULT 8 CHECK(capacity BETWEEN 8 AND 56),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_members","6a95aebd98027e58f6c81febb5aa8ab2302633f7b1e2f5286653b11504058ace","guild_id,character_id,grade,contribution,member_memo,joined_at_unix,last_login_unix",2,3,"", """
            CREATE TABLE guild_members(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              character_id BIGINT NOT NULL UNIQUE CHECK(character_id>0),
              grade BIGINT NOT NULL DEFAULT 0 CHECK(grade BETWEEN 0 AND 255),
              contribution BIGINT NOT NULL DEFAULT 0 CHECK(contribution BETWEEN 0 AND 2147483647),
              member_memo LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              joined_at_unix BIGINT NOT NULL CHECK(joined_at_unix>=0),
              last_login_unix BIGINT NOT NULL DEFAULT 0 CHECK(last_login_unix>=0),
              PRIMARY KEY(guild_id,character_id),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE,
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("inventory_avatar_details","d32709d08ebe8e4e865094938d318bd8d02fe1e35e34685b209f2cb7a8dce9aa","item_uid,detail",1,0,"item_uid", """
            CREATE TABLE inventory_avatar_details(
              item_uid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              detail LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(detail) AND JSON_TYPE(detail)='OBJECT'),
              FOREIGN KEY(item_uid) REFERENCES character_inventory_items(item_uid) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("inventory_creature_details","e320e75fadb8cf6588c7576527b97b001c0c9f5344b6b7c0d2822b922cac87f3","item_uid,detail",1,0,"item_uid", """
            CREATE TABLE inventory_creature_details(
              item_uid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              detail LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(detail) AND JSON_TYPE(detail)='OBJECT'),
              FOREIGN KEY(item_uid) REFERENCES character_inventory_items(item_uid) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("mailbox_attachments","51513011c072320ed4e29c73a7f03186fa718a14f32881499f3b943b3dca1415","attachment_id,mail_id,ordinal,item_uid,source_uid,source_list,source_slot,claimed",2,2,"attachment_id", """
            CREATE TABLE mailbox_attachments(
              attachment_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              mail_id BIGINT NOT NULL,
              ordinal BIGINT NOT NULL CHECK(ordinal BETWEEN 0 AND 9),
              item_uid BIGINT UNIQUE,
              source_uid BIGINT NOT NULL CHECK(source_uid>=0),
              source_list BIGINT NOT NULL,
              source_slot BIGINT NOT NULL,
              claimed BIGINT NOT NULL DEFAULT 0 CHECK(claimed IN (0,1)),
              UNIQUE(mail_id,ordinal),
              CHECK((claimed=0 AND item_uid IS NOT NULL) OR (claimed=1 AND item_uid IS NULL)),
              FOREIGN KEY(mail_id) REFERENCES mailbox_messages(mail_id),
              FOREIGN KEY(item_uid) REFERENCES character_inventory_items(item_uid)
            ) ENGINE=InnoDB
            """),
        ("marriage_active_members","ef99f8d154da80c1c23d48f75b808a71ea8929be87a90153d0746b0839d1324b","character_id,marriage_id",2,1,"character_id", """
            CREATE TABLE marriage_active_members(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              marriage_id VARCHAR(764) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              FOREIGN KEY(character_id) REFERENCES characters(id),
              FOREIGN KEY(marriage_id) REFERENCES marriage_records(marriage_id)
            ) ENGINE=InnoDB
            """),
        ("guild_cargo_slots","04eed61a5c4237ccab33522ca08922d2bfbe57c87f79cad87ca197c7aa56e415","guild_id,slot_index,item_uid,account,owner_character_id",4,2,"", """
            CREATE TABLE guild_cargo_slots(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              slot_index BIGINT NOT NULL CHECK(slot_index BETWEEN 0 AND 55),
              item_uid BIGINT NOT NULL UNIQUE,
              account VARBINARY(192) GENERATED ALWAYS AS (CONCAT('guild:',guild_id)) PERSISTENT,
              owner_character_id BIGINT NOT NULL DEFAULT 0 CHECK(owner_character_id=0),
              PRIMARY KEY(guild_id,slot_index),
              FOREIGN KEY(account,owner_character_id,item_uid) REFERENCES character_inventory_items(account,owner_character_id,item_uid) ON DELETE RESTRICT,
              FOREIGN KEY(guild_id) REFERENCES guild_cargo_state(guild_id) ON DELETE RESTRICT
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Indexes =>
    [
        """
        CREATE INDEX guild_members_grade ON guild_members(guild_id,grade)
        """,
        """
        CREATE INDEX mailbox_inbox ON mailbox_messages(recipient_id,state,created_at,mail_id)
        """,
        """
        CREATE INDEX marriage_active_relation ON marriage_active_members(marriage_id)
        """,
        """
        CREATE INDEX marriage_first_history ON marriage_records(first_id,created_at DESC,marriage_id)
        """,
        """
        CREATE INDEX marriage_second_history ON marriage_records(second_id,created_at DESC,marriage_id)
        """,
    ];
    internal static string[] Triggers =>
    [
        """
        CREATE TRIGGER read_guilds_insert AFTER INSERT ON guilds FOR EACH ROW BEGIN IF NOT (NEW.guild_id BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_guilds_update BEFORE UPDATE ON guilds FOR EACH ROW BEGIN IF NOT (NEW.guild_id BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_mailbox_messages_insert AFTER INSERT ON mailbox_messages FOR EACH ROW BEGIN IF NOT (NEW.mail_id BETWEEN 1 AND 1073741823) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_mailbox_messages_update BEFORE UPDATE ON mailbox_messages FOR EACH ROW BEGIN IF NOT (NEW.mail_id BETWEEN 1 AND 1073741823) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_inventory_avatar_details_insert AFTER INSERT ON inventory_avatar_details FOR EACH ROW BEGIN IF NOT (NEW.item_uid BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_inventory_avatar_details_update BEFORE UPDATE ON inventory_avatar_details FOR EACH ROW BEGIN IF NOT (NEW.item_uid BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_inventory_creature_details_insert AFTER INSERT ON inventory_creature_details FOR EACH ROW BEGIN IF NOT (NEW.item_uid BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_inventory_creature_details_update BEFORE UPDATE ON inventory_creature_details FOR EACH ROW BEGIN IF NOT (NEW.item_uid BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_mailbox_attachments_insert AFTER INSERT ON mailbox_attachments FOR EACH ROW BEGIN IF NOT (NEW.attachment_id BETWEEN 1 AND 1073741823) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_mailbox_attachments_update BEFORE UPDATE ON mailbox_attachments FOR EACH ROW BEGIN IF NOT (NEW.attachment_id BETWEEN 1 AND 1073741823) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER inventory_version_character_inventory_items_insert AFTER INSERT ON character_inventory_items FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=NEW.character_id AND account=NEW.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (NEW.character_id IS NULL AND account=NEW.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_inventory_items_update AFTER UPDATE ON character_inventory_items FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=OLD.character_id AND account=OLD.account) OR (id=NEW.character_id AND account=NEW.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (OLD.character_id IS NULL AND account=OLD.account) OR (NEW.character_id IS NULL AND account=NEW.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_inventory_items_delete AFTER DELETE ON character_inventory_items FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=OLD.character_id AND account=OLD.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (OLD.character_id IS NULL AND account=OLD.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_inventory_slots_insert AFTER INSERT ON character_inventory_slots FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=NEW.character_id AND account=NEW.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (NEW.character_id IS NULL AND account=NEW.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_inventory_slots_update AFTER UPDATE ON character_inventory_slots FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=OLD.character_id AND account=OLD.account) OR (id=NEW.character_id AND account=NEW.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (OLD.character_id IS NULL AND account=OLD.account) OR (NEW.character_id IS NULL AND account=NEW.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_inventory_slots_delete AFTER DELETE ON character_inventory_slots FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=OLD.character_id AND account=OLD.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (OLD.character_id IS NULL AND account=OLD.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_title_book_slots_insert AFTER INSERT ON character_title_book_slots FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=NEW.character_id AND account=NEW.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (NEW.character_id IS NULL AND account=NEW.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_title_book_slots_update AFTER UPDATE ON character_title_book_slots FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=OLD.character_id AND account=OLD.account) OR (id=NEW.character_id AND account=NEW.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (OLD.character_id IS NULL AND account=OLD.account) OR (NEW.character_id IS NULL AND account=NEW.account); END
        """,
        """
        CREATE TRIGGER inventory_version_character_title_book_slots_delete AFTER DELETE ON character_title_book_slots FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id=OLD.character_id AND account=OLD.account); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE (OLD.character_id IS NULL AND account=OLD.account); END
        """,
        """
        CREATE TRIGGER inventory_version_inventory_avatar_details_insert AFTER INSERT ON inventory_avatar_details FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(NEW.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(NEW.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_inventory_avatar_details_update AFTER UPDATE ON inventory_avatar_details FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(OLD.item_uid,NEW.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(OLD.item_uid,NEW.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_inventory_avatar_details_delete AFTER DELETE ON inventory_avatar_details FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(OLD.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(OLD.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_inventory_creature_details_insert AFTER INSERT ON inventory_creature_details FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(NEW.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(NEW.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_inventory_creature_details_update AFTER UPDATE ON inventory_creature_details FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(OLD.item_uid,NEW.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(OLD.item_uid,NEW.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_inventory_creature_details_delete AFTER DELETE ON inventory_creature_details FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(OLD.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(OLD.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_mailbox_attachments_insert AFTER INSERT ON mailbox_attachments FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(NEW.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(NEW.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_mailbox_attachments_update AFTER UPDATE ON mailbox_attachments FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(OLD.item_uid,NEW.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(OLD.item_uid,NEW.item_uid)); END
        """,
        """
        CREATE TRIGGER inventory_version_mailbox_attachments_delete AFTER DELETE ON mailbox_attachments FOR EACH ROW BEGIN UPDATE characters SET inventory_items_revision=inventory_items_revision+1 WHERE (id,account) IN(SELECT character_id,account FROM character_inventory_items WHERE item_uid IN(OLD.item_uid)); UPDATE account_cargo SET inventory_items_revision=inventory_items_revision+1 WHERE account IN(SELECT account FROM character_inventory_items WHERE character_id IS NULL AND item_uid IN(OLD.item_uid)); END
        """,
        """
        CREATE TRIGGER position_character_inventory_slots_insert BEFORE INSERT ON character_inventory_slots FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_title_book_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM guild_cargo_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
        """
        CREATE TRIGGER position_character_inventory_slots_update BEFORE UPDATE ON character_inventory_slots FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_title_book_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM guild_cargo_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
        """
        CREATE TRIGGER position_character_title_book_slots_insert BEFORE INSERT ON character_title_book_slots FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_inventory_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM mailbox_attachments WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM guild_cargo_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
        """
        CREATE TRIGGER position_character_title_book_slots_update BEFORE UPDATE ON character_title_book_slots FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_inventory_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM mailbox_attachments WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM guild_cargo_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
        """
        CREATE TRIGGER position_mailbox_attachments_insert BEFORE INSERT ON mailbox_attachments FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_title_book_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM guild_cargo_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
        """
        CREATE TRIGGER position_mailbox_attachments_update BEFORE UPDATE ON mailbox_attachments FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_title_book_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM guild_cargo_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
        """
        CREATE TRIGGER position_guild_cargo_slots_insert BEFORE INSERT ON guild_cargo_slots FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_inventory_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM character_title_book_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM mailbox_attachments WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
        """
        CREATE TRIGGER position_guild_cargo_slots_update BEFORE UPDATE ON guild_cargo_slots FOR EACH ROW BEGIN DECLARE locked_uid BIGINT; DECLARE occupied BIGINT DEFAULT 0; SELECT item_uid INTO locked_uid FROM character_inventory_items WHERE item_uid=NEW.item_uid FOR UPDATE; SELECT COUNT(*) INTO occupied FROM character_inventory_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM character_title_book_slots WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; SELECT COUNT(*) INTO occupied FROM mailbox_attachments WHERE item_uid=NEW.item_uid FOR UPDATE; IF occupied<>0 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Item already occupies another container'; END IF; END
        """,
    ];
    internal static string[] Tables => [.. AccountWalletSchema.Tables, .. Sources.Select(s => s.Ddl), .. Indexes];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Concat(Triggers).Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
