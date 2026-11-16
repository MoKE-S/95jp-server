namespace DfoServer.Persistence;

// 目录映射还不能装配全游戏；外键/资产/共享锁必须在后续完整仓储映射中闭合。
internal static class CharacterDirectorySchema
{
    internal const int PhysicalRevision = 1;
    internal const int BusinessVersion = 214;
    internal const string Scope = "character_directory_only";
    internal const string SourceSha256 = "1862115bd7abc262739644fd063b25cc2b91658ae99219f34e9670fbc91117d6";
    internal const string SourceColumns = "id,account,slot,name,revision,town,area,x,y,direction,return_town,return_area,return_x,return_y,return_direction,job,grow_type,level,accepted_story_level,gold,experience,inventory_expansion,revive_coins,win_points,gold_carry_limit,auction_gold_limit,cargo_capacity,quest_cycle_day,equipment_slot_flags,emotion,clone_title_item_id,selected_skill_tree,blacklist_count,avatar_expansion,devil_usage,npc_favor,daily_booster_usage,weapon_skin_state,avatar_preset_state,knight_shield_deck,stamina_until,inventory_items_revision";

    // SQLite NOCASE只折叠ASCII；遇NUL按前缀比较，再比较完整UTF-8字节长度。
    // 使用完整二进制键，不截断名称，也不借用Unicode大小写或PAD SPACE排序规则。
    internal static string NameKey(string value)
    {
        string folded = $"IF(LOCATE(0x00,{value})=0,{value},LEFT({value},LOCATE(0x00,{value})-1))";
        for (int c = 'A'; c <= 'Z'; c++) folded = $"REPLACE({folded},0x{c:X2},0x{c + 32:X2})";
        return $"CONCAT(UNHEX(LPAD(HEX(OCTET_LENGTH({value})),16,'0')),{folded})";
    }

    // 原(id,account)唯一性已由id主键蕴含。MariaDB禁止AUTO_INCREMENT参与长HASH唯一索引；
    // 目录范围没有引用它的子表，完整游戏的复合外键映射仍须单独实现。
    internal static string CreateTable => """
        CREATE TABLE characters(
          id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
          account LONGBLOB NOT NULL,
          slot BIGINT NOT NULL CHECK(slot BETWEEN 0 AND 61),
          name LONGBLOB NOT NULL,
          revision BIGINT NOT NULL DEFAULT 0,
          town BIGINT NOT NULL,area BIGINT NOT NULL,x BIGINT NOT NULL,y BIGINT NOT NULL,direction BIGINT NOT NULL,
          return_town BIGINT NULL,return_area BIGINT NULL,return_x BIGINT NULL,return_y BIGINT NULL,return_direction BIGINT NULL,
          job BIGINT NOT NULL DEFAULT 0 CHECK(job BETWEEN 0 AND 15),
          grow_type BIGINT NOT NULL DEFAULT 0 CHECK(grow_type BETWEEN 0 AND 127),
          level BIGINT NOT NULL DEFAULT 1 CHECK(level BETWEEN 1 AND 95),
          accepted_story_level BIGINT NOT NULL DEFAULT 0 CHECK(accepted_story_level BETWEEN 0 AND 95),
          gold BIGINT NOT NULL DEFAULT 0 CHECK(gold BETWEEN 0 AND 4294967295),
          experience BIGINT NOT NULL DEFAULT 0 CHECK(experience>=0),
          inventory_expansion BIGINT NOT NULL DEFAULT 0 CHECK(inventory_expansion IN (0,8,16,24)),
          revive_coins BIGINT NOT NULL DEFAULT 0 CHECK(revive_coins BETWEEN 0 AND 2147483647),
          win_points BIGINT NOT NULL DEFAULT 0 CHECK(win_points BETWEEN 0 AND 2147483647),
          gold_carry_limit BIGINT NOT NULL DEFAULT 0 CHECK(gold_carry_limit BETWEEN 0 AND 2147483647),
          auction_gold_limit BIGINT NOT NULL DEFAULT 400000000 CHECK(auction_gold_limit BETWEEN 0 AND 2147483647),
          cargo_capacity BIGINT NOT NULL DEFAULT 8 CHECK(cargo_capacity BETWEEN 8 AND 264),
          quest_cycle_day BIGINT NOT NULL DEFAULT 0 CHECK(quest_cycle_day=0 OR quest_cycle_day BETWEEN 19000101 AND 99991231),
          equipment_slot_flags BIGINT NOT NULL DEFAULT 0 CHECK(equipment_slot_flags BETWEEN 0 AND 255),
          emotion BIGINT NOT NULL DEFAULT 0 CHECK(emotion BETWEEN 0 AND 32767),
          clone_title_item_id BIGINT NOT NULL DEFAULT 0 CHECK(clone_title_item_id BETWEEN 0 AND 4294967295),
          selected_skill_tree BIGINT NOT NULL DEFAULT -1 CHECK(selected_skill_tree BETWEEN -1 AND 1),
          blacklist_count BIGINT NOT NULL DEFAULT 0 CHECK(blacklist_count BETWEEN 0 AND 2147483647),
          avatar_expansion BIGINT NOT NULL DEFAULT 105 CHECK(avatar_expansion BETWEEN 0 AND 315 AND MOD(avatar_expansion,7)=0),
          devil_usage LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL DEFAULT '[]' CHECK(JSON_VALID(devil_usage) AND JSON_TYPE(devil_usage)='ARRAY'),
          npc_favor LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL DEFAULT '[]' CHECK(JSON_VALID(npc_favor) AND JSON_TYPE(npc_favor)='ARRAY'),
          daily_booster_usage LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL DEFAULT '[]' CHECK(JSON_VALID(daily_booster_usage) AND JSON_TYPE(daily_booster_usage)='ARRAY'),
          weapon_skin_state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL DEFAULT '{"Owned":[],"Selected":0}' CHECK(JSON_VALID(weapon_skin_state) AND JSON_TYPE(weapon_skin_state)='OBJECT'),
          avatar_preset_state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL DEFAULT '{"Capacity":1,"Presets":[]}' CHECK(JSON_VALID(avatar_preset_state) AND JSON_TYPE(avatar_preset_state)='OBJECT'),
          knight_shield_deck LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL DEFAULT '[0,0,0,0,0]' CHECK(JSON_VALID(knight_shield_deck) AND JSON_TYPE(knight_shield_deck)='ARRAY' AND JSON_LENGTH(knight_shield_deck)=5),
          stamina_until BIGINT NOT NULL DEFAULT 0 CHECK(stamina_until>=0),
          inventory_items_revision BIGINT NOT NULL DEFAULT 0 CHECK(inventory_items_revision>=0),
          __r95_name_key LONGBLOB GENERATED ALWAYS AS (
        """ + NameKey("name") + """
          ) PERSISTENT,
          UNIQUE KEY uq_characters_name(__r95_name_key),
          UNIQUE KEY uq_characters_account_slot(account,slot)
        ) ENGINE=InnoDB
        """;

    // MariaDB的AUTO_INCREMENT列不能直接用于CHECK；实际分配后的ID由事务内触发器校验。
    internal const string InsertGuard = """
        CREATE TRIGGER characters_id_insert AFTER INSERT ON characters FOR EACH ROW
        BEGIN IF NEW.id<1 OR NEW.id>65535 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Character id outside original range'; END IF; END
        """;
    internal const string UpdateGuard = """
        CREATE TRIGGER characters_id_update BEFORE UPDATE ON characters FOR EACH ROW
        BEGIN IF NEW.id<1 OR NEW.id>65535 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Character id outside original range'; END IF; END
        """;
    internal const string CreateMetadata = """
        CREATE TABLE __r95_character_directory(
          id INT NOT NULL PRIMARY KEY,physical_revision INT NOT NULL,business_version INT NOT NULL,
          scope VARCHAR(32) NOT NULL,phase VARCHAR(32) NOT NULL,
          source_sha256 CHAR(64) NOT NULL,mapping_sha256 CHAR(64) NOT NULL,source_sequence BIGINT NOT NULL
        ) ENGINE=InnoDB
        """;
}
