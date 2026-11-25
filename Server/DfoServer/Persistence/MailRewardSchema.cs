// 定级：一级（请求号唯一性与持久回执）。属于管理元数据，不改变219业务表映射。
using System.Data.Common;
namespace DfoServer.Persistence;
internal static class MailRewardSchema
{
    internal const string Table = "__r95_mail_rewards";
    internal const string MariaDdl = """
        CREATE TABLE IF NOT EXISTS __r95_mail_rewards(
          source VARCHAR(3) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
          request_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
          request_digest CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
          account VARBINARY(192) NOT NULL,
          character_id BIGINT NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
          receipt_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
          PRIMARY KEY(source,request_id),
          CHECK(source IN ('gm','cdk')),
          CHECK(receipt_json IS NULL OR JSON_VALID(receipt_json))
        ) ENGINE=InnoDB
        """;
    internal static void ValidateMaria(DbConnection db)
    {
        using var query = db.CreateCommand();
        query.CommandText = "SELECT ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='__r95_mail_rewards'";
        if (query.ExecuteScalar() is not "InnoDB") throw new InvalidDataException("Mail reward receipt table is not transactional");
        query.CommandText = "SELECT COLUMN_NAME,DATA_TYPE,IS_NULLABLE,CHARACTER_MAXIMUM_LENGTH,COLLATION_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='__r95_mail_rewards' ORDER BY ORDINAL_POSITION";
        using (var rows = query.ExecuteReader())
        {
            (string Name, string Type, string Nullable, long? Length, string? Collation)[] columns = [
                ("source", "varchar", "NO", 3, "ascii_bin"), ("request_id", "char", "NO", 32, "ascii_bin"),
                ("request_digest", "char", "NO", 64, "ascii_bin"), ("account", "varbinary", "NO", 192, null),
                ("character_id", "bigint", "NO", null, null), ("receipt_json", "longtext", "YES", 4294967295, "utf8mb4_nopad_bin")];
            foreach (var column in columns)
                if (!rows.Read() || rows.GetString(0) != column.Name || rows.GetString(1) != column.Type || rows.GetString(2) != column.Nullable ||
                    (rows.IsDBNull(3) ? (long?)null : rows.GetInt64(3)) != column.Length ||
                    (rows.IsDBNull(4) ? null : rows.GetString(4)) != column.Collation)
                    throw new InvalidDataException("Mail reward receipt column mapping differs");
            if (rows.Read()) throw new InvalidDataException("Mail reward receipt table has unexpected columns");
        }
        query.CommandText = "SELECT COLUMN_NAME,NON_UNIQUE,SUB_PART FROM information_schema.STATISTICS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='__r95_mail_rewards' AND INDEX_NAME='PRIMARY' ORDER BY SEQ_IN_INDEX";
        using var keys = query.ExecuteReader();
        foreach (string name in new[] { "source", "request_id" })
            if (!keys.Read() || keys.GetString(0) != name || keys.GetInt32(1) != 0 || !keys.IsDBNull(2))
                throw new InvalidDataException("Mail reward request identity index differs");
        if (keys.Read()) throw new InvalidDataException("Mail reward request identity index differs");
    }
    internal const string SqliteDdl = """
        CREATE TABLE IF NOT EXISTS __r95_mail_rewards(
          source TEXT NOT NULL CHECK(source IN ('gm','cdk')),
          request_id TEXT NOT NULL CHECK(length(request_id)=32),
          request_digest TEXT NOT NULL CHECK(length(request_digest)=64),
          account TEXT NOT NULL,character_id INTEGER NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
          receipt_json TEXT CHECK(receipt_json IS NULL OR json_valid(receipt_json)),
          PRIMARY KEY(source,request_id)
        )
        """;
}
