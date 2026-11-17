using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

// 公会共享状态与事务依赖闭包；完整游戏运行装配仍须迁移。
internal static class GuildStorageSchema
{
    internal const int PhysicalRevision = 11;
    internal const string Scope = "guild_shared_transactions";
    internal const string SourceObjectsSha256 = "f23721f9e822ab96c20d77f6240304a0b044c42268a70b61cab2231394216505";
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Alias, string Ddl)[] Sources =
    [
        ("character_guild_npc_benefits","2dd3d1e602e8884e186119e100a6592894cbd08bcf45605d3aa04c9ddefb3fa2","character_id,guild_id,joined_at,effect,benefit_id,remaining,deadline,selected",2,1,"", """
            CREATE TABLE character_guild_npc_benefits(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              joined_at BIGINT NOT NULL CHECK(joined_at>=0),
              effect LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              benefit_id BIGINT NOT NULL CHECK(benefit_id>0),
              remaining BIGINT NOT NULL CHECK(remaining BETWEEN 0 AND 32767),
              deadline BIGINT NOT NULL CHECK(deadline BETWEEN 0 AND 2147483647),
              selected BIGINT NOT NULL DEFAULT 0 CHECK(selected IN(0,1)),
              PRIMARY KEY(character_id,guild_id,joined_at,benefit_id),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE,
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_guild_npc_craft_weeks","d8fb38b38edab87debbcd694633cbe6c466ff6bb04aeaf9889bae4fa4aa93972","character_id,npc_id,week_start,craft_id",1,1,"", """
            CREATE TABLE character_guild_npc_craft_weeks(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              npc_id BIGINT NOT NULL CHECK(npc_id=400001061),
              week_start BIGINT NOT NULL CHECK(week_start BETWEEN 1 AND 2147483647),
              craft_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(craft_id,CHAR(0),1))=64),
              PRIMARY KEY(character_id,npc_id,week_start),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_guild_npc_item_crafts","7e9e85e80dea14ef0dbde21e98e9ef0be94ded0faef512d4976c87dcdef3c6ba","craft_id,character_id,guild_id,joined_at,npc_id,benefit_id,deadline,item_core,state,mail_id",1,3,"", """
            CREATE TABLE character_guild_npc_item_crafts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              craft_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(craft_id,CHAR(0),1))=64),
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              joined_at BIGINT NOT NULL CHECK(joined_at>=0),
              npc_id BIGINT NOT NULL CHECK(npc_id IN(400001065,400001061)),
              benefit_id BIGINT NOT NULL CHECK(benefit_id>0),
              deadline BIGINT NOT NULL CHECK(deadline BETWEEN 1 AND 2147483647),
              item_core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(item_core)),
              state BIGINT NOT NULL DEFAULT 0 CHECK(state IN(0,1,2)),
              mail_id BIGINT NOT NULL DEFAULT 0 CHECK(mail_id>=0),
              CHECK((state=1 AND mail_id>0) OR (state IN(0,2) AND mail_id=0)),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE,
              __r95_active_npc BIGINT GENERATED ALWAYS AS (CASE WHEN state=0 THEN npc_id ELSE NULL END) PERSISTENT
            ) ENGINE=InnoDB
            """),
        ("guild_applications","621bda9f2cf3cff13c8b26c5b2269cd591ea28dd5e4a685034dd55adfa48bccf","guild_id,character_id,message,region,created_at_unix",2,2,"", """
            CREATE TABLE guild_applications(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              character_id BIGINT NOT NULL,
              message LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              region BIGINT NOT NULL CHECK(region BETWEEN 0 AND 249),
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix>=0),
              PRIMARY KEY(guild_id,character_id),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE,
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_attendance","190eed821ac05017d42a5fcd68310594f201e28b64dee2013824d4df28f35586","character_id,guild_id,joined_at_unix,business_day_unix,observed_at_unix",2,1,"", """
            CREATE TABLE guild_attendance(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              joined_at_unix BIGINT NOT NULL CHECK(joined_at_unix>=0),
              business_day_unix BIGINT NOT NULL,
              observed_at_unix BIGINT NOT NULL CHECK(observed_at_unix>0 AND observed_at_unix>=joined_at_unix),
              PRIMARY KEY(guild_id,business_day_unix,character_id,joined_at_unix),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE,
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_cargo_history","4e5ab23c272d6fe0c902673082292407c4ba574ec75c57ec186e8a37a7b0082c","id,guild_id,created_at_unix,kind,name,item_core,moved_count",1,1,"id", """
            CREATE TABLE guild_cargo_history(
              id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              guild_id BIGINT NOT NULL,
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix BETWEEN 0 AND 4294967295),
              kind BIGINT NOT NULL CHECK(kind IN(1,2)),
              name LONGBLOB NOT NULL,
              item_core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(item_core)),
              moved_count BIGINT NOT NULL CHECK(moved_count>0),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_cargo_receipts","ec3b69edc40b3698042b76711b973c41d158fae4331a4d896c9c75d1e3866a87","request_id,fingerprint,account,character_id,guild_id,revision,destination_slot,created_at_unix",0,1,"", """
            CREATE TABLE guild_cargo_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64 AND SUBSTRING_INDEX(request_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9A-Fa-f]'),
              fingerprint LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(fingerprint,CHAR(0),1))=64),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              revision BIGINT NOT NULL CHECK(revision>0),
              destination_slot BIGINT NOT NULL CHECK(destination_slot>=0),
              created_at_unix BIGINT NOT NULL
            ) ENGINE=InnoDB
            """),
        ("guild_contribution_settlements","dce001abe8cf129e77d3276bdf79637c0323efb6cea3f32ec0d56e13cf7161e6","guild_id,character_id,joined_at_unix,week_start_unix,points,coins,settled_at_unix",2,1,"", """
            CREATE TABLE guild_contribution_settlements(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              character_id BIGINT NOT NULL,
              joined_at_unix BIGINT NOT NULL CHECK(joined_at_unix>=0),
              week_start_unix BIGINT NOT NULL,
              points BIGINT NOT NULL CHECK(points>0),
              coins BIGINT NOT NULL CHECK(coins>0),
              settled_at_unix BIGINT NOT NULL CHECK(settled_at_unix>0),
              PRIMARY KEY(guild_id,character_id,joined_at_unix,week_start_unix),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE,
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_dungeon_scroll_receipts","42f2771b9ea2326658bab3fefdf8864b6287c4ba30f8c4f5a9c50237d702e406","request_id,account,character_id,guild_id,joined_at_unix,source_uid,source_slot,item_id,dungeon_id,increment,before_clears,after_clears,before_units,after_units,created_at_unix",0,1,"", """
            CREATE TABLE guild_dungeon_scroll_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL CHECK(guild_id>0),
              joined_at_unix BIGINT NOT NULL CHECK(joined_at_unix>=0),
              source_uid BIGINT NOT NULL CHECK(source_uid>0),
              source_slot BIGINT NOT NULL CHECK(source_slot>=0),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 1 AND 4294967295),
              increment BIGINT NOT NULL CHECK(increment>0),
              before_clears BIGINT NOT NULL CHECK(before_clears BETWEEN 0 AND 4294967295),
              after_clears BIGINT NOT NULL CHECK(after_clears BETWEEN 0 AND 4294967295),
              before_units BIGINT NOT NULL CHECK(before_units BETWEEN 0 AND 4294967295),
              after_units BIGINT NOT NULL CHECK(after_units BETWEEN 0 AND 4294967295),
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix BETWEEN 1 AND 2147483647),
              CHECK(after_clears>=before_clears),
              CHECK(after_units>=before_units)
            ) ENGINE=InnoDB
            """),
        ("guild_economy","fb578ea1fa706bb874162addfc1abc2bf38b94bf323dc1ad2482112bf2eacf5a","guild_id,member_limit",1,0,"guild_id", """
            CREATE TABLE guild_economy(
              guild_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              member_limit BIGINT NOT NULL DEFAULT 300 CHECK(member_limit IN (300,500,700,1000)),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_economy_receipts","4f4efe8a182aaa753fd437bb699b4643ce7dddd4c600324f69ab17b63c6ddf43","request_id,account,character_id,guild_id,operation,content_id,source_uid,source_slot,amount,created_at_unix",0,1,"", """
            CREATE TABLE guild_economy_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              operation BIGINT NOT NULL CHECK(operation IN (1,2)),
              content_id BIGINT NOT NULL,
              source_uid BIGINT NOT NULL DEFAULT 0,
              source_slot BIGINT NOT NULL DEFAULT 0,
              amount BIGINT NOT NULL CHECK(amount>0),
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix BETWEEN 1 AND 2147483647)
            ) ENGINE=InnoDB
            """),
        ("guild_growth_item_receipts","613b350ce54e44648d11f6adc2f2007d20137754d5a20e46f9fdca018bdd9130","request_id,account,character_id,guild_id,joined_at_unix,source_uid,source_slot,item_id,amount,before_experience,after_experience,before_level,after_level,created_at_unix",0,1,"", """
            CREATE TABLE guild_growth_item_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL CHECK(guild_id>0),
              joined_at_unix BIGINT NOT NULL CHECK(joined_at_unix>=0),
              source_uid BIGINT NOT NULL CHECK(source_uid>0),
              source_slot BIGINT NOT NULL CHECK(source_slot>=0),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              amount BIGINT NOT NULL CHECK(amount>0),
              before_experience BIGINT NOT NULL CHECK(before_experience BETWEEN 0 AND 4294967295),
              after_experience BIGINT NOT NULL CHECK(after_experience BETWEEN 0 AND 4294967295),
              before_level BIGINT NOT NULL CHECK(before_level BETWEEN 1 AND 10),
              after_level BIGINT NOT NULL CHECK(after_level BETWEEN 1 AND 10),
              created_at_unix BIGINT NOT NULL CHECK(created_at_unix BETWEEN 1 AND 2147483647),
              CHECK(after_experience=before_experience+amount)
            ) ENGINE=InnoDB
            """),
        ("guild_hongbao_records","15ec30df54aad44df1138622ce53b6d5c4bda23e4cfe29e7ff758fe6706eb382","record_id,guild_id,sender_account,sender_name,item_id,total,remaining,portions,taken,created_at,expires_at,refunded",0,2,"record_id", """
            CREATE TABLE guild_hongbao_records(
              record_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              guild_id BIGINT NOT NULL CHECK(guild_id>0),
              sender_account VARBINARY(192) NOT NULL,
              sender_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              item_id BIGINT NOT NULL CHECK(item_id>0),
              total BIGINT NOT NULL CHECK(total>0),
              remaining BIGINT NOT NULL CHECK(remaining BETWEEN 0 AND total),
              portions BIGINT NOT NULL CHECK(portions BETWEEN 5 AND 30),
              taken BIGINT NOT NULL CHECK(taken BETWEEN 0 AND portions),
              created_at BIGINT NOT NULL CHECK(created_at>0),
              expires_at BIGINT NOT NULL CHECK(expires_at>created_at),
              refunded BIGINT NOT NULL DEFAULT 0 CHECK(refunded IN(0,1))
            ) ENGINE=InnoDB
            """),
        ("guild_membership_cooldowns","d239ac4c383ab5c716952544b36ba47484b3e2abbbe0c5d3fa2258f41014628a","character_id,until_unix",1,0,"character_id", """
            CREATE TABLE guild_membership_cooldowns(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              until_unix BIGINT NOT NULL CHECK(until_unix>=0),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_npc_common_benefits","52ebea4e2375f0d21297f08d4cebb438128d75fa635f2555de4454814239ebda","guild_id,effect,benefit_id,remaining,deadline",1,1,"", """
            CREATE TABLE guild_npc_common_benefits(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              guild_id BIGINT NOT NULL,
              effect LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              benefit_id BIGINT NOT NULL CHECK(benefit_id>0),
              remaining BIGINT NOT NULL CHECK(remaining BETWEEN 0 AND 32767),
              deadline BIGINT NOT NULL CHECK(deadline BETWEEN 1 AND 2147483647),
              UNIQUE KEY __r95_source_key(guild_id,effect),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_npc_craft_completions","4de6b3236bfe5bb172da0e194bc6fa61a1c720ae532b0ae2a7b88bbf4ce14167","craft_id,guild_id,benefit_id,reward_count,before_crystal,after_crystal,completed_at",0,1,"", """
            CREATE TABLE guild_npc_craft_completions(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              craft_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(craft_id,CHAR(0),1))=64),
              guild_id BIGINT NOT NULL,
              benefit_id BIGINT NOT NULL,
              reward_count BIGINT NOT NULL CHECK(reward_count>0),
              before_crystal BIGINT NOT NULL CHECK(before_crystal>=0),
              after_crystal BIGINT NOT NULL CHECK(after_crystal=before_crystal+reward_count),
              completed_at BIGINT NOT NULL CHECK(completed_at BETWEEN 1 AND 2147483647)
            ) ENGINE=InnoDB
            """),
        ("guild_npc_craft_receipts","dcfe13852659ed99c4e0aa854dcaed56fbee41322b38c62a113d81e26d409a62","request_id,account,character_id,guild_id,joined_at,action,benefit_id,craft_id,deadline",0,1,"", """
            CREATE TABLE guild_npc_craft_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              joined_at BIGINT NOT NULL,
              action BIGINT NOT NULL CHECK(action IN (4,5)),
              benefit_id BIGINT NOT NULL,
              craft_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(craft_id,CHAR(0),1))=64),
              deadline BIGINT NOT NULL CHECK(deadline BETWEEN 1 AND 2147483647)
            ) ENGINE=InnoDB
            """),
        ("guild_npc_crafts","0acd30d3342c5e429bf12deaccda267e200772bc39bc6c2a38db2b45e97ec20f","guild_id,npc_id,benefit_id,public_funds,reward_count,deadline,craft_id",1,2,"guild_id", """
            CREATE TABLE guild_npc_crafts(
              guild_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              npc_id BIGINT NOT NULL CHECK(npc_id=400001060),
              benefit_id BIGINT NOT NULL CHECK(benefit_id>0),
              public_funds BIGINT NOT NULL CHECK(public_funds>0),
              reward_count BIGINT NOT NULL CHECK(reward_count>0),
              deadline BIGINT NOT NULL CHECK(deadline BETWEEN 1 AND 2147483647),
              craft_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(craft_id,CHAR(0),1))=64),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_npc_progress","13dd5f1921e6014458196689f8a4aa9ad7806cbb000d2ed8bcc2d4f4a4ce35e0","guild_id,npc_id,level,upgrade_target,upgrade_until,contract_until",1,2,"", """
            CREATE TABLE guild_npc_progress(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              guild_id BIGINT NOT NULL,
              npc_id BIGINT NOT NULL,
              level BIGINT NOT NULL CHECK(level BETWEEN 1 AND 5),
              upgrade_target BIGINT NOT NULL DEFAULT 0 CHECK(upgrade_target BETWEEN 0 AND 5),
              upgrade_until BIGINT NOT NULL DEFAULT 0 CHECK(upgrade_until BETWEEN 0 AND 2147483647),
              contract_until BIGINT NOT NULL DEFAULT 0 CHECK(contract_until BETWEEN 0 AND 2147483647),
              PRIMARY KEY(guild_id,npc_id),
              CHECK((upgrade_target=0 AND upgrade_until=0) OR (upgrade_target=level+1 AND upgrade_until>0)),
              FOREIGN KEY(guild_id) REFERENCES guilds(guild_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("guild_npc_receipts","612c4a86c4493489c863ac7124ecd66c27254f1db559ead7b612c863188e5d65","request_id,account,character_id,guild_id,joined_at,npc_id,action,argument,deadline",0,1,"", """
            CREATE TABLE guild_npc_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              joined_at BIGINT NOT NULL,
              npc_id BIGINT NOT NULL,
              action BIGINT NOT NULL,
              argument BIGINT NOT NULL,
              deadline BIGINT NOT NULL
            ) ENGINE=InnoDB
            """),
        ("guild_ranking_months","d389b23b4972dfac1fd7145b9a2fa1e9cf5cce752fe7040cd831bb8dad9bfdae","month,observed_at,rule_version,entries",0,0,"month", """
            CREATE TABLE guild_ranking_months(
              month BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              observed_at BIGINT NOT NULL CHECK(observed_at>0),
              rule_version LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              entries LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(entries) AND JSON_TYPE(entries)='ARRAY')
            ) ENGINE=InnoDB
            """),
        ("guild_request_claims","bc1ffb59f000ab37e2c41fdae3021a82bee4bcbbcdc7fb1cedb11e48c90408f2","request_id,kind,account,character_id",0,1,"", """
            CREATE TABLE guild_request_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64),
              kind BIGINT NOT NULL CHECK(kind BETWEEN 1 AND 7),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL
            ) ENGINE=InnoDB
            """),
        ("guild_teleport_receipts","0c81e712fcf38708033d4c12930d1e117fe864e5ac242af708d19aefe8481b42","request_id,account,character_id,guild_id,joined_at_unix,participants,destination",0,1,"", """
            CREATE TABLE guild_teleport_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(request_id,CHAR(0),1))=64),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              guild_id BIGINT NOT NULL,
              joined_at_unix BIGINT NOT NULL,
              participants LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              destination LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL
            ) ENGINE=InnoDB
            """),
        ("guild_hongbao_claims","5fb0812e39be99cde7a309c3c247ffcb90b7298aa0af2253bf49c387b8144f36","record_id,account,character_id,name,level,amount,ordinal,day_start_unix,created_at",1,3,"", """
            CREATE TABLE guild_hongbao_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              record_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              name LONGBLOB NOT NULL,
              level BIGINT NOT NULL CHECK(level BETWEEN 1 AND 255),
              amount BIGINT NOT NULL CHECK(amount>0),
              ordinal BIGINT NOT NULL CHECK(ordinal BETWEEN 0 AND 29),
              day_start_unix BIGINT NOT NULL,
              created_at BIGINT NOT NULL CHECK(created_at>0),
              PRIMARY KEY(record_id,account),
              UNIQUE(record_id,ordinal),
              FOREIGN KEY(record_id) REFERENCES guild_hongbao_records(record_id)
            ) ENGINE=InnoDB
            """),
        ("guild_npc_training_receipts","4d25272ea4bbc1333f23020c624b8acf896d066d2e2ae44a055e28b880272bdc","request_id,selection",1,1,"", """
            CREATE TABLE guild_npc_training_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              request_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY,
              selection LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(selection) AND JSON_TYPE(selection)='ARRAY'),
              FOREIGN KEY(request_id) REFERENCES guild_npc_receipts(request_id)
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Indexes =>
    [
        """
        CREATE INDEX guild_applications_character ON guild_applications(character_id,guild_id)
        """,
        """
        CREATE INDEX guild_cargo_history_recent ON guild_cargo_history(guild_id,id DESC)
        """,
        """
        CREATE INDEX guild_hongbao_daily ON guild_hongbao_claims(account,day_start_unix)
        """,
        """
        CREATE INDEX guild_hongbao_list ON guild_hongbao_records(guild_id,expires_at,record_id)
        """,
        """
        CREATE INDEX guild_hongbao_refund ON guild_hongbao_records(sender_account,refunded,expires_at)
        """,
        """
        CREATE INDEX guild_npc_crafts_due ON guild_npc_crafts(deadline,guild_id)
        """,
        """
        CREATE INDEX guild_npc_due ON guild_npc_progress(upgrade_until)
        """,
        """
        CREATE UNIQUE INDEX guild_npc_item_craft_active ON character_guild_npc_item_crafts(character_id,__r95_active_npc)
        """,
        """
        CREATE INDEX guild_npc_item_craft_due ON character_guild_npc_item_crafts(state,deadline)
        """,
    ];
    internal static string[] Triggers =>
    [
        """
        CREATE TRIGGER read_guild_hongbao_records_insert AFTER INSERT ON guild_hongbao_records FOR EACH ROW BEGIN IF NOT (NEW.record_id BETWEEN 1 AND 4294967295) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_guild_hongbao_records_update BEFORE UPDATE ON guild_hongbao_records FOR EACH ROW BEGIN IF NOT (NEW.record_id BETWEEN 1 AND 4294967295) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_guild_ranking_months_insert AFTER INSERT ON guild_ranking_months FOR EACH ROW BEGIN IF NOT (NEW.month BETWEEN 190001 AND 999912) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_guild_ranking_months_update BEFORE UPDATE ON guild_ranking_months FOR EACH ROW BEGIN IF NOT (NEW.month BETWEEN 190001 AND 999912) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
    ];
    internal static string[] Tables => [.. CharacterTransferSchema.Tables, .. Sources.Select(s => s.Ddl), .. Indexes];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Concat(CharacterReadSchema.Triggers).Concat(CharacterWriteSchema.Triggers).Concat(CharacterGrowthSchema.Triggers).Concat(CharacterTransferSchema.Triggers).Concat(Triggers).Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
