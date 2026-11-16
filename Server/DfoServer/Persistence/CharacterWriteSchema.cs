using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

// 建角/保存/完整库存事务闭包；其余玩法与运行装配仍须迁移。
internal static class CharacterWriteSchema
{
    internal const int PhysicalRevision = 8;
    internal const string Scope = "character_write_inventory";
    internal const string SourceObjectsSha256 = "83823de53c3694d19017f0a0f4b6116ad29d00ad119a6c1774734bf9a534802e";
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Alias, string Ddl)[] Sources =
    [
        ("account_battle_pass_seasons","08163a4f376f0fdf57028d2d7e51cea984e5842bd617d88262dd3590af1af70f","account,season_key,total_experience,pass_type,revision",0,1,"", """
            CREATE TABLE account_battle_pass_seasons(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(TRIM(season_key),CHAR(0),1))>0),
              total_experience BIGINT NOT NULL DEFAULT 0 CHECK(total_experience>=0),
              pass_type BIGINT NOT NULL DEFAULT 0 CHECK(pass_type BETWEEN 0 AND 255),
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0),
              PRIMARY KEY(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_pcroom_claims","8e8863f417d6b1cb822d603c8a6faaa2961c9ecf090aace2d320dbb3652d3515","account,claim_day",1,1,"", """
            CREATE TABLE account_pcroom_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              claim_day BIGINT NOT NULL CHECK(claim_day>=0),
              FOREIGN KEY(account) REFERENCES accounts(account_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("account_pcroom_timepoint_claims","e5a8ca29a9c6ab6adb273f7fb3dcf1b92225448512f2b2717f58dee2af265302","account,kind,day,reward_index,recipient_id,mail_id,item_id,item_count,claimed_at",0,1,"", """
            CREATE TABLE account_pcroom_timepoint_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              kind BIGINT NOT NULL CHECK(kind IN(0,1)),
              day BIGINT NOT NULL CHECK((kind=0 AND day BETWEEN 10101 AND 99991231) OR (kind=1 AND day=0)),
              reward_index BIGINT NOT NULL CHECK(reward_index BETWEEN 0 AND 3),
              recipient_id BIGINT NOT NULL CHECK(recipient_id BETWEEN 1 AND 65535),
              mail_id BIGINT NOT NULL CHECK(mail_id>0),
              item_id BIGINT NOT NULL CHECK(item_id>0),
              item_count BIGINT NOT NULL CHECK(item_count>0),
              claimed_at BIGINT NOT NULL CHECK(claimed_at>=0),
              PRIMARY KEY(account,kind,day,reward_index)
            ) ENGINE=InnoDB
            """),
        ("account_pcroom_timepoint_days","464f9f822b47a4cc1fa61541b01cbefd82ac99bd7d37ae8d49c9b6e2f532b70f","account,day,elapsed_ms,qualified",0,1,"", """
            CREATE TABLE account_pcroom_timepoint_days(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day BETWEEN 10101 AND 99991231),
              elapsed_ms BIGINT NOT NULL CHECK(elapsed_ms>=0),
              qualified BIGINT NOT NULL CHECK(qualified IN(0,1)),
              PRIMARY KEY(account,day)
            ) ENGINE=InnoDB
            """),
        ("account_server_item_refills","cb3745687f4138ea79c5feaef6e82b5014e87a3348b5129db90b70c9acfa10d8","account,item_id,service_day,character_id,completed",0,1,"", """
            CREATE TABLE account_server_item_refills(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              item_id BIGINT NOT NULL CHECK(item_id>0),
              service_day BIGINT NOT NULL CHECK(service_day BETWEEN 1 AND 3652058),
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              completed BIGINT NOT NULL CHECK(completed IN (0,1)),
              PRIMARY KEY(account,item_id)
            ) ENGINE=InnoDB
            """),
        ("battle_pass_season_rules","d6403fc65161f5ce1fb34faf96a20f7b015a59d5d6d5c3df1ec6fad4c8f0a253","season_key,start_utc,end_utc,rules_json",0,1,"", """
            CREATE TABLE battle_pass_season_rules(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(TRIM(season_key),CHAR(0),1))>0),
              start_utc BIGINT NOT NULL CHECK(start_utc>=0),
              end_utc BIGINT NOT NULL CHECK(end_utc>start_utc),
              rules_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL
            ) ENGINE=InnoDB
            """),
        ("cargo_audit_log","1609b4f068d44d1c1825d2238b9c8f34bb5e1b3503d6202341e2e51162aba33a","audit_id,created_at,account,character_id,generation,action_name,personal_capacity_before,personal_capacity_after,account_capacity_before,account_capacity_after,account_gold_before,account_gold_after",0,0,"audit_id", """
            CREATE TABLE cargo_audit_log(
              audit_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              created_at LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT (DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m-%d %H:%i:%s')),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              generation BIGINT NOT NULL,
              action_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              personal_capacity_before BIGINT NOT NULL,
              personal_capacity_after BIGINT NOT NULL,
              account_capacity_before BIGINT NOT NULL,
              account_capacity_after BIGINT NOT NULL,
              account_gold_before BIGINT NOT NULL,
              account_gold_after BIGINT NOT NULL
            ) ENGINE=InnoDB
            """),
        ("cash_shop_promotion_rules","4ab0b66c2b8fec30aa72407391cdf980004e0c50c4d8b3127b30aa3fc076a2d8","campaign,period,realm,promotion_group,rules_version,rules_snapshot,rule_kind,carry_campaign,carry_period,carry_rules_version,carry_realm,carry_group,carry_rules_snapshot",0,2,"", """
            CREATE TABLE cash_shop_promotion_rules(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              campaign VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              period VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              realm VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              promotion_group VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              rules_version LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              rules_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(rules_snapshot)),
              rule_kind BIGINT NOT NULL DEFAULT 0 CHECK(rule_kind IN(0,1)),
              carry_campaign LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              carry_period LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              carry_rules_version LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              carry_realm LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              carry_group LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              carry_rules_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK((rule_kind=0 AND carry_campaign IS NULL AND carry_period IS NULL AND carry_rules_version IS NULL AND carry_realm IS NULL AND carry_group IS NULL AND carry_rules_snapshot IS NULL) OR (rule_kind=1 AND carry_campaign IS NOT NULL AND carry_period IS NOT NULL AND carry_rules_version IS NOT NULL AND carry_realm IS NOT NULL AND carry_group IS NOT NULL AND carry_rules_snapshot IS NOT NULL AND json_valid(carry_rules_snapshot) AND carry_campaign=campaign AND carry_realm=realm AND carry_group=promotion_group AND carry_period<>period)),
              PRIMARY KEY(campaign,period,realm,promotion_group)
            ) ENGINE=InnoDB
            """),
        ("character_adventure_credits","9652fbf074fa0bbd4bdc505388a2887be43ceb4c936ee3a46f17a5fbe1367462","character_id,account,baseline_experience,position_experience",2,0,"character_id", """
            CREATE TABLE character_adventure_credits(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              baseline_experience BIGINT NOT NULL CHECK(baseline_experience>=0),
              position_experience BIGINT NOT NULL CHECK(position_experience>=0),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_guild_hongbao_purchases","65f3fb4b60a60e1bd1c17d7de913f706882c35355b4fdcfe37d309eb8470094b","character_id,day_start_unix,cera",1,1,"", """
            CREATE TABLE character_guild_hongbao_purchases(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              day_start_unix BIGINT NOT NULL CHECK(day_start_unix>=0),
              cera BIGINT NOT NULL CHECK(cera BETWEEN 1 AND 2147483647),
              PRIMARY KEY(character_id,day_start_unix),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_pcroom_claims","738ad619868516181e02a65f283bb57308a65e338367ed035e077d9156d3e0f7","character_id,account,claim_day",2,0,"character_id", """
            CREATE TABLE character_pcroom_claims(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              claim_day BIGINT NOT NULL CHECK(claim_day>=0),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_rename_pending","86484fc1ed4055a56e031c98e2b31c8b5338f5205edba3ed9c0e251c9f4db2ef","character_id,account,source_uid",2,0,"", """
            CREATE TABLE character_rename_pending(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              source_uid BIGINT NOT NULL CHECK(source_uid>=0),
              PRIMARY KEY(character_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("epic_piece_audit_log","61baffaf390179e3b9b6f8fe1a942b4e1b14a650521ed7a86f9e4db5086ff5dc","audit_id,created_at,account,character_id,generation,action_name,order_hash,piece_index,count_before,count_after",0,0,"audit_id", """
            CREATE TABLE epic_piece_audit_log(
              audit_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              created_at LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT (DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m-%d %H:%i:%s')),
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              generation BIGINT NOT NULL,
              action_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              order_hash LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              piece_index BIGINT NOT NULL CHECK(piece_index>=0),
              count_before BIGINT NOT NULL CHECK(count_before BETWEEN 0 AND 2147483647),
              count_after BIGINT NOT NULL CHECK(count_after BETWEEN 0 AND 2147483647)
            ) ENGINE=InnoDB
            """),
        ("mailbox_audit_log","f2125aa39c32b54d9d418c46d6fb98338054f953480700654889156656cc8252","audit_id,mail_id,account,character_id,generation,action_name,created_at,assets",1,0,"audit_id", """
            CREATE TABLE mailbox_audit_log(
              audit_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              mail_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL,
              generation BIGINT NOT NULL,
              action_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              created_at BIGINT NOT NULL,
              assets LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(assets)),
              FOREIGN KEY(mail_id) REFERENCES mailbox_messages(mail_id)
            ) ENGINE=InnoDB
            """),
        ("server_events","48729c23de54d0f76e7917eb26da63e7c65e2784fc93888cf6a8accb7523cb9f","event_id,revision,starts_at,ends_at,override_active",0,0,"event_id", """
            CREATE TABLE server_events(
              event_id BIGINT NOT NULL NOT NULL AUTO_INCREMENT PRIMARY KEY,
              revision BIGINT NOT NULL CHECK(revision>0),
              starts_at BIGINT,
              ends_at BIGINT,
              override_active BIGINT CHECK(override_active IS NULL OR override_active IN (0,1)),
              CHECK((starts_at IS NULL AND ends_at IS NULL) OR (starts_at IS NOT NULL AND ends_at IS NOT NULL AND starts_at>=0 AND ends_at>starts_at AND ends_at<=253402300799))
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_cera_consumption","eae6131704e6fa37f03a599d2e772d1e5ed3c84348468f2ac77e70bc3ea96182","account,season_key,total_cera,numerator_remainder",2,1,"", """
            CREATE TABLE account_battle_pass_cera_consumption(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              total_cera BIGINT NOT NULL DEFAULT 0 CHECK(total_cera>=0),
              numerator_remainder BIGINT NOT NULL DEFAULT 0 CHECK(numerator_remainder BETWEEN 0 AND 99),
              PRIMARY KEY(account,season_key),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_cera_orders","0c1a1e9b83280afcbcf584c5ccae1a10f7cede9f5ec0265b14a4bd46e8515f3a","account,season_key,order_id,recipient_character_id,cera,eligible_cera,experience,percentage,before_remainder,resulting_remainder,before_season_revision,resulting_season_revision,business_snapshot,committed_at",2,1,"", """
            CREATE TABLE account_battle_pass_cera_orders(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              order_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(order_id,CHAR(0),1))=32),
              recipient_character_id BIGINT NOT NULL,
              cera BIGINT NOT NULL CHECK(cera>0),
              eligible_cera BIGINT NOT NULL CHECK(eligible_cera BETWEEN 1 AND cera),
              experience BIGINT NOT NULL CHECK(experience>=0),
              percentage BIGINT NOT NULL CHECK(percentage BETWEEN 0 AND 65535),
              before_remainder BIGINT NOT NULL CHECK(before_remainder BETWEEN 0 AND 99),
              resulting_remainder BIGINT NOT NULL CHECK(resulting_remainder BETWEEN 0 AND 99),
              before_season_revision BIGINT NOT NULL CHECK(before_season_revision>=0),
              resulting_season_revision BIGINT NOT NULL CHECK(resulting_season_revision>before_season_revision),
              business_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(business_snapshot)),
              committed_at BIGINT NOT NULL CHECK(committed_at>=0),
              UNIQUE KEY __r95_source_key(account,season_key,order_id),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_claims","b55a0a8c22a52bdef78dae647ccbb35112786d8ebd76e9d97a794c6f9824018a","account,season_key,level,track,recipient_character_id",2,1,"", """
            CREATE TABLE account_battle_pass_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              level BIGINT NOT NULL CHECK(level BETWEEN 1 AND 80),
              track BIGINT NOT NULL CHECK(track BETWEEN 0 AND 1),
              recipient_character_id BIGINT NOT NULL,
              PRIMARY KEY(account,season_key,level,track),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_mission_claims","46dc2ee723ed9279f0b5e490e1511acfa122ec54a8811ccba7a25ce5d597d1a8","account,season_key,category,period_key,mission_id,experience,claimed_at,resulting_season_revision",2,1,"", """
            CREATE TABLE account_battle_pass_mission_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              category BIGINT NOT NULL CHECK(category BETWEEN 0 AND 2),
              period_key BIGINT NOT NULL CHECK(period_key>=0),
              mission_id BIGINT NOT NULL CHECK(mission_id BETWEEN 1 AND 65535),
              experience BIGINT NOT NULL CHECK(experience>0),
              claimed_at BIGINT NOT NULL CHECK(claimed_at>=0),
              resulting_season_revision BIGINT NOT NULL CHECK(resulting_season_revision>0),
              PRIMARY KEY(account,season_key,category,period_key,mission_id),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_mission_progress","e4e0921ab544470f3b71324f637e6902fae851b290005002d652c6a4fbafaf88","account,season_key,category,period_key,mission_id,current_count",2,1,"", """
            CREATE TABLE account_battle_pass_mission_progress(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              category BIGINT NOT NULL CHECK(category BETWEEN 0 AND 2),
              period_key BIGINT NOT NULL CHECK(period_key>=0),
              mission_id BIGINT NOT NULL CHECK(mission_id BETWEEN 1 AND 65535),
              current_count BIGINT NOT NULL CHECK(current_count>=0),
              PRIMARY KEY(account,season_key,category,period_key,mission_id),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_source_events","0b4a6a79c03e642d998e29fd463132997a6f02299616f562f8a79e57eb2ea078","account,source_kind,source_id,season_key,occurred_at",2,1,"", """
            CREATE TABLE account_battle_pass_source_events(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              source_kind LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              source_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(source_id,CHAR(0),1))=32),
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              occurred_at BIGINT NOT NULL CHECK(occurred_at>=0),
              UNIQUE KEY __r95_source_key(account,source_kind,source_id),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("cash_shop_promotion_progress","f9f8ad994ffb354e2046443e06728eba7e9f8725b31aeccf6c734231356d3944","account,campaign,period,realm,promotion_group,count,revision",4,1,"", """
            CREATE TABLE cash_shop_promotion_progress(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              campaign VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              period VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              realm VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              promotion_group VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              count BIGINT NOT NULL CHECK(count>=0),
              revision BIGINT NOT NULL CHECK(revision>=0),
              PRIMARY KEY(account,campaign,period,realm,promotion_group),
              FOREIGN KEY(campaign,period,realm,promotion_group) REFERENCES cash_shop_promotion_rules(campaign,period,realm,promotion_group)
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Indexes =>
    [
        """
        CREATE UNIQUE INDEX cash_shop_promotion_single_successor
            ON cash_shop_promotion_rules(carry_campaign,carry_period,carry_rules_version,carry_realm,carry_group)
        """,
    ];
    internal static string[] Triggers =>
    [
        """
        CREATE TRIGGER read_server_events_insert AFTER INSERT ON server_events FOR EACH ROW BEGIN IF NOT (NEW.event_id BETWEEN 1 AND 65535) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_server_events_update BEFORE UPDATE ON server_events FOR EACH ROW BEGIN IF NOT (NEW.event_id BETWEEN 1 AND 65535) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER promotion_rules_immutable_update BEFORE UPDATE ON cash_shop_promotion_rules FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Promotion rules are immutable'
        """,
        """
        CREATE TRIGGER promotion_rules_immutable_delete BEFORE DELETE ON cash_shop_promotion_rules FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Promotion rules are immutable'
        """,
        """
        CREATE TRIGGER promotion_valid_predecessor BEFORE INSERT ON cash_shop_promotion_rules FOR EACH ROW BEGIN IF NEW.rule_kind=1 AND NOT EXISTS(SELECT 1 FROM cash_shop_promotion_rules WHERE campaign=NEW.carry_campaign AND period=NEW.carry_period AND rules_version=NEW.carry_rules_version AND realm=NEW.carry_realm AND promotion_group=NEW.carry_group AND rules_snapshot=NEW.carry_rules_snapshot AND rule_kind=0) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Promotion predecessor must be frozen and exact'; END IF; END
        """,
    ];
    internal static string[] Tables => [.. CharacterReadSchema.Tables, .. Sources.Select(s => s.Ddl), .. Indexes];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Concat(CharacterReadSchema.Triggers).Concat(Triggers).Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
