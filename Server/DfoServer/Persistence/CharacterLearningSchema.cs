using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

internal static class CharacterLearningSchema
{
    internal const int PhysicalRevision = 5;
    internal const string Scope = "character_learning_only";
    // 明确列映射：钱包不额外加FK，两个可空账号键保留源NULL语义。
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Ddl)[] Sources =
    [
        ("account_wallets", "ed4a5a851796303da20e9045dc4fb0f1ff5039791743020d3f53bdd444c0ec72", "character_slots,account,revision,rental_points,mileage,mileage_cash_earned,mileage_shop_purchases,seria_luck,premium_contracts", 0, 1, """
            CREATE TABLE account_wallets(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              character_slots BIGINT NOT NULL DEFAULT 32 CHECK(character_slots BETWEEN 32 AND 62),account VARBINARY(192) NULL,
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0),rental_points BIGINT NOT NULL DEFAULT 0 CHECK(rental_points BETWEEN 0 AND 2147483647),
              mileage BIGINT NOT NULL DEFAULT 0 CHECK(mileage BETWEEN 0 AND 2147483647),mileage_cash_earned BIGINT NOT NULL DEFAULT 0 CHECK(mileage_cash_earned BETWEEN 0 AND 2147483647),
              mileage_shop_purchases LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '{}' CHECK(JSON_VALID(mileage_shop_purchases) AND JSON_TYPE(mileage_shop_purchases)='OBJECT'),
              seria_luck BIGINT NOT NULL DEFAULT 0 CHECK(seria_luck BETWEEN 0 AND 8),
              premium_contracts LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '{}' CHECK(JSON_VALID(premium_contracts) AND JSON_TYPE(premium_contracts)='OBJECT'),UNIQUE KEY uq_wallet_account(account)
            ) ENGINE=InnoDB
            """),
        ("account_expert_contracts", "92ad351a0350e7d0e830361d83b6820d36dcaf631532180eb8e67734a0b829d7", "account,expires_at", 1, 1, """
            CREATE TABLE account_expert_contracts(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,account VARBINARY(192) NULL,
              expires_at BIGINT NOT NULL CHECK(expires_at>=0),UNIQUE KEY uq_expert_account(account),FOREIGN KEY(account) REFERENCES accounts(account_id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_skill_point_sources", "49b8cf834b91b9ae6ac7dab251088018287dd1c1bf0bdff7138abb4b9056c1a7", "character_id,bonus_sp", 1, 0, """
            CREATE TABLE character_skill_point_sources(
              character_id BIGINT NOT NULL PRIMARY KEY,bonus_sp BIGINT NOT NULL CHECK(bonus_sp BETWEEN 0 AND 65535),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_tp_sources", "f6b6a69f4337d223276f7fbc7a76c5a01ff3097104de5df3d1701ae4cf7a178f", "character_id,bonus_tp", 1, 0, """
            CREATE TABLE character_tp_sources(
              character_id BIGINT NOT NULL PRIMARY KEY,bonus_tp BIGINT NOT NULL CHECK(bonus_tp BETWEEN 0 AND 65535),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_skill_points", "a064beb34d8b665502b18fc7f929c3cde9fbf1b98ef20b15581ac8c9644405e4", "character_id,context,sp,tp", 1, 1, """
            CREATE TABLE character_skill_points(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,character_id BIGINT NOT NULL,
              context BIGINT NOT NULL CHECK(context BETWEEN 0 AND 1),sp BIGINT NOT NULL CHECK(sp BETWEEN 0 AND 65535),tp BIGINT NOT NULL CHECK(tp BETWEEN 0 AND 65535),
              PRIMARY KEY(character_id,context),FOREIGN KEY(character_id) REFERENCES characters(id)
            ) ENGINE=InnoDB
            """),
        ("character_skill_bindings", "dbc14d62ab4e42e1dfe285bf4b7130a68aa755a56e0a30137415e655a4ec118d", "character_id,context,slot,skill_id,level", 2, 2, """
            CREATE TABLE character_skill_bindings(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,character_id BIGINT NOT NULL,
              context BIGINT NOT NULL CHECK(context BETWEEN 0 AND 1),slot BIGINT NOT NULL CHECK(slot BETWEEN 0 AND 254),
              skill_id BIGINT NOT NULL CHECK(skill_id BETWEEN 0 AND 65535),level BIGINT NOT NULL CHECK(level BETWEEN 1 AND 255),
              PRIMARY KEY(character_id,context,skill_id),UNIQUE KEY uq_learning_slot(character_id,context,slot),
              FOREIGN KEY(character_id,context) REFERENCES character_skill_points(character_id,context)
            ) ENGINE=InnoDB
            """),
        ("character_skill_commands", "ecb1734bc36ce0ec71cf6c386dc99b64931081bc5352ab481d05799bb6938b59", "character_id,context,skill_id,keys", 1, 1, """
            CREATE TABLE character_skill_commands(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,character_id BIGINT NOT NULL,
              context BIGINT NOT NULL CHECK(context IN(0,1)),skill_id BIGINT NOT NULL CHECK(skill_id BETWEEN 0 AND 65535),
              `keys` LONGBLOB NOT NULL CHECK(OCTET_LENGTH(`keys`) BETWEEN 1 AND 255),PRIMARY KEY(character_id,context,skill_id),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
        ("character_skill_combos", "dbd9b46ef7c0417b06c0dd22a543d229e6baafda7d1d9164d68abce579c3c4fe", "character_id,context,root_id,children", 1, 1, """
            CREATE TABLE character_skill_combos(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,character_id BIGINT NOT NULL,
              context BIGINT NOT NULL CHECK(context IN(0,1)),root_id BIGINT NOT NULL CHECK(root_id BETWEEN 1 AND 32767),
              children LONGBLOB NOT NULL CHECK(OCTET_LENGTH(children)<=12 AND MOD(OCTET_LENGTH(children),2)=0),PRIMARY KEY(character_id,context,root_id),
              FOREIGN KEY(character_id) REFERENCES characters(id) ON DELETE CASCADE
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Tables => [.. CharacterStateSchema.Tables, .. Sources.Select(s => s.Ddl)];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
