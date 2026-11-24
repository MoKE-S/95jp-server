using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

// 账号物理映射由运行仓储与离线迁入工具共享；account_only不是全游戏ready。
internal static class AccountSchemaDefinition
{
    internal static string RuntimeWriterLockName(string schema) => "dfo95:" + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(schema.ToLowerInvariant())))[..58];

    internal const int PhysicalRevision = 1;
    internal const int BusinessVersion = 214;
    internal const string Scope = "account_only";
    internal const string CreateRuntimeFence = "CREATE TABLE __r95_runtime_writer(id INT NOT NULL PRIMARY KEY CHECK(id=1)) ENGINE=InnoDB";
    internal const string SqliteAccountsSha256 = "dd7004961d274f280018dca0b179989bf39e9dd4757a273c57ca7bab0c542dcc";
    internal const string CreateAccounts = """
        CREATE TABLE accounts(
          __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
          account_id LONGBLOB NULL,
          salt LONGBLOB NOT NULL,
          password_hash LONGBLOB NOT NULL,
          iterations BIGINT NOT NULL,
          disabled BIGINT NOT NULL DEFAULT 0,
          revision BIGINT NOT NULL DEFAULT 1,
          UNIQUE KEY uq_accounts_account_id(account_id)
        ) ENGINE=InnoDB
        """;
    internal const string CreateMetadata = """
        CREATE TABLE __r95_account_schema(
          id INT NOT NULL PRIMARY KEY,
          physical_revision INT NOT NULL,
          business_version INT NOT NULL,
          scope VARCHAR(32) NOT NULL,
          phase VARCHAR(32) NOT NULL,
          source_sha256 CHAR(64) NOT NULL,
          mapping_sha256 CHAR(64) NOT NULL
        ) ENGINE=InnoDB
        """;
}
