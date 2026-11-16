using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

internal static class CharacterProgressSchema
{
    internal const int PhysicalRevision = 2;
    internal const int PhysicalRevision215 = 3;
    internal const string Scope = "character_progress_only";
    internal const int MaxAccountBytes = 192; // 现有64个UTF-16单元账号接口的UTF-8最大字节数。
    internal const string ZeroAcceptance = "00000000000000000000000000000000";
    internal static string CreateAccounts => AccountSchemaDefinition.CreateAccounts.Replace("account_id LONGBLOB NULL", "account_id VARBINARY(192) NULL", StringComparison.Ordinal);
    internal static string CreateCharacters => CharacterDirectorySchema.CreateTable.Replace("account LONGBLOB NOT NULL", "account VARBINARY(192) NOT NULL", StringComparison.Ordinal)
        .Replace("UNIQUE KEY uq_characters_account_slot(account,slot)", "UNIQUE KEY uq_characters_account_slot(account,slot), UNIQUE KEY character_account_identity(id,account)", StringComparison.Ordinal);
    // SQLite length/GLOB在NUL处终止；保留该SQL约束语义，运行接取身份仍由Guid.ParseExact校验。
    static string AcceptanceCheck(string column) => $"CHAR_LENGTH(SUBSTRING_INDEX({column},CHAR(0),1))=32 AND SUBSTRING_INDEX({column},CHAR(0),1) REGEXP BINARY '^[0-9a-f]{{32}}$'";
    internal const string CreateCompleted = """
        CREATE TABLE character_completed_quests(
          __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
          character_id BIGINT NOT NULL,quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),
          daily_period BIGINT NOT NULL DEFAULT 0 CHECK(daily_period=0 OR daily_period BETWEEN 19000101 AND 99991231),
          answer BIGINT NULL CHECK(answer BETWEEN 0 AND 254),PRIMARY KEY(character_id,quest_id),
          FOREIGN KEY(character_id) REFERENCES characters(id)
        ) ENGINE=InnoDB
        """;
    internal static string CreateAccountCompleted => """
        CREATE TABLE account_completed_quests(
          __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
          account VARBINARY(192) NOT NULL,quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),character_id BIGINT NULL,
          acceptance_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL CHECK(
        """ + AcceptanceCheck("acceptance_id") + $" AND CAST(acceptance_id AS BINARY)<>CAST('{ZeroAcceptance}' AS BINARY))," + """
          daily_period BIGINT NOT NULL DEFAULT 0 CHECK(daily_period=0 OR daily_period BETWEEN 19000101 AND 99991231),
          answer BIGINT NULL CHECK(answer BETWEEN 0 AND 254),PRIMARY KEY(account,quest_id),
          FOREIGN KEY(account) REFERENCES accounts(account_id),FOREIGN KEY(character_id,account) REFERENCES characters(id,account)
        ) ENGINE=InnoDB
        """;
    internal const string CreateSkills = """
        CREATE TABLE character_skills(
          __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
          character_id BIGINT NOT NULL,skill_id BIGINT NOT NULL CHECK(skill_id BETWEEN 0 AND 65535),
          level BIGINT NOT NULL CHECK(level BETWEEN 1 AND 255),PRIMARY KEY(character_id,skill_id),
          FOREIGN KEY(character_id) REFERENCES characters(id)
        ) ENGINE=InnoDB
        """;
    internal static string CreateActive => """
        CREATE TABLE character_active_main_quests(
          __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
          character_id BIGINT NOT NULL,slot BIGINT NOT NULL CHECK(slot BETWEEN 0 AND 29),
          quest_id BIGINT NOT NULL CHECK(quest_id BETWEEN 1 AND 29999),
          condition_state BIGINT NOT NULL DEFAULT 0 CHECK(condition_state BETWEEN 0 AND 4294967295),
          acceptance_id LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL DEFAULT '00000000000000000000000000000000' CHECK(
        """ + AcceptanceCheck("acceptance_id") + ")," + """
          __r95_acceptance LONGBLOB GENERATED ALWAYS AS
            (NULLIF(CAST(acceptance_id AS BINARY),CAST('00000000000000000000000000000000' AS BINARY))) PERSISTENT,
          PRIMARY KEY(character_id,slot),UNIQUE KEY character_active_quest_acceptance(character_id,__r95_acceptance),
          FOREIGN KEY(character_id) REFERENCES characters(id)
        ) ENGINE=InnoDB
        """;
    internal static string[] Tables => [CreateAccounts, CreateCharacters, CreateCompleted, CreateAccountCompleted, CreateSkills, CreateActive];
    internal const string CreateStrongwayClaims = """
        CREATE TABLE account_strongway2019_event_claims(
          __r95_rowid BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
          account VARBINARY(192) NOT NULL,
          spec_id BIGINT NOT NULL CHECK(spec_id BETWEEN 0 AND 4),
          period BIGINT NOT NULL CHECK(period>=0),
          character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
          claimed_at BIGINT NOT NULL CHECK(claimed_at>=0),
          mail_id BIGINT NOT NULL CHECK(mail_id>0),
          PRIMARY KEY(account,spec_id,period),
          CHECK((spec_id<2 AND period>0) OR (spec_id>=2 AND period=0))
        ) ENGINE=InnoDB
        """;
    // 原领奖资格不引用领取角色或邮件；历史来源被删除也不能重领。
    internal static string[] TablesFor(int businessVersion) => businessVersion switch
    {
        214 => Tables,
        215 => [.. Tables, CreateStrongwayClaims],
        _ => throw new InvalidDataException("Progress business version is not mapped")
    };
    internal static int RevisionFor(int businessVersion) => businessVersion switch
    {
        214 => PhysicalRevision, 215 => PhysicalRevision215,
        _ => throw new InvalidDataException("Progress business version is not mapped")
    };
    internal static string MappingFor(int businessVersion) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        TablesFor(businessVersion).Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
