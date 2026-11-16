using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

internal static class AccountWalletSchema
{
    internal const int PhysicalRevision = 6;
    internal const string Scope = "account_wallet_only";
    // 审计不额外引用在线对象，原TEXT时间完整保留。
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Ddl)[] Sources =
    [
        ("account_currency_balances", "2eb64ef887348f5ea9f241d969c73ef2414208a5e8db37a21a7cedd9ad7f1947", "account,currency_kind,balance", 1, 1, """
            CREATE TABLE account_currency_balances(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,account VARBINARY(192) NOT NULL,
              currency_kind BIGINT NOT NULL CHECK(currency_kind BETWEEN 3 AND 17),balance BIGINT NOT NULL CHECK(balance BETWEEN 1 AND 2147483647),
              PRIMARY KEY(account,currency_kind),FOREIGN KEY(account) REFERENCES account_wallets(account)
            ) ENGINE=InnoDB
            """),
        ("account_material_balances", "eab4ce9f21f810c82079b7e1c2c3def84522b888570d5a855f1f2eaa61428776", "account,item_id,balance,raid_week,raid_earned,character_earned", 1, 1, """
            CREATE TABLE account_material_balances(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,account VARBINARY(192) NOT NULL,item_id BIGINT NOT NULL CHECK(item_id>0),
              balance BIGINT NOT NULL CHECK(balance BETWEEN 0 AND 2147483647),raid_week BIGINT NOT NULL CHECK(raid_week BETWEEN 0 AND 3652058),
              raid_earned BIGINT NOT NULL CHECK(raid_earned BETWEEN 0 AND 2147483647),
              character_earned LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(JSON_VALID(character_earned) AND JSON_TYPE(character_earned)='OBJECT'),
              PRIMARY KEY(account,item_id),FOREIGN KEY(account) REFERENCES account_wallets(account)
            ) ENGINE=InnoDB
            """),
        ("account_material_audit", "d000a0741b8ad02155acd406dcef5944418b445d54b7a9d636bc2a20f917bd20", "audit_id,account,character_id,generation,action_name,item_id,before_state,after_state", 0, 0, """
            CREATE TABLE account_material_audit(
              audit_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,account VARBINARY(192) NOT NULL,
              character_id BIGINT NOT NULL CHECK(character_id BETWEEN 0 AND 65535),generation BIGINT NOT NULL CHECK(generation>=0),
              action_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,item_id BIGINT NOT NULL CHECK(item_id>0),
              before_state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(JSON_VALID(before_state) AND JSON_TYPE(before_state)='OBJECT'),
              after_state LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(JSON_VALID(after_state) AND JSON_TYPE(after_state)='OBJECT')
            ) ENGINE=InnoDB
            """),
        ("currency_audit_log", "18944b97b7a7e20f277ac705fdf5c17d17dba6b8d189e6eebead9450d686d08c", "audit_id,created_at,account,character_id,generation,action_name,currency_kind,account_scope,balance_before,balance_after", 0, 0, """
            CREATE TABLE currency_audit_log(
              audit_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              created_at LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT (DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m-%d %H:%i:%s')),
              account VARBINARY(192) NOT NULL,character_id BIGINT NOT NULL,generation BIGINT NOT NULL,
              action_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,currency_kind BIGINT NOT NULL,
              account_scope BIGINT NOT NULL,balance_before BIGINT NOT NULL,balance_after BIGINT NOT NULL
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Tables => [.. CharacterLearningSchema.Tables, .. Sources.Select(s => s.Ddl)];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
