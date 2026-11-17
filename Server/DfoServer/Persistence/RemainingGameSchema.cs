using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

// 完整215源表静态快照；完整游戏运行装配及其余玩法仍须迁移。
internal static class RemainingGameSchema
{
    internal const int PhysicalRevision = 12;
    internal const string Scope = "game_schema_snapshot";
    internal const string SourceObjectsSha256 = "3bb0ba9dd84ae69f3dd1cc9dc8434fa769d76502a45adfa5679435d924d4969f";
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Alias, string Ddl)[] Sources =
    [
        ("account_adventure_expeditions","be0ae7a0e2e99c65587e815b058fab9cb5a99a9a665c294743cd889358c48936","account,area,run_id,started,ends,reward,extra_reward,attributes",1,2,"", """
            CREATE TABLE account_adventure_expeditions(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              area BIGINT NOT NULL CHECK(area BETWEEN 1 AND 255),
              run_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(run_id,CHAR(0),1))=32),
              started BIGINT NOT NULL CHECK(started>=0),
              ends BIGINT NOT NULL CHECK(ends>started),
              reward BIGINT NOT NULL CHECK(reward BETWEEN 0 AND 4294967295),
              extra_reward BIGINT NOT NULL CHECK(extra_reward BETWEEN 0 AND 4294967295),
              attributes LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(attributes)),
              PRIMARY KEY(account,area),
              FOREIGN KEY(account) REFERENCES account_adventures(account)
            ) ENGINE=InnoDB
            """),
        ("account_adventure_receipts","b4225fdcca39821f306d93035621825104b81c98624e77123eda9e5ef04b5063","account,event_id,character_id,action,amount,before_revision,revision",3,1,"", """
            CREATE TABLE account_adventure_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              character_id BIGINT,
              action LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              amount BIGINT NOT NULL CHECK(amount>=0),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision>before_revision),
              PRIMARY KEY(account,event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(account) REFERENCES account_adventures(account)
            ) ENGINE=InnoDB
            """),
        ("account_adventure_representatives","8249577efa832dfd074f2a09a3a34a72bde7843b3c5186df1fb2737d97d452f4","account,job,grow,character_id",3,1,"", """
            CREATE TABLE account_adventure_representatives(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              job BIGINT NOT NULL CHECK(job BETWEEN 0 AND 15),
              grow BIGINT NOT NULL CHECK(grow BETWEEN 1 AND 15),
              character_id BIGINT,
              PRIMARY KEY(account,job,grow),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE,
              FOREIGN KEY(account) REFERENCES account_adventures(account)
            ) ENGINE=InnoDB
            """),
        ("account_adventure_weekly_config","86f9677473e75b058a02637e70f01e4630eb1eaa4a7ea2bcb5fe1c22e1f2f863","account,slots",1,1,"", """
            CREATE TABLE account_adventure_weekly_config(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) UNIQUE,
              slots LONGBLOB NOT NULL CHECK(OCTET_LENGTH(slots)=5),
              FOREIGN KEY(account) REFERENCES account_adventures(account)
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_certificate_orders","7aa62d3ffedc06de2bca33a08f35e1c47e01fe0c2d8654afd04bc6f3cfd71e10","account,season_key,order_id,commodity_id,item_id,cera,recipient_character_id,before_season_revision,resulting_season_revision,business_snapshot,committed_at",2,2,"", """
            CREATE TABLE account_battle_pass_certificate_orders(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              order_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(order_id,CHAR(0),1))=32),
              commodity_id BIGINT NOT NULL CHECK(commodity_id=105659),
              item_id BIGINT NOT NULL CHECK(item_id=490705043),
              cera BIGINT NOT NULL CHECK(cera=4900),
              recipient_character_id BIGINT NOT NULL,
              before_season_revision BIGINT NOT NULL CHECK(before_season_revision>=0),
              resulting_season_revision BIGINT NOT NULL CHECK(resulting_season_revision>before_season_revision),
              business_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(business_snapshot)),
              committed_at BIGINT NOT NULL CHECK(committed_at>=0),
              PRIMARY KEY(account,season_key),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_battle_pass_deluxe_orders","99650cd3490bf7f4c7e19c5680599462a3816eb2c7b1eebbb7c72b3cb9d4862b","account,season_key,order_id,commodity_id,item_id,cera,recipient_character_id,before_season_revision,resulting_season_revision,before_total_experience,paid_total_experience,resulting_total_experience,business_snapshot,committed_at",2,2,"", """
            CREATE TABLE account_battle_pass_deluxe_orders(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              season_key VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              order_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(order_id,CHAR(0),1))=32),
              commodity_id BIGINT NOT NULL CHECK(commodity_id>0),
              item_id BIGINT NOT NULL CHECK(item_id=490705044),
              cera BIGINT NOT NULL CHECK(cera BETWEEN 1 AND 2147483647),
              recipient_character_id BIGINT NOT NULL,
              before_season_revision BIGINT NOT NULL CHECK(before_season_revision>=0),
              resulting_season_revision BIGINT NOT NULL CHECK(resulting_season_revision>before_season_revision),
              before_total_experience BIGINT NOT NULL CHECK(before_total_experience>=0),
              paid_total_experience BIGINT NOT NULL CHECK(paid_total_experience>=0),
              resulting_total_experience BIGINT NOT NULL CHECK(resulting_total_experience>=paid_total_experience),
              business_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(business_snapshot)),
              committed_at BIGINT NOT NULL CHECK(committed_at>=0),
              PRIMARY KEY(account,item_id),
              FOREIGN KEY(account,season_key) REFERENCES account_battle_pass_seasons(account,season_key)
            ) ENGINE=InnoDB
            """),
        ("account_card_memberships","b0290db90092536587a004029b9545c7e37bcb5fc69babc646e66c1839c39e7c","account,black_diamond_expires,gold_card_expires,revision",0,1,"", """
            CREATE TABLE account_card_memberships(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) UNIQUE,
              black_diamond_expires BIGINT NOT NULL DEFAULT 0 CHECK(black_diamond_expires>=0),
              gold_card_expires BIGINT NOT NULL DEFAULT 0 CHECK(gold_card_expires>=0),
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0)
            ) ENGINE=InnoDB
            """),
        ("account_chat_emoticons","6b5e154880cac678198482172be32f66b99fec451439675cf834591e12f02a36","account,emoticon_id,macro",1,1,"", """
            CREATE TABLE account_chat_emoticons(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              emoticon_id BIGINT NOT NULL CHECK(emoticon_id BETWEEN 1 AND 32767),
              macro LONGBLOB NOT NULL CHECK(OCTET_LENGTH(macro)<=259),
              PRIMARY KEY(account,emoticon_id),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_dungeon_incount","be7393ce85b3d224cecf125fd088af5fd57552ecd7d03010bf9ccf52d0527272","account,dungeon,period,used",0,1,"", """
            CREATE TABLE account_dungeon_incount(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              dungeon BIGINT NOT NULL,
              period BIGINT NOT NULL,
              used BIGINT NOT NULL CHECK(used BETWEEN 0 AND 1000000),
              PRIMARY KEY(account,dungeon)
            ) ENGINE=InnoDB
            """),
        ("account_dungeon_incount_extra","da56fb2105f530c10387a80e4654f6ff0ed526405503fe82abe008c27a1b5cea","account,dungeon,period,extra",1,1,"", """
            CREATE TABLE account_dungeon_incount_extra(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              dungeon BIGINT NOT NULL CHECK(dungeon>0),
              period BIGINT NOT NULL,
              extra BIGINT NOT NULL CHECK(extra BETWEEN 0 AND 1000000),
              PRIMARY KEY(account,dungeon),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_evildom_war_guides","87383fad9970e32ac3266e9bf3275ca8e43932916644e81349a4b5bc585c4e22","account,slot,week,character_id",1,2,"", """
            CREATE TABLE account_evildom_war_guides(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              slot BIGINT NOT NULL CHECK(slot BETWEEN 0 AND 1),
              week BIGINT NOT NULL CHECK(week>0),
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              PRIMARY KEY(account,slot),
              UNIQUE(account,character_id),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_fiendwar_guides","c792f94f26c2243f1a6a96ede21ab20d75f2d213505cf87f02d8ed389462a178","account,slot,week,entry_epoch,character_id",1,2,"", """
            CREATE TABLE account_fiendwar_guides(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              slot BIGINT NOT NULL CHECK(slot BETWEEN 0 AND 1),
              week BIGINT NOT NULL CHECK(week>0),
              entry_epoch BIGINT NOT NULL DEFAULT 0 CHECK(entry_epoch>=0),
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              PRIMARY KEY(account,week,entry_epoch,slot),
              UNIQUE(account,week,entry_epoch,character_id),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_hotkey_settings","c41cffb1565f92130515473b30c1b1bbe54ac32079718ff0f346415a6376a27a","account,profile,hotkeys",1,1,"", """
            CREATE TABLE account_hotkey_settings(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              profile BIGINT NOT NULL CHECK(profile IN (0,1)),
              hotkeys LONGBLOB NOT NULL CHECK(OCTET_LENGTH(hotkeys) BETWEEN 1 AND 1399),
              PRIMARY KEY(account,profile),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_imperial_arena_configuration","9693bd6252dec741296a149b6ff5dc468077f008cb74974e3be9e22e915154dc","account,revision,first,second",0,1,"", """
            CREATE TABLE account_imperial_arena_configuration(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL PRIMARY KEY,
              revision BIGINT NOT NULL CHECK(revision>0),
              first BIGINT NOT NULL CHECK(first BETWEEN 0 AND 65535),
              second BIGINT NOT NULL CHECK(second BETWEEN 0 AND 65535),
              CHECK((first=0 AND second=0) OR (first>0 AND second>0 AND first<>second))
            ) ENGINE=InnoDB
            """),
        ("account_imperial_arena_days","31684a34ac0f91b57c44c71ae8c50b741ccfbc9f43229d707da300c2b3fa7b02","account,day,mode,hard_round",0,1,"", """
            CREATE TABLE account_imperial_arena_days(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day>=20000101),
              mode BIGINT NOT NULL CHECK(mode IN(1,2)),
              hard_round BIGINT NOT NULL DEFAULT 0 CHECK(hard_round BETWEEN 0 AND 7),
              PRIMARY KEY(account,day)
            ) ENGINE=InnoDB
            """),
        ("account_pcroom_timepoint_segments","b468b0eb0081584e9539c45b2c2627f307186bb39ca958b0ffb6f680cb86452c","account,segment_id,day,total_ms",0,1,"", """
            CREATE TABLE account_pcroom_timepoint_segments(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              segment_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(segment_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(segment_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              day BIGINT NOT NULL CHECK(day BETWEEN 10101 AND 99991231),
              total_ms BIGINT NOT NULL CHECK(total_ms>=0),
              UNIQUE KEY __r95_source_key(account,segment_id,day)
            ) ENGINE=InnoDB
            """),
        ("account_pvp_total_teams","91d69500daaea8c0ad63737490c1933d6c580b8c736817aa2e20e60b883efdc0","account,team_id,revision,name,first_id,second_id,third_id",6,3,"", """
            CREATE TABLE account_pvp_total_teams(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL PRIMARY KEY,
              team_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(team_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(team_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND team_id<>'00000000000000000000000000000000'),
              revision BIGINT NOT NULL CHECK(revision>0),
              name LONGBLOB NOT NULL UNIQUE CHECK(CHAR_LENGTH(SUBSTRING_INDEX(CONVERT(name USING utf8mb4),CHAR(0),1)) BETWEEN 2 AND 12),
              first_id BIGINT,
              second_id BIGINT,
              third_id BIGINT,
              CHECK(first_id IS NULL OR second_id IS NULL OR first_id<>second_id),
              CHECK(first_id IS NULL OR third_id IS NULL OR first_id<>third_id),
              CHECK(second_id IS NULL OR third_id IS NULL OR second_id<>third_id),
              FOREIGN KEY(first_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(second_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(third_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("account_quick_chat","999250d08fbb1165e517ec27a96a1bdf758e48f6635267cdb6c5d979ba0c107f","account,bank,quick_chat",1,1,"", """
            CREATE TABLE account_quick_chat(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              bank BIGINT NOT NULL CHECK(bank IN (0,1)),
              quick_chat LONGBLOB NOT NULL CHECK(OCTET_LENGTH(quick_chat)=300),
              PRIMARY KEY(account,bank),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_raid_quota_epochs","d775f8b5ff84ea9350e6699c6abac1ca64b7a5cdcd433199cd34bf85e9f02e85","account,raid_type,entry_epoch,reward_epoch",1,1,"", """
            CREATE TABLE account_raid_quota_epochs(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              raid_type BIGINT NOT NULL CHECK(raid_type BETWEEN 0 AND 3),
              entry_epoch BIGINT NOT NULL DEFAULT 0 CHECK(entry_epoch>=0),
              reward_epoch BIGINT NOT NULL DEFAULT 0 CHECK(reward_epoch>=0),
              PRIMARY KEY(account,raid_type),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_recent_emoticons","d5de78e334e84bc6fc908bd2ee50aa8490174eb8e95c90e156e357c0d54ee6b8","account,entries",1,1,"", """
            CREATE TABLE account_recent_emoticons(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY NOT NULL,
              entries LONGBLOB NOT NULL CHECK(OCTET_LENGTH(entries)=72),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_returning_reward_claims","c2c5648ab569a3c090ccaec567b71bd3c060020261ead9ab70915c12a91ddc14","account,period_until,action,argument,day,recipient_id,item_id,item_count,claimed_at",0,1,"", """
            CREATE TABLE account_returning_reward_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              period_until BIGINT NOT NULL CHECK(period_until BETWEEN 1 AND 4294967295),
              action BIGINT NOT NULL CHECK(action IN (1,3,4)),
              argument BIGINT NOT NULL CHECK(argument BETWEEN 0 AND 100),
              day BIGINT NOT NULL,
              recipient_id BIGINT NOT NULL,
              item_id BIGINT NOT NULL CHECK(item_id>0),
              item_count BIGINT NOT NULL CHECK(item_count>0),
              claimed_at BIGINT NOT NULL,
              PRIMARY KEY(account,period_until,action,argument,day)
            ) ENGINE=InnoDB
            """),
        ("account_seen_notices","61e9273390fae07bd89362f3725af56ea78d23af633863829838d2db3442089b","account,notice_id",1,1,"", """
            CREATE TABLE account_seen_notices(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              notice_id BIGINT NOT NULL CHECK(notice_id BETWEEN 0 AND 127),
              PRIMARY KEY(account,notice_id),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_single_dungeon_bindings","6113cf7283f7b2b1673686bba47e052471e1a8b74f19e62f13ce3f23ddcd6878","account,group_id,period,character_id",1,1,"", """
            CREATE TABLE account_single_dungeon_bindings(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              group_id BIGINT NOT NULL CHECK(group_id IN(1,3)),
              period BIGINT NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              PRIMARY KEY(account,group_id,character_id),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_social_groups","02156e0b0e9a46c9a48ee7268f60c7894ba765d46f4c9b16940d14438693a22d","account,slot,icon,name",1,2,"", """
            CREATE TABLE account_social_groups(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              slot BIGINT NOT NULL CHECK(slot BETWEEN 0 AND 3),
              icon BIGINT NOT NULL CHECK(icon BETWEEN 0 AND 7),
              name LONGBLOB NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(CONVERT(name USING utf8mb4),CHAR(0),1)) BETWEEN 1 AND 10),
              PRIMARY KEY(account,slot),
              UNIQUE(account,name),
              FOREIGN KEY(account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_social_links","c8abc0cf91cb8d6e5245e3d1972d42e5c2edd7ca17f03f49560737093014437f","owner_account,target_account,created,memo,group_id",2,1,"", """
            CREATE TABLE account_social_links(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              owner_account VARBINARY(192) NOT NULL,
              target_account VARBINARY(192) NOT NULL,
              created BIGINT NOT NULL CHECK(created>=0),
              memo LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              group_id BIGINT NOT NULL DEFAULT 0 CHECK(group_id BETWEEN 0 AND 255),
              PRIMARY KEY(owner_account,target_account),
              CHECK(owner_account<>target_account),
              FOREIGN KEY(owner_account) REFERENCES accounts(account_id),
              FOREIGN KEY(target_account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_social_presence","3797a550ec2ef81ceec8e7e3a527a365476f9b9304fd2440c789058535d13225","account,last_seen_unix",1,1,"", """
            CREATE TABLE account_social_presence(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) PRIMARY KEY,
              last_seen_unix BIGINT NOT NULL CHECK(last_seen_unix>=0),
              FOREIGN KEY(account) REFERENCES accounts(account_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("account_social_requests","b17b5e306b6f167855568ea71ebe314dddd1653612c3da23c10a3d9d024e9927","source_account,target_account,message,created,memo,group_id",2,1,"", """
            CREATE TABLE account_social_requests(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              source_account VARBINARY(192) NOT NULL,
              target_account VARBINARY(192) NOT NULL,
              message LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              created BIGINT NOT NULL CHECK(created>=0),
              memo LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              group_id BIGINT NOT NULL DEFAULT 0 CHECK(group_id BETWEEN 0 AND 4),
              PRIMARY KEY(source_account,target_account),
              CHECK(source_account<>target_account),
              FOREIGN KEY(source_account) REFERENCES accounts(account_id),
              FOREIGN KEY(target_account) REFERENCES accounts(account_id)
            ) ENGINE=InnoDB
            """),
        ("account_strongway2019_rewards","bafb46de3420951e58d6138c9cdd94bbe282d4bdf0da3e777605cdffe4845252","account,instance_id,character_id,task_attempt,run_epoch,dungeon_id,bucket,day,week,created_at,reward_json,fact_json,mail_id",0,3,"", """
            CREATE TABLE account_strongway2019_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              run_epoch BIGINT NOT NULL CHECK(run_epoch>=0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id IN(5359,5363,5360)),
              bucket BIGINT NOT NULL CHECK(bucket IN(0,1)),
              day BIGINT NOT NULL CHECK(day>0),
              week BIGINT NOT NULL CHECK(week>0),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json) AND JSON_TYPE(reward_json)='OBJECT'),
              fact_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(fact_json) AND JSON_TYPE(fact_json)='OBJECT'),
              mail_id BIGINT NOT NULL CHECK(mail_id>=0),
              PRIMARY KEY(account,instance_id),
              UNIQUE(account,bucket,day),
              CHECK((bucket=0 AND dungeon_id IN(5359,5363)) OR (bucket=1 AND dungeon_id=5360))
            ) ENGINE=InnoDB
            """),
        ("account_tag_evildom_challenges","7a64293d4f7e7b34982563e6ae9fd5011eed8d7d778056dee68812eff0e19ad0","account,day,week,team_index,maze_ordinal,dungeon_id,instance_id,first,second,admitted_at,sequence,state",0,1,"", """
            CREATE TABLE account_tag_evildom_challenges(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day>0),
              week BIGINT NOT NULL CHECK(week>0),
              team_index BIGINT NOT NULL CHECK(team_index BETWEEN 0 AND 2),
              maze_ordinal BIGINT NOT NULL CHECK(maze_ordinal BETWEEN 0 AND 4),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id IN(9608,400000095)),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              first BIGINT NOT NULL CHECK(first BETWEEN 1 AND 65535),
              second BIGINT NOT NULL CHECK(second BETWEEN 1 AND 65535 AND second<>first),
              admitted_at BIGINT NOT NULL CHECK(admitted_at>=0),
              sequence BIGINT NOT NULL CHECK(sequence>0),
              state BIGINT NOT NULL CHECK(state BETWEEN 0 AND 2),
              PRIMARY KEY(account,day,team_index)
            ) ENGINE=InnoDB
            """),
        ("account_tag_evildom_clearances","7b4dcd5d00fb109329594ce3c7275e6ca736ed273fffdf78570c665eeb25cae6","receipt,account,day,week,first,second",0,1,"", """
            CREATE TABLE account_tag_evildom_clearances(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              receipt VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(receipt,CHAR(0),1))>0),
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day>0),
              week BIGINT NOT NULL CHECK(week>0),
              first BIGINT NOT NULL CHECK(first BETWEEN 1 AND 65535),
              second BIGINT NOT NULL CHECK(second BETWEEN 1 AND 65535 AND second<>first),
              PRIMARY KEY(account,receipt)
            ) ENGINE=InnoDB
            """),
        ("account_tag_evildom_configuration","239a0cc9288d0cefe4d2e9e4b1181da7bad3c8641807e31d5d69ec121c2ec3ef","account,revision,selected_team,first0,second0,first1,second1,first2,second2",0,1,"", """
            CREATE TABLE account_tag_evildom_configuration(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) UNIQUE,
              revision BIGINT NOT NULL CHECK(revision>0),
              selected_team BIGINT NOT NULL CHECK(selected_team BETWEEN 0 AND 2),
              first0 BIGINT NOT NULL CHECK(first0 BETWEEN 0 AND 65535),
              second0 BIGINT NOT NULL CHECK(second0 BETWEEN 0 AND 65535),
              first1 BIGINT NOT NULL CHECK(first1 BETWEEN 0 AND 65535),
              second1 BIGINT NOT NULL CHECK(second1 BETWEEN 0 AND 65535),
              first2 BIGINT NOT NULL CHECK(first2 BETWEEN 0 AND 65535),
              second2 BIGINT NOT NULL CHECK(second2 BETWEEN 0 AND 65535),
              CHECK((first0=0 AND second0=0) OR (first0>0 AND second0>0 AND first0<>second0)),
              CHECK((first1=0 AND second1=0) OR (first1>0 AND second1>0 AND first1<>second1)),
              CHECK((first2=0 AND second2=0) OR (first2>0 AND second2>0 AND first2<>second2))
            ) ENGINE=InnoDB
            """),
        ("adventure_ledger_meta","6360f1f2acc46c9791abf61d4e5b92f20377de9846a1218e905c17a22522aaf3","key,value",0,1,"", """
            CREATE TABLE adventure_ledger_meta(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              `key` LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE,
              value LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL
            ) ENGINE=InnoDB
            """),
        ("cash_shop_promotion_orders","2aeb1c3512d6d3a1fe82371be138e09567f4db8167e6b85276e46104bb7613e8","order_id,account,recipient_id,campaign,period,realm,promotion_group,rules_version,business_snapshot,count,revision,mail_ids,committed_at",4,1,"", """
            CREATE TABLE cash_shop_promotion_orders(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              order_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(order_id,CHAR(0),1))=32),
              account VARBINARY(192) NOT NULL,
              recipient_id BIGINT NOT NULL CHECK(recipient_id BETWEEN 1 AND 65535),
              campaign VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              period VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              realm VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              promotion_group VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              rules_version LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              business_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(business_snapshot)),
              count BIGINT NOT NULL CHECK(count>=0),
              revision BIGINT NOT NULL CHECK(revision>0),
              mail_ids LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(mail_ids)),
              committed_at BIGINT NOT NULL CHECK(committed_at>=0),
              FOREIGN KEY(campaign,period,realm,promotion_group) REFERENCES cash_shop_promotion_rules(campaign,period,realm,promotion_group)
            ) ENGINE=InnoDB
            """),
        ("character_assault_daily","1a4ac7ac9e9c3028ab9040c786670b60a012931a82cb88d9cd581ebc482b1717","character_id,account,day,clear_count,hidden_count",2,0,"character_id", """
            CREATE TABLE character_assault_daily(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL,
              clear_count BIGINT NOT NULL CHECK(clear_count BETWEEN 0 AND 255),
              hidden_count BIGINT NOT NULL CHECK(hidden_count BETWEEN 0 AND 255),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_beast_dungeon_entries","995d4ffdf5624da1460c6c115fbb03b499ff59ecdc738887ce1efd929be0dda3","character_id,account,day,dungeon_id,used",2,1,"", """
            CREATE TABLE character_beast_dungeon_entries(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL CHECK(day>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 310 AND 314),
              used BIGINT NOT NULL CHECK(used BETWEEN 0 AND 2),
              PRIMARY KEY(character_id,day,dungeon_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_beast_dungeon_reservations","c883dc9b85ae8640ff9af2cd8c75fb14d8b6819fdf6493178a86506e11a9479f","character_id,account,instance_id,attempt,entry_epoch,day,dungeon_id,expected_used,state",2,2,"", """
            CREATE TABLE character_beast_dungeon_reservations(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              attempt BIGINT NOT NULL CHECK(attempt>0),
              entry_epoch BIGINT NOT NULL CHECK(entry_epoch>0),
              day BIGINT NOT NULL CHECK(day>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 310 AND 314),
              expected_used BIGINT NOT NULL CHECK(expected_used BETWEEN 0 AND 1),
              state BIGINT NOT NULL CHECK(state BETWEEN 0 AND 2),
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE,
              __r95_pending_character BIGINT GENERATED ALWAYS AS (CASE WHEN state=0 THEN character_id ELSE NULL END) PERSISTENT
            ) ENGINE=InnoDB
            """),
        ("character_beast_stage_rewards","c75bc784ec21990a8c6ac7180a4c61aae0e55a915ad96be5c2dc7633416ef088","character_id,account,instance_id,stage,event_id,map_id,monster_key,item_id",2,2,"", """
            CREATE TABLE character_beast_stage_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              stage BIGINT NOT NULL CHECK(stage BETWEEN 0 AND 5),
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32),
              map_id BIGINT NOT NULL,
              monster_key BIGINT NOT NULL CHECK(monster_key BETWEEN 1 AND 65535),
              item_id BIGINT NOT NULL,
              PRIMARY KEY(character_id,instance_id,stage),
              UNIQUE(character_id,event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_clear_reward_resets","609670161e14882c1d542fdb10e3bdbdb5e93cd1b16433e221839a0df759ff13","character_id,instance_id",2,1,"", """
            CREATE TABLE character_clear_reward_resets(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id,instance_id) REFERENCES character_dungeon_card_rewards(character_id,instance_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_client_settings","2ed9f488117f246050b370927a7f37adcb05652ea97af37a654677361516fc0f","character_id,account,character_options",2,0,"character_id", """
            CREATE TABLE character_client_settings(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              character_options LONGBLOB NOT NULL CHECK(OCTET_LENGTH(character_options)=512),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_crack_daily","02dc6a8a3ed56fcbd7e420522ddcb0a47e135ab33509d0aa4b43c72a17899c42","character_id,account,day,clear_count,daily_reward",2,0,"character_id", """
            CREATE TABLE character_crack_daily(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL,
              clear_count BIGINT NOT NULL CHECK(clear_count BETWEEN 0 AND 1000000),
              daily_reward BIGINT NOT NULL CHECK(daily_reward IN (0,1)),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_fatigue_receipts","87a431ce139f7a2c95256911d73ee8fa88ee136f5fa4af6a078f315232a5dcea","character_id,account,instance_id,task_attempt,map_id,epoch,generation,rule_id,before_revision,revision,before_state,after_state",2,2,"", """
            CREATE TABLE character_dungeon_fatigue_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              map_id BIGINT NOT NULL CHECK(map_id>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              generation BIGINT NOT NULL CHECK(generation>0),
              rule_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              before_state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(before_state) AND JSON_TYPE(before_state)='OBJECT'),
              after_state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(after_state) AND JSON_TYPE(after_state)='OBJECT'),
              PRIMARY KEY(character_id,instance_id,map_id),
              UNIQUE(character_id,task_attempt,map_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_incount","d16b3ea994f7eb03f63b369e1b7529dc8539bb7f5be1bc0336049905468de714","character_id,account,dungeon,day,daily_used,week,weekly_used",2,1,"", """
            CREATE TABLE character_dungeon_incount(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              dungeon BIGINT NOT NULL,
              day BIGINT NOT NULL,
              daily_used BIGINT NOT NULL CHECK(daily_used BETWEEN 0 AND 1000000),
              week BIGINT NOT NULL,
              weekly_used BIGINT NOT NULL CHECK(weekly_used BETWEEN 0 AND 1000000),
              PRIMARY KEY(character_id,dungeon),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_incount_extra","caff8e6fb177d875fdb46de886fd6975d8d8dd0c12a1747c5952a64d84a850ac","character_id,account,dungeon,day,daily_extra,week,weekly_extra",2,1,"", """
            CREATE TABLE character_dungeon_incount_extra(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              dungeon BIGINT NOT NULL CHECK(dungeon>0),
              day BIGINT NOT NULL,
              daily_extra BIGINT NOT NULL CHECK(daily_extra BETWEEN 0 AND 1000000),
              week BIGINT NOT NULL,
              weekly_extra BIGINT NOT NULL CHECK(weekly_extra BETWEEN 0 AND 1000000),
              PRIMARY KEY(character_id,dungeon),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_loot_receipts","6918e31fc6705fceb964a8df6e15d9e45de4315cd588017194790a33812c005e","character_id,account,event_id,instance_id,task_attempt,epoch,map_id,monster_key,rule_id,resource_source,ground_key,core,x,y,record_slot",4,2,"", """
            CREATE TABLE character_dungeon_loot_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              map_id BIGINT NOT NULL,
              monster_key BIGINT NOT NULL CHECK(monster_key BETWEEN 1 AND 65535),
              rule_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              resource_source LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              ground_key BIGINT CHECK(ground_key BETWEEN 1 AND 65535),
              core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(core IS NULL OR (json_valid(core) AND JSON_TYPE(core)='OBJECT')),
              x BIGINT CHECK(x BETWEEN 0 AND 65535),
              y BIGINT CHECK(y BETWEEN 0 AND 65535),
              record_slot BIGINT CHECK(record_slot BETWEEN -32768 AND 32767),
              CHECK((ground_key IS NULL AND core IS NULL AND x IS NULL AND y IS NULL AND record_slot IS NULL) OR (ground_key IS NOT NULL AND core IS NOT NULL AND x IS NOT NULL AND y IS NOT NULL AND record_slot IS NOT NULL)),
              PRIMARY KEY(character_id,event_id),
              UNIQUE(character_id,instance_id,ground_key),
              FOREIGN KEY(character_id,event_id) REFERENCES character_dungeon_growth_receipts(character_id,event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_passive_pickups","9c18b17f44d5b91eeef6f2177e42615aa78b2bb33c3ced964af0ab4ef815b682","character_id,account,ground_key,instance_id,task_attempt,epoch,picked_core,gold_amount,destination_slot,item_uid,after_core,currency_kind,amount,after_balance,account_revision,revision",2,1,"", """
            CREATE TABLE character_dungeon_passive_pickups(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              ground_key BIGINT NOT NULL CHECK(ground_key BETWEEN 1 AND 65535),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              picked_core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              gold_amount BIGINT NOT NULL CHECK(gold_amount>=0),
              destination_slot BIGINT,
              item_uid BIGINT,
              after_core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              currency_kind BIGINT,
              amount BIGINT NOT NULL CHECK(amount>0),
              after_balance BIGINT,
              account_revision BIGINT,
              revision BIGINT NOT NULL CHECK(revision>0),
              CHECK((picked_core IS NULL AND gold_amount>0) OR (picked_core IS NOT NULL AND json_valid(picked_core) AND JSON_TYPE(picked_core)='OBJECT' AND gold_amount=0)),
              CHECK((destination_slot IS NOT NULL AND item_uid IS NOT NULL AND destination_slot BETWEEN 0 AND 351 AND item_uid>0 AND after_core IS NOT NULL AND json_valid(after_core) AND JSON_TYPE(after_core)='OBJECT' AND currency_kind IS NULL AND after_balance IS NULL AND account_revision IS NULL) OR (destination_slot IS NULL AND item_uid IS NULL AND after_core IS NULL AND currency_kind IS NOT NULL AND currency_kind BETWEEN 0 AND 18 AND after_balance IS NOT NULL AND after_balance>=0 AND account_revision IS NOT NULL AND account_revision>=0)),
              PRIMARY KEY(character_id,instance_id,ground_key),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_reward_extra","12b311e94b17391152dabfaf7c781a8bddeaf5fd0674ecff47e86386bae4c633","character_id,account,kind,target,day,daily_extra,week,weekly_extra",2,1,"", """
            CREATE TABLE character_dungeon_reward_extra(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              kind BIGINT NOT NULL CHECK(kind IN(0,1)),
              target BIGINT NOT NULL CHECK(target>0),
              day BIGINT NOT NULL,
              daily_extra BIGINT NOT NULL CHECK(daily_extra BETWEEN 0 AND 1000000),
              week BIGINT NOT NULL,
              weekly_extra BIGINT NOT NULL CHECK(weekly_extra BETWEEN 0 AND 1000000),
              PRIMARY KEY(character_id,kind,target),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_tournament_rewards","40ab56f010b2453f67c7a633ee5f08e11b811fd3b6b35b9f649f359f0c88ef18","character_id,account,instance_id,plan_json,first_choice,second_choice,rewards_json,mail_id,revision",5,1,"", """
            CREATE TABLE character_dungeon_tournament_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              plan_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_json) AND JSON_TYPE(plan_json)='OBJECT'),
              first_choice BIGINT NOT NULL CHECK(first_choice BETWEEN 0 AND 1),
              second_choice BIGINT NOT NULL CHECK(second_choice BETWEEN 0 AND 1),
              rewards_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(rewards_json) AND JSON_TYPE(rewards_json)='ARRAY' AND JSON_LENGTH(rewards_json)=2),
              mail_id BIGINT,
              revision BIGINT NOT NULL CHECK(revision>=0),
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(character_id,instance_id) REFERENCES character_dungeon_settlement_receipts(character_id,instance_id),
              FOREIGN KEY(mail_id) REFERENCES mailbox_messages(mail_id)
            ) ENGINE=InnoDB
            """),
        ("character_evildom_war_hidden_rewards","ec850ab0ccbd2d2eb24fa07320578011856d729196725ca3ce54301e6a89bf90","character_id,account,battle_id,reward_json,mail_ids",2,1,"", """
            CREATE TABLE character_evildom_war_hidden_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              battle_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(battle_id,CHAR(0),1))=32),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json)),
              mail_ids LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(mail_ids)),
              PRIMARY KEY(character_id,battle_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_evildom_war_rewards","5f508569c66fa2069f806ae65aeeb70f3c4c4546557e2c452ba570c92b9841d4","character_id,account,battle_id,instance_id,task_attempt,dungeon_id,mode,created_at,reward_json,mail_ids,delivered",2,2,"", """
            CREATE TABLE character_evildom_war_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              battle_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(battle_id,CHAR(0),1))=32),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              mode BIGINT NOT NULL CHECK(mode BETWEEN 0 AND 2),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json)),
              mail_ids LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(mail_ids)),
              delivered BIGINT NOT NULL DEFAULT 0 CHECK(delivered IN(0,1)),
              PRIMARY KEY(character_id,battle_id),
              UNIQUE(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_fatigue_acceleration","f50b189e973a4ca6143b9d6f498bf0aed404dad206a4f709078ccc9380c2d30d","character_id,account,enabled",2,0,"character_id", """
            CREATE TABLE character_fatigue_acceleration(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              enabled BIGINT NOT NULL CHECK(enabled IN(0,1)),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_fiendwar_counter_stream","cc52041ede3db3a9cce0ddf3e62a7bffe0e9da224235c40c2ca3e70b17b11c09","character_id,account,stream,sequence",2,0,"character_id", """
            CREATE TABLE character_fiendwar_counter_stream(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              stream LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(stream,CHAR(0),1)) BETWEEN 1 AND 256),
              sequence BIGINT NOT NULL CHECK(sequence BETWEEN 1 AND 4294967295),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_gold_card_uses","e65f4942f0590ccfd11903b414c3b016b88eaaecfea063cb5b8f64379f90c892","character_id,account,service_day,used",2,1,"", """
            CREATE TABLE character_gold_card_uses(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              service_day BIGINT NOT NULL,
              used BIGINT NOT NULL CHECK(used BETWEEN 0 AND 10),
              PRIMARY KEY(character_id,service_day),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_growup_change","3307ff2a65f7a6feaede7bd64a73fe5220ff164cb150cc76056e6e7df48d1072","character_id,account,change_count",2,0,"character_id", """
            CREATE TABLE character_growup_change(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              change_count BIGINT NOT NULL CHECK(change_count BETWEEN 1 AND 127),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_hotkey_settings","8ccb395d0b20156afe01b156c9cdc575b2516a333a81a69a3382bfaea9b90c99","character_id,account,profile,hotkeys",2,1,"", """
            CREATE TABLE character_hotkey_settings(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              profile BIGINT NOT NULL CHECK(profile IN (0,1)),
              hotkeys LONGBLOB NOT NULL CHECK(OCTET_LENGTH(hotkeys) BETWEEN 1 AND 1399),
              PRIMARY KEY(character_id,profile),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_name_history","4b937b8d228adbf14a3e18f7cebbc3c1a1614f2c126f2fd0362128101787800a","character_id,account,revision,former_name,changed_at",2,1,"", """
            CREATE TABLE character_name_history(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              revision BIGINT NOT NULL CHECK(revision>=0),
              former_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              changed_at BIGINT NOT NULL CHECK(changed_at BETWEEN 0 AND 4294967295),
              PRIMARY KEY(character_id,revision),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_npc_bookmarks","a447c269b8c36cf4c7d47245ce20893393ee13f141faa616230588c51c4305ae","character_id,account,entries",2,0,"character_id", """
            CREATE TABLE character_npc_bookmarks(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              entries LONGBLOB NOT NULL CHECK(OCTET_LENGTH(entries)<=4096 AND OCTET_LENGTH(entries)%4=0),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_operation_hope_reward_receipts","295b00c548dac1af5bd504afe263b88328e3609933bd62c4f42a99e6d69db93d","character_id,account,instance_id,acceptance_id,task_attempt,maze_ordinal,quest_id,clear_epoch,generation,before_revision,revision,before_level,after_level,before_experience,requested_experience,after_experience,plan_snapshot,rewards,changed_items,created_at",2,2,"", """
            CREATE TABLE character_operation_hope_reward_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(instance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND instance_id<>'00000000000000000000000000000000'),
              acceptance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(acceptance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(acceptance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND acceptance_id<>'00000000000000000000000000000000'),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              maze_ordinal BIGINT NOT NULL CHECK(maze_ordinal>=0),
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),
              clear_epoch BIGINT NOT NULL CHECK(clear_epoch>0),
              generation BIGINT NOT NULL CHECK(generation>0),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              before_level BIGINT NOT NULL CHECK(before_level BETWEEN 1 AND 95),
              after_level BIGINT NOT NULL CHECK(after_level BETWEEN before_level AND 95),
              before_experience BIGINT NOT NULL CHECK(before_experience>=0),
              requested_experience BIGINT NOT NULL CHECK(requested_experience BETWEEN 0 AND 2147483647),
              after_experience BIGINT NOT NULL CHECK(after_experience>=before_experience AND after_experience<=before_experience+requested_experience),
              plan_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_snapshot) AND JSON_TYPE(plan_snapshot)='OBJECT'),
              rewards LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(rewards) AND JSON_TYPE(rewards)='ARRAY'),
              changed_items LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(changed_items) AND JSON_TYPE(changed_items)='ARRAY'),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              PRIMARY KEY(character_id,instance_id),
              UNIQUE(character_id,acceptance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_pvp_daily_missions","2ef0ec0fe2bf8bfa221e24a6f78d1779505f7110be2e8fc8104ca40b07aa933f","character_id,account,service_day,state_json",2,1,"", """
            CREATE TABLE character_pvp_daily_missions(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              service_day BIGINT NOT NULL CHECK(service_day BETWEEN 1 AND 3652058),
              state_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state_json) AND JSON_TYPE(state_json)='OBJECT'),
              PRIMARY KEY(character_id,service_day),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_pvp_mission_facts","73aaae4de3955061d8eff5db903972d88a5a4ce0fbc9ff854d5912f3fcb2f756","character_id,account,kind,job,parameter,instance_id",2,1,"", """
            CREATE TABLE character_pvp_mission_facts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              kind BIGINT NOT NULL CHECK(kind IN(0,1)),
              job BIGINT NOT NULL CHECK(job BETWEEN 0 AND 15),
              parameter BIGINT NOT NULL CHECK((kind=0 AND parameter BETWEEN 0 AND 11 OR kind=1 AND parameter BETWEEN 0 AND 2)),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(instance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND instance_id<>'00000000000000000000000000000000'),
              PRIMARY KEY(character_id,kind,job,parameter),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_pvp_mission_rewards","b943562f2f78bae7e93cd47aa9751e65a0791798b5ddefb8d61423c169db9626","character_id,account,mission_id,rewards_json",2,1,"", """
            CREATE TABLE character_pvp_mission_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              mission_id BIGINT NOT NULL CHECK(mission_id BETWEEN 1 AND 32767),
              rewards_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(rewards_json) AND JSON_TYPE(rewards_json)='ARRAY'),
              PRIMARY KEY(character_id,mission_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_quest_notify","2b732553753aa84ce64fe5890ca3e3f7069a34c67028779b6a99728bcb21027c","character_id,account,entries",2,0,"character_id", """
            CREATE TABLE character_quest_notify(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              entries LONGBLOB NOT NULL CHECK(OCTET_LENGTH(entries)=16),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_quest_special_reward_claims","1bbc05f5a32c826b248caf1eddc8eb224752ebcf9666edf5d7a979df7133eb94","character_id,quest_id,operation_id",2,1,"", """
            CREATE TABLE character_quest_special_reward_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),
              operation_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              PRIMARY KEY(character_id,quest_id),
              FOREIGN KEY(character_id,operation_id) REFERENCES character_quest_effect_receipts(character_id,operation_id)
            ) ENGINE=InnoDB
            """),
        ("character_raid_reward_receipts","e37a56587c5db6221876d018aee1bcdf134e9269f68935ad8d3e07230d94c989","character_id,account,instance_id,phase,kind,card,week_key,final_phase,plan_json,mail_ids,created_at,raid_type,reward_epoch",2,5,"", """
            CREATE TABLE character_raid_reward_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(instance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND instance_id<>'00000000000000000000000000000000'),
              phase BIGINT NOT NULL CHECK(phase BETWEEN 0 AND 126),
              kind BIGINT NOT NULL CHECK(kind BETWEEN 0 AND 255),
              card BIGINT NOT NULL CHECK(card BETWEEN 0 AND 255),
              week_key BIGINT NOT NULL CHECK(week_key>0),
              final_phase BIGINT NOT NULL CHECK(final_phase IN(0,1)),
              plan_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_json) AND JSON_TYPE(plan_json)='OBJECT'),
              mail_ids LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(mail_ids) AND JSON_TYPE(mail_ids)='ARRAY'),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              raid_type BIGINT NOT NULL DEFAULT 0 CHECK(raid_type IN(0,1,2,3)),
              reward_epoch BIGINT NOT NULL DEFAULT 0 CHECK(reward_epoch>=0),
              PRIMARY KEY(character_id,instance_id,phase,kind),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_raid_runs","bc855c34f9d2313571055b04eacd6a4c58b3dfd44d94a050aa0795894f3d7844","character_id,account,instance_id,raid_type,source,admitted_at,state,phase0_event,phase0_anchor,phase0_receipt,phase1_event,phase1_anchor,phase1_receipt,clear_week,guild_id,guild_joined_at,entry_epoch,reward_epoch",2,5,"", """
            CREATE TABLE character_raid_runs(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(instance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND instance_id<>'00000000000000000000000000000000'),
              raid_type BIGINT NOT NULL CHECK(raid_type IN(0,1,2,3)),
              source LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(source,CHAR(0),1))>0),
              admitted_at BIGINT NOT NULL CHECK(admitted_at>=0),
              state BIGINT NOT NULL CHECK(state IN(0,1,2)),
              phase0_event LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              phase0_anchor BIGINT,
              phase0_receipt LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              phase1_event LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              phase1_anchor BIGINT,
              phase1_receipt LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              clear_week BIGINT,
              guild_id BIGINT CHECK(guild_id BETWEEN 0 AND 4294967295),
              guild_joined_at BIGINT CHECK((guild_id IS NULL AND guild_joined_at IS NULL) OR (guild_id IS NOT NULL AND guild_joined_at IS NOT NULL AND ((guild_id=0 AND guild_joined_at=0) OR (guild_id>0 AND guild_joined_at>=0)))),
              entry_epoch BIGINT NOT NULL DEFAULT 0 CHECK(entry_epoch>=0),
              reward_epoch BIGINT NOT NULL DEFAULT 0 CHECK(reward_epoch>=0),
              PRIMARY KEY(character_id,instance_id),
              CHECK((phase0_event IS NULL AND phase0_anchor IS NULL AND phase0_receipt IS NULL) OR (phase0_event IS NOT NULL AND phase0_anchor IS NOT NULL AND phase0_receipt IS NOT NULL AND CHAR_LENGTH(SUBSTRING_INDEX(phase0_event,CHAR(0),1))=32 AND phase0_anchor>=0 AND json_valid(phase0_receipt) AND JSON_TYPE(phase0_receipt)='OBJECT')),
              CHECK((phase1_event IS NULL AND phase1_anchor IS NULL AND phase1_receipt IS NULL) OR (phase1_event IS NOT NULL AND phase1_anchor IS NOT NULL AND phase1_receipt IS NOT NULL AND CHAR_LENGTH(SUBSTRING_INDEX(phase1_event,CHAR(0),1))=32 AND phase1_anchor>=0 AND json_valid(phase1_receipt) AND JSON_TYPE(phase1_receipt)='OBJECT')),
              CHECK((state=2 AND clear_week IS NOT NULL AND clear_week>0 AND ((raid_type=2 AND phase0_event IS NOT NULL AND phase1_event IS NULL) OR (raid_type<>2 AND phase1_event IS NOT NULL))) OR (state<>2 AND clear_week IS NULL)),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE,
              __r95_active_raid BIGINT GENERATED ALWAYS AS (CASE WHEN state=0 THEN raid_type ELSE NULL END) PERSISTENT
            ) ENGINE=InnoDB
            """),
        ("character_revised_beast_rewards","b15db835b41be6180cfd39003a4942f65f87da6919393cda41163db684ea83e3","character_id,account,instance_id,task_attempt,epoch,dungeon_id,difficulty,success,day_key,week_key,awarded,before_revision,revision,plan_snapshot",2,1,"", """
            CREATE TABLE character_revised_beast_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 5335 AND 5339),
              difficulty BIGINT NOT NULL CHECK(difficulty BETWEEN 0 AND 2),
              success BIGINT NOT NULL CHECK(success IN (0,1)),
              day_key BIGINT NOT NULL,
              week_key BIGINT NOT NULL,
              awarded BIGINT NOT NULL CHECK(awarded IN (0,1)),
              before_revision BIGINT NOT NULL,
              revision BIGINT NOT NULL,
              plan_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_snapshot)),
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_revised_beast_stage_rewards","4e3a80f484944af25d70d20f044d96ecabc79f32bb7413b65cc8d08f6383ca41","character_id,account,instance_id,task_attempt,epoch,dungeon_id,difficulty,success,day_key,week_key,awarded,before_revision,revision,plan_snapshot",2,1,"", """
            CREATE TABLE character_revised_beast_stage_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 5335 AND 5339),
              difficulty BIGINT NOT NULL CHECK(difficulty BETWEEN 0 AND 2),
              success BIGINT NOT NULL CHECK(success IN (0,1)),
              day_key BIGINT NOT NULL,
              week_key BIGINT NOT NULL,
              awarded BIGINT NOT NULL CHECK(awarded IN (0,1)),
              before_revision BIGINT NOT NULL,
              revision BIGINT NOT NULL,
              plan_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(plan_snapshot)),
              PRIMARY KEY(character_id,instance_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_social_links","c7a3a21e3cbdf693b917e75b9f09ddcf74e5c3e88393620754c9ee0488d89707","owner_id,target_id,kind,created,memo",2,2,"", """
            CREATE TABLE character_social_links(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              owner_id BIGINT NOT NULL,
              target_id BIGINT NOT NULL,
              kind BIGINT NOT NULL CHECK(kind IN(0,1)),
              created BIGINT NOT NULL CHECK(created>=0),
              memo LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '',
              PRIMARY KEY(owner_id,target_id,kind),
              CHECK(owner_id<>target_id),
              FOREIGN KEY(owner_id) REFERENCES characters(id) ON DELETE CASCADE,
              FOREIGN KEY(target_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_strongway2019_completions","5f57b7c5381407dc1329782a6ff9a4306f71b2040caecb1c7e07aa10691dae2e","account,instance_id,character_id,task_attempt,run_epoch,dungeon_id,bucket,day,week,created_at,reward_json,fact_json,state,mail_id",0,2,"", """
            CREATE TABLE character_strongway2019_completions(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              run_epoch BIGINT NOT NULL CHECK(run_epoch>=0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id IN(5359,5363,5360)),
              bucket BIGINT NOT NULL CHECK(bucket IN(0,1)),
              day BIGINT NOT NULL CHECK(day>0),
              week BIGINT NOT NULL CHECK(week>0),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json) AND JSON_TYPE(reward_json)='OBJECT'),
              fact_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(fact_json) AND JSON_TYPE(fact_json)='OBJECT'),
              state BIGINT NOT NULL CHECK(state IN(0,1,2)),
              mail_id BIGINT CHECK(mail_id IS NULL OR (mail_id>=0)),
              PRIMARY KEY(account,instance_id),
              CHECK((state=1 AND mail_id IS NOT NULL) OR (state<>1 AND mail_id IS NULL)),
              CHECK((bucket=0 AND dungeon_id IN(5359,5363)) OR (bucket=1 AND dungeon_id=5360))
            ) ENGINE=InnoDB
            """),
        ("character_strongway2019_match_facts","3dedd043f28aaf45173ea8504934183b0ea66c79412872b7aaf8765f9fe890be","account,character_id,instance_id,competition_id,bucket,day,week,created_at,state,snapshot_json",0,2,"", """
            CREATE TABLE character_strongway2019_match_facts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              competition_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(competition_id,CHAR(0),1))=32),
              bucket BIGINT NOT NULL CHECK(bucket=1),
              day BIGINT NOT NULL CHECK(day>0),
              week BIGINT NOT NULL CHECK(week>0),
              created_at BIGINT NOT NULL CHECK(created_at>=0),
              state BIGINT NOT NULL CHECK(state IN(0,2)),
              snapshot_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(snapshot_json) AND JSON_TYPE(snapshot_json)='OBJECT'),
              PRIMARY KEY(account,instance_id)
            ) ENGINE=InnoDB
            """),
        ("character_strongway2019_statistics","1ad133024414734f3f9a5ea45bd283b2df106657bb332a09890805beba16841a","account,character_id,instance_id,task_attempt,run_epoch,dungeon_id,mode,elapsed_ms,fact_json",0,1,"", """
            CREATE TABLE character_strongway2019_statistics(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              run_epoch BIGINT NOT NULL CHECK(run_epoch>=0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id IN(5359,5363,5360)),
              mode BIGINT NOT NULL CHECK(mode IN(0,2,3)),
              elapsed_ms BIGINT CHECK(elapsed_ms IS NULL OR (elapsed_ms BETWEEN 0 AND 4294967295)),
              fact_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(fact_json) AND JSON_TYPE(fact_json)='OBJECT'),
              PRIMARY KEY(character_id,instance_id),
              CHECK((dungeon_id=5359 AND mode=0 AND elapsed_ms IS NOT NULL) OR (dungeon_id=5363 AND mode=2 AND elapsed_ms IS NOT NULL) OR (dungeon_id=5360 AND mode=3))
            ) ENGINE=InnoDB
            """),
        ("character_tutorial_receipts","950203643513ef685e1b0e932f68ef1a6699fb59d4649e87173964919c8e9935","character_id,account,event_id,kind,instance_id,task_attempt,epoch,map_id,subject,experience,before_revision,revision,plan_snapshot",3,1,"", """
            CREATE TABLE character_tutorial_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32),
              kind LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(kind IN('death','settlement','reward','skip','clear')),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>=0),
              epoch BIGINT NOT NULL CHECK(epoch>=0),
              map_id BIGINT NOT NULL CHECK(map_id>=0),
              subject BIGINT NOT NULL CHECK(subject>=0),
              experience BIGINT NOT NULL CHECK(experience BETWEEN 0 AND 4294967295),
              before_revision BIGINT NOT NULL CHECK(before_revision>=0),
              revision BIGINT NOT NULL CHECK(revision=before_revision+1),
              plan_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(plan_snapshot,CHAR(0),1))>0),
              PRIMARY KEY(character_id,event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(character_id) REFERENCES character_tutorial_state(character_id)
            ) ENGINE=InnoDB
            """),
        ("character_weekly_dungeon","8491f0d1291b41ae8f77a0e6145466d81a3dfa2229f2d93fc1796ad1a381c6e8","character_id,account,week,slot,used",2,2,"", """
            CREATE TABLE character_weekly_dungeon(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              week BIGINT NOT NULL CHECK(week BETWEEN 0 AND 99999999),
              slot BIGINT NOT NULL CHECK(slot BETWEEN 0 AND 8),
              used BIGINT NOT NULL CHECK(used BETWEEN 0 AND 1000000),
              PRIMARY KEY(character_id,week,slot),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("dungeon_despair_progress","eb8c911148353f120341a731f6eef71bed05311e05945b485781adf8eefcd718","character_id,account,next_layer,last_clear_day,clear_count",0,0,"character_id", """
            CREATE TABLE dungeon_despair_progress(
              character_id BIGINT NOT NULL NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              next_layer BIGINT NOT NULL CHECK(next_layer BETWEEN 1 AND 100),
              last_clear_day BIGINT NOT NULL CHECK(last_clear_day BETWEEN 0 AND 3652058),
              clear_count BIGINT NOT NULL CHECK(clear_count>=0)
            ) ENGINE=InnoDB
            """),
        ("dungeon_special_entry_receipts","cfa84cbfb1060a8fe019b868f3106d5d42deac030d5fe14455b2c972d863c445","character_id,account,instance_id,task_attempt,service_day,kind,dungeon_id,layer,gold,revision",0,3,"", """
            CREATE TABLE dungeon_special_entry_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(instance_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              service_day BIGINT NOT NULL CHECK(service_day BETWEEN 1 AND 3652058),
              kind BIGINT NOT NULL CHECK(kind BETWEEN 1 AND 3),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id>0),
              layer BIGINT NOT NULL CHECK((kind=3 AND layer BETWEEN 1 AND 100) OR (kind<>3 AND layer=0)),
              gold BIGINT NOT NULL CHECK(gold BETWEEN 0 AND 2147483647),
              revision BIGINT NOT NULL CHECK(revision>0),
              PRIMARY KEY(character_id,instance_id),
              UNIQUE(character_id,task_attempt)
            ) ENGINE=InnoDB
            """),
        ("evildom_war_battles","14ce04fe4ae4ea5a0c4680a46d4c9a351e2ea1e58aa274c1ebce43fc2d02a8d3","battle_id,revision,deadline,checkpoint_json",0,1,"", """
            CREATE TABLE evildom_war_battles(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              battle_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin PRIMARY KEY NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(battle_id,CHAR(0),1))=32),
              revision BIGINT NOT NULL CHECK(revision>=0),
              deadline BIGINT NOT NULL CHECK(deadline>=0),
              checkpoint_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(checkpoint_json))
            ) ENGINE=InnoDB
            """),
        ("imperial_arena_daily_routes","a573189f80a0e198e33c85fef0c3446d3c96a29dccef578794c9045a2ec68b06","day,route_json",0,0,"day", """
            CREATE TABLE imperial_arena_daily_routes(
              day BIGINT NOT NULL NOT NULL AUTO_INCREMENT PRIMARY KEY,
              route_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(route_json) AND JSON_TYPE(route_json)='OBJECT')
            ) ENGINE=InnoDB
            """),
        ("pvp_arena_match_results","96846aef76e48694b14cdddae52e4b2f8822cc72fe9ba7af2a05c4253503e986","match_id,result_json,finished_at",0,1,"", """
            CREATE TABLE pvp_arena_match_results(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              match_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL PRIMARY KEY CHECK(CHAR_LENGTH(SUBSTRING_INDEX(match_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(match_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]' AND match_id<>'00000000000000000000000000000000'),
              result_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(result_json) AND JSON_TYPE(result_json)='OBJECT'),
              finished_at BIGINT NOT NULL CHECK(finished_at>=0)
            ) ENGINE=InnoDB
            """),
        ("quest_eligibility_mail_dispatches","3cf691301598b3dad7769b3191843e683e9f4caf3dc9353e42820da4e750a887","account,scope_character_id,quest_id,recipient_id,mail_id,resource_path,dispatched_at",0,1,"", """
            CREATE TABLE quest_eligibility_mail_dispatches(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              scope_character_id BIGINT NOT NULL CHECK(scope_character_id>=0),
              quest_id BIGINT NOT NULL CHECK(quest_id>0),
              recipient_id BIGINT NOT NULL CHECK(recipient_id>0),
              mail_id BIGINT NOT NULL CHECK(mail_id>0),
              resource_path LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              dispatched_at BIGINT NOT NULL CHECK(dispatched_at>=0),
              PRIMARY KEY(account,scope_character_id,quest_id)
            ) ENGINE=InnoDB
            """),
        ("schema_metadata","025f95d0db53944d225cf37ec404f54d3c0f1650cac64c9cc2e057a18d4db6b7","key,value",0,1,"", """
            CREATE TABLE schema_metadata(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              `key` LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE,
              value LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL
            ) ENGINE=InnoDB
            """),
        ("account_adventure_expedition_members","88d99d952bb709858903d65d6d09ea1813a77887cf0a6e3cf27a14c4ba3179c7","account,area,ordinal,character_id,member_snapshot",4,2,"", """
            CREATE TABLE account_adventure_expedition_members(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              area BIGINT NOT NULL,
              ordinal BIGINT NOT NULL CHECK(ordinal BETWEEN 0 AND 3),
              character_id BIGINT NOT NULL,
              member_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(member_snapshot)),
              PRIMARY KEY(account,area,ordinal),
              UNIQUE(account,character_id),
              FOREIGN KEY(account,area) REFERENCES account_adventure_expeditions(account,area) ON DELETE CASCADE,
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("account_imperial_arena_runs","3ad1f832ccdd2cf485bdd3cde6d5c120cbb38f7b7c298444ff780cb89e7c366d","account,instance_id,day,week,mode,first,second,configuration_revision,task_attempt,admitted_at,minimum_clear_ms,team_json,route_json,cleared_round,events_json,elapsed_ms,closed,ranked_week",2,2,"", """
            CREATE TABLE account_imperial_arena_runs(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              day BIGINT NOT NULL,
              week BIGINT NOT NULL,
              mode BIGINT NOT NULL CHECK(mode IN(1,2)),
              first BIGINT NOT NULL CHECK(first BETWEEN 1 AND 65535),
              second BIGINT NOT NULL CHECK(second BETWEEN 1 AND 65535 AND second<>first),
              configuration_revision BIGINT NOT NULL CHECK(configuration_revision>0),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              admitted_at BIGINT NOT NULL CHECK(admitted_at>=0),
              minimum_clear_ms BIGINT NOT NULL CHECK(minimum_clear_ms>0),
              team_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(team_json) AND JSON_LENGTH(team_json)=4),
              route_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(route_json)),
              cleared_round BIGINT NOT NULL DEFAULT 0 CHECK(cleared_round BETWEEN 0 AND 7),
              events_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '[]' CHECK(json_valid(events_json)),
              elapsed_ms BIGINT CHECK(elapsed_ms IS NULL OR elapsed_ms>=0),
              closed BIGINT NOT NULL DEFAULT 0 CHECK(closed IN(0,1)),
              ranked_week BIGINT,
              PRIMARY KEY(account,instance_id),
              UNIQUE(first,task_attempt),
              FOREIGN KEY(account,day) REFERENCES account_imperial_arena_days(account,day)
            ) ENGINE=InnoDB
            """),
        ("account_pvp_total_rating_claims","d59996be337e9a296bc5287dcb8fb4f9c47a409eaca9542c775e4c95332e5ddc","sequence,match_id,account,team_id,outcome,receipt_json",2,2,"sequence", """
            CREATE TABLE account_pvp_total_rating_claims(
              sequence BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              match_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              account VARBINARY(192) NOT NULL,
              team_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              outcome BIGINT NOT NULL CHECK(outcome BETWEEN 0 AND 3),
              receipt_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(receipt_json IS NULL OR json_valid(receipt_json) AND JSON_TYPE(receipt_json)='OBJECT'),
              UNIQUE(match_id,account),
              FOREIGN KEY(match_id) REFERENCES pvp_arena_match_results(match_id),
              FOREIGN KEY(team_id) REFERENCES account_pvp_total_teams(team_id)
            ) ENGINE=InnoDB
            """),
        ("account_pvp_total_ratings","30364c17472eba2f43f3e08b7e02e157eb58e7fcacbdb3e2df7e0f37db273592","account,team_id,revision,state_json",1,2,"", """
            CREATE TABLE account_pvp_total_ratings(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL PRIMARY KEY,
              team_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL UNIQUE,
              revision BIGINT NOT NULL CHECK(revision>0),
              state_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(state_json) AND JSON_TYPE(state_json)='OBJECT'),
              FOREIGN KEY(team_id) REFERENCES account_pvp_total_teams(team_id)
            ) ENGINE=InnoDB
            """),
        ("account_tag_evildom_runs","88e03cde47cbaa163f7896241fb3bbee27ed6c383b2a4cd0131df1d627755bb8","account,instance_id,first,second,task_attempt,configuration_revision,team_index,dungeon_id,resource_key,admitted_at,clearance_receipt,clear_event,reward_json,cleared_at,elapsed_ms,mail_id",2,2,"", """
            CREATE TABLE account_tag_evildom_runs(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              first BIGINT NOT NULL CHECK(first BETWEEN 1 AND 65535),
              second BIGINT NOT NULL CHECK(second BETWEEN 1 AND 65535 AND second<>first),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              configuration_revision BIGINT NOT NULL CHECK(configuration_revision>0),
              team_index BIGINT NOT NULL CHECK(team_index BETWEEN 0 AND 2),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id IN(9608,400000095)),
              resource_key LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(resource_key,CHAR(0),1))=64),
              admitted_at BIGINT NOT NULL CHECK(admitted_at>=0),
              clearance_receipt VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              clear_event LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(clear_event IS NULL OR CHAR_LENGTH(SUBSTRING_INDEX(clear_event,CHAR(0),1))=32),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(reward_json IS NULL OR json_valid(reward_json)),
              cleared_at BIGINT CHECK(cleared_at IS NULL OR (cleared_at>=0)),
              elapsed_ms BIGINT CHECK(elapsed_ms IS NULL OR (elapsed_ms>=0)),
              mail_id BIGINT CHECK(mail_id IS NULL OR (mail_id>=0)),
              PRIMARY KEY(account,instance_id),
              UNIQUE(first,task_attempt),
              CHECK((clearance_receipt IS NULL AND clear_event IS NULL AND reward_json IS NULL AND cleared_at IS NULL AND elapsed_ms IS NULL AND mail_id IS NULL) OR (clearance_receipt IS NOT NULL AND clearance_receipt=instance_id AND clear_event IS NOT NULL AND reward_json IS NOT NULL AND cleared_at IS NOT NULL AND elapsed_ms IS NOT NULL AND mail_id IS NOT NULL)),
              FOREIGN KEY(account,clearance_receipt) REFERENCES account_tag_evildom_clearances(account,receipt)
            ) ENGINE=InnoDB
            """),
        ("cash_shop_promotion_awards","e1afcedd175b804930fed88cd46338306628b9f1c53c661a3ac38f5039e43dbb","account,campaign,period,realm,promotion_group,rules_version,global_purchase,order_id,reward_snapshot,mail_id",1,1,"", """
            CREATE TABLE cash_shop_promotion_awards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              account VARBINARY(192) NOT NULL,
              campaign VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              period VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              realm VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              promotion_group VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              rules_version LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              global_purchase BIGINT NOT NULL CHECK(global_purchase>0),
              order_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              reward_snapshot LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_snapshot)),
              mail_id BIGINT NOT NULL CHECK(mail_id BETWEEN 1 AND 1073741823),
              UNIQUE KEY __r95_source_key(account,campaign,period,realm,promotion_group,rules_version,global_purchase),
              FOREIGN KEY(order_id) REFERENCES cash_shop_promotion_orders(order_id)
            ) ENGINE=InnoDB
            """),
        ("character_dungeon_pickup_receipts","99d94a44503c2611e2ec01cd8ccb936e3d4423ce9867122a8938277f77d742ac","character_id,account,event_id,ground_key,instance_id,task_attempt,epoch,destination_list,destination_slot,item_uid,after_core,revision",4,2,"", """
            CREATE TABLE character_dungeon_pickup_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              ground_key BIGINT NOT NULL CHECK(ground_key BETWEEN 1 AND 65535),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              destination_list BIGINT NOT NULL,
              destination_slot BIGINT NOT NULL CHECK(destination_slot BETWEEN 0 AND 351),
              item_uid BIGINT NOT NULL CHECK(item_uid>0),
              after_core LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(after_core) AND JSON_TYPE(after_core)='OBJECT'),
              revision BIGINT NOT NULL CHECK(revision>0),
              PRIMARY KEY(character_id,event_id),
              UNIQUE(character_id,instance_id,ground_key),
              FOREIGN KEY(character_id,event_id) REFERENCES character_dungeon_loot_receipts(character_id,event_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
            ) ENGINE=InnoDB
            """),
        ("character_evildom_war_seats","3c2e58a32b32da7eb17d7c8fd75421e8828cfdefbf2b467553122d6b928e0793","character_id,account,battle_id,binding_token,state,reconnect_until,payment_json,latest_instance",3,1,"", """
            CREATE TABLE character_evildom_war_seats(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              battle_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              binding_token LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(binding_token,CHAR(0),1))=32),
              state BIGINT NOT NULL DEFAULT 0 CHECK(state BETWEEN 0 AND 3),
              reconnect_until BIGINT CHECK(reconnect_until>=0),
              payment_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(payment_json)),
              latest_instance LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(latest_instance,CHAR(0),1))=32),
              PRIMARY KEY(character_id,battle_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(battle_id) REFERENCES evildom_war_battles(battle_id)
            ) ENGINE=InnoDB
            """),
        ("character_fiendwar_recovery","0c2ad7ca9e1c589d759ee082e22b9fd7fe758476288c7716321bc7e5ed0f2ae3","character_id,instance_id,owner_generation,selection_epoch,state,rejoin_until,payment_json",2,1,"", """
            CREATE TABLE character_fiendwar_recovery(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              owner_generation BIGINT NOT NULL CHECK(owner_generation>0),
              selection_epoch BIGINT NOT NULL CHECK(selection_epoch>=0),
              state BIGINT NOT NULL CHECK(state IN(0,1,2)),
              rejoin_until BIGINT,
              payment_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(payment_json) AND JSON_TYPE(payment_json)='OBJECT'),
              PRIMARY KEY(character_id,instance_id),
              CHECK((state=0 AND (rejoin_until IS NULL OR rejoin_until>=0)) OR (state IN(1,2) AND rejoin_until IS NOT NULL AND rejoin_until>=0)),
              FOREIGN KEY(character_id,instance_id) REFERENCES character_raid_runs(character_id,instance_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_pvp_rating_claims","b14221194c0b661d4ae7ceb8008e842df9adc53dd9a072859e4145e5d8679905","sequence,match_id,character_id,account,rating_mode,outcome,receipt_json",3,2,"sequence", """
            CREATE TABLE character_pvp_rating_claims(
              sequence BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              match_id VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              rating_mode BIGINT NOT NULL CHECK(rating_mode BETWEEN 0 AND 2),
              outcome BIGINT NOT NULL CHECK(outcome BETWEEN 0 AND 3),
              receipt_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin CHECK(receipt_json IS NULL OR json_valid(receipt_json) AND JSON_TYPE(receipt_json)='OBJECT'),
              UNIQUE(match_id,character_id),
              FOREIGN KEY(character_id,account) REFERENCES characters(id,account),
              FOREIGN KEY(match_id) REFERENCES pvp_arena_match_results(match_id)
            ) ENGINE=InnoDB
            """),
        ("dungeon_altar_clear_receipts","08c876b910e1067385d6e8a223679dbdf405bcfab9c797c043ae0ba8e24f2de8","character_id,account,instance_id,event_id,task_attempt,epoch,dungeon_id,completed_rounds,maximum_rounds,play_milliseconds,cleared,death_events,reward_json,gained_experience,proficiency_gained",2,3,"", """
            CREATE TABLE dungeon_altar_clear_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(event_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id IN (11006,11007)),
              completed_rounds BIGINT NOT NULL CHECK(completed_rounds BETWEEN 0 AND maximum_rounds),
              maximum_rounds BIGINT NOT NULL CHECK((dungeon_id=11006 AND maximum_rounds=15) OR (dungeon_id=11007 AND maximum_rounds=7)),
              play_milliseconds BIGINT NOT NULL CHECK(play_milliseconds BETWEEN 0 AND 4294967295),
              cleared BIGINT NOT NULL CHECK(cleared IN (0,1) AND (cleared=0 OR completed_rounds=maximum_rounds)),
              death_events LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              gained_experience BIGINT NOT NULL CHECK(gained_experience BETWEEN 0 AND 1000000),
              proficiency_gained BIGINT NOT NULL CHECK(proficiency_gained BETWEEN 0 AND 1000000),
              PRIMARY KEY(character_id,instance_id),
              UNIQUE(character_id,event_id),
              FOREIGN KEY(character_id,instance_id) REFERENCES dungeon_special_entry_receipts(character_id,instance_id)
            ) ENGINE=InnoDB
            """),
        ("dungeon_despair_clear_receipts","aebb1e9d614871fba3c6c94b7eae10d1d9bc0b2622595ffd8112389d38d1ba7e","character_id,account,instance_id,event_id,task_attempt,epoch,dungeon_id,clear_day,play_milliseconds,death_events,assets_json",2,2,"", """
            CREATE TABLE dungeon_despair_clear_receipts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              character_id BIGINT NOT NULL,
              account VARBINARY(192) NOT NULL,
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32 AND SUBSTRING_INDEX(event_id,CHAR(0),1) NOT REGEXP BINARY '[^0-9a-f]'),
              task_attempt BIGINT NOT NULL CHECK(task_attempt>0),
              epoch BIGINT NOT NULL CHECK(epoch>0),
              dungeon_id BIGINT NOT NULL CHECK(dungeon_id BETWEEN 11008 AND 11107),
              clear_day BIGINT NOT NULL CHECK(clear_day BETWEEN 1 AND 3652058),
              play_milliseconds BIGINT NOT NULL CHECK(play_milliseconds BETWEEN 0 AND 4294967295),
              death_events LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              assets_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              PRIMARY KEY(character_id,instance_id),
              UNIQUE(character_id,event_id),
              FOREIGN KEY(character_id,instance_id) REFERENCES dungeon_special_entry_receipts(character_id,instance_id)
            ) ENGINE=InnoDB
            """),
        ("account_imperial_arena_challenge_claims","1c874762e5ad9ea1a238aba06d47f63e90f35fe5cb29933185c6f1bd9a35cfac","account,week,instance_id,mail_id,reward_json",2,1,"", """
            CREATE TABLE account_imperial_arena_challenge_claims(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              week BIGINT NOT NULL CHECK(week>=20000101),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(instance_id,CHAR(0),1))=32),
              mail_id BIGINT NOT NULL CHECK(mail_id>=0),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json)),
              PRIMARY KEY(account,week),
              FOREIGN KEY(account,instance_id) REFERENCES account_imperial_arena_runs(account,instance_id)
            ) ENGINE=InnoDB
            """),
        ("account_imperial_arena_rewards","200a52a7e323f033ae7c0c06cb5cb2a6387ab5c63cbfb5fd55918253f4105e85","account,day,monster,instance_id,event_id,reward_json,mail_id",2,1,"", """
            CREATE TABLE account_imperial_arena_rewards(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
              account VARBINARY(192) NOT NULL,
              day BIGINT NOT NULL,
              monster BIGINT NOT NULL CHECK(monster>0),
              instance_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              event_id VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(CHAR_LENGTH(SUBSTRING_INDEX(event_id,CHAR(0),1))=32),
              reward_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(json_valid(reward_json)),
              mail_id BIGINT NOT NULL CHECK(mail_id>=0),
              PRIMARY KEY(account,day,monster),
              FOREIGN KEY(account,instance_id) REFERENCES account_imperial_arena_runs(account,instance_id)
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Indexes =>
    [
        """
        CREATE INDEX account_strongway2019_rewards_week ON account_strongway2019_rewards(account,bucket,week)
        """,
        """
        CREATE UNIQUE INDEX beast_pending_character ON character_beast_dungeon_reservations(__r95_pending_character)
        """,
        """
        CREATE INDEX character_raid_account_admission ON character_raid_runs(account,raid_type,admitted_at)
        """,
        """
        CREATE UNIQUE INDEX character_raid_active ON character_raid_runs(character_id,__r95_active_raid)
        """,
        """
        CREATE INDEX character_raid_clear_week ON character_raid_runs(character_id,raid_type,clear_week)
        """,
        """
        CREATE INDEX character_raid_entry_clear ON character_raid_runs(account,raid_type,entry_epoch,clear_week)
        """,
        """
        CREATE INDEX character_raid_reward_epoch ON character_raid_reward_receipts(account,raid_type,reward_epoch,week_key,final_phase,instance_id)
        """,
        """
        CREATE INDEX character_raid_rewards_account_time ON character_raid_reward_receipts(account,created_at)
        """,
        """
        CREATE INDEX character_raid_rewards_type_week ON character_raid_reward_receipts(character_id,raid_type,week_key,final_phase,instance_id)
        """,
        """
        CREATE INDEX character_raid_rewards_week ON character_raid_reward_receipts(character_id,week_key,final_phase,instance_id)
        """,
        """
        CREATE INDEX character_social_target ON character_social_links(target_id,kind)
        """,
        """
        CREATE INDEX character_strongway2019_completions_pending ON character_strongway2019_completions(account,state,character_id,created_at)
        """,
        """
        CREATE INDEX character_strongway2019_match_facts_owner ON character_strongway2019_match_facts(account,character_id,created_at)
        """,
        """
        CREATE INDEX character_weekly_dungeon_account ON character_weekly_dungeon(account,week)
        """,
        """
        CREATE INDEX dungeon_altar_best ON dungeon_altar_clear_receipts(account,character_id,dungeon_id,completed_rounds DESC,play_milliseconds)
        """,
        """
        CREATE INDEX dungeon_special_entry_day ON dungeon_special_entry_receipts(account,kind,service_day,character_id)
        """,
        """
        CREATE INDEX ix_pvp_rating_pending ON character_pvp_rating_claims(account,character_id,rating_mode,sequence)
        """,
        """
        CREATE INDEX ix_pvp_total_rating_pending ON account_pvp_total_rating_claims(account,sequence)
        """,
    ];
    internal static string[] Triggers =>
    [
        """
        CREATE TRIGGER read_imperial_arena_daily_routes_insert AFTER INSERT ON imperial_arena_daily_routes FOR EACH ROW BEGIN IF NOT (NEW.day>=20000101) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_imperial_arena_daily_routes_update BEFORE UPDATE ON imperial_arena_daily_routes FOR EACH ROW BEGIN IF NOT (NEW.day>=20000101) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
    ];
    internal static string[] Tables => [.. GuildStorageSchema.Tables, .. Sources.Select(s => s.Ddl), .. Indexes];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Concat(CharacterReadSchema.Triggers).Concat(CharacterWriteSchema.Triggers).Concat(CharacterGrowthSchema.Triggers).Concat(CharacterTransferSchema.Triggers).Concat(GuildStorageSchema.Triggers).Concat(Triggers).Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
