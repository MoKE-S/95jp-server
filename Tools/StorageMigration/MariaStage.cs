using System.Data;
using System.Diagnostics;
using MySqlConnector;

namespace StorageMigration;

internal sealed record ConnectionFile(string ConnectionString, string Purpose);
internal sealed record TableResult(string Name, long Rows, string Sha256, long Milliseconds);

internal static class MariaStage
{
    internal static string Schema(Package package) => "r95_stage_" + package.RunId;
    internal static string Quote(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";
    internal static string Qualified(Package package, string table) => Quote(Schema(package)) + "." + Quote(table);
    static string Mode(Table table, int ordinal)
    {
        var kinds = table.Profiles[ordinal].StorageClasses.Where(k => k.Key != "Null" && k.Value != 0).Select(k => k.Key).ToArray();
        if (kinds.Length > 1) return "Encoded";
        // REAL的运输保留IEEE位值；MariaDB DOUBLE不能承诺无穷值或负零的逐值保全。
        if (kinds.Length == 1) return kinds[0] == "Real" ? "Encoded" : kinds[0];
        return table.Columns[ordinal].Declaration.ToUpperInvariant() switch
        {
            "INTEGER" => "Integer", "TEXT" => "Text", "BLOB" => "Blob", _ => "Encoded"
        };
    }
    internal static MySqlConnection Open(string path)
    {
        var config = JsonFiles.Read<ConnectionFile>(path);
        if (config.Purpose != "isolated-r95-migration") throw new InvalidDataException("Isolated connection configuration required");
        var settings = new MySqlConnectionStringBuilder(config.ConnectionString)
        {
            Database = "", Pooling = false, AllowLoadLocalInfile = false, ConnectionTimeout = 5,
            DefaultCommandTimeout = 30, AllowUserVariables = false
        };
        var db = new MySqlConnection(settings.ConnectionString);
        try
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "SET SESSION sql_mode='STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION';SET NAMES utf8mb4 COLLATE utf8mb4_nopad_bin";
            cmd.ExecuteNonQuery(); return db;
        }
        catch { db.Dispose(); throw; }
    }
    static MySqlCommand Command(MySqlConnection db, MySqlTransaction? tx, string sql)
    {
        var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; return cmd;
    }
    static void Execute(MySqlConnection db, MySqlTransaction? tx, string sql)
    {
        using var cmd = Command(db, tx, sql); cmd.ExecuteNonQuery();
    }
    internal static TableResult[] Import(string directory, Package package, string connectionFile, Action<string, long>? afterRow = null)
    {
        using var db = Open(connectionFile);
        using (var exists = Command(db, null, "SELECT count(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@name"))
        {
            exists.Parameters.AddWithValue("@name", Schema(package));
            if (Convert.ToInt64(exists.ExecuteScalar()) != 0) throw new InvalidDataException("Target run schema already exists");
        }
        // CREATE失败/响应不明不自动DROP。仅创建唯一run目标，绝不接受生产库名。
        Execute(db, null, "CREATE DATABASE " + Quote(Schema(package)) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin");
        string meta = Qualified(package, "__r95_migration_meta");
        Execute(db, null, "CREATE TABLE " + meta + "(id INT PRIMARY KEY,phase VARCHAR(32) NOT NULL,source_sha256 CHAR(64) NOT NULL,manifest LONGTEXT NOT NULL) ENGINE=InnoDB");
        Execute(db, null, "CREATE TABLE " + Qualified(package, "__r95_migration_tables") +
            "(table_name VARCHAR(64) COLLATE utf8mb4_nopad_bin PRIMARY KEY,row_count BIGINT NOT NULL,data_sha256 CHAR(64) NOT NULL) ENGINE=InnoDB");
        using (var insert = Command(db, null, "INSERT INTO " + meta + " VALUES(1,'copying',@sha,@manifest)"))
        {
            insert.Parameters.AddWithValue("@sha", package.SourceSha256);
            insert.Parameters.AddWithValue("@manifest", System.Text.Json.JsonSerializer.Serialize(package, JsonFiles.Options)); insert.ExecuteNonQuery();
        }
        var results = new List<TableResult>();
        foreach (var table in package.Tables)
        {
            var clock = Stopwatch.StartNew();
            string[] modes = table.Columns.Select((_, i) => Mode(table, i)).ToArray();
            string definitions = string.Join(',', table.Columns.Select((c, i) => Quote(c.Name) + " " + (modes[i] switch
            {
                "Integer" => "BIGINT", "Real" => "DOUBLE", "Text" => "LONGTEXT COLLATE utf8mb4_nopad_bin", _ => "LONGBLOB"
            }) + " NULL"));
            Execute(db, null, "CREATE TABLE " + Qualified(package, table.Name) + "(__r95_rowid BIGINT NOT NULL PRIMARY KEY," + definitions + ") ENGINE=InnoDB");
            using var tx = db.BeginTransaction(IsolationLevel.ReadCommitted);
            using var command = Command(db, tx, "INSERT INTO " + Qualified(package, table.Name) +
                "(__r95_rowid," + string.Join(',', table.Columns.Select(c => Quote(c.Name))) + ") VALUES(@rowid," +
                string.Join(',', table.Columns.Select((_, i) => "@p" + i)) + ")");
            command.Parameters.AddWithValue("@rowid", 0L);
            for (int i = 0; i < table.Columns.Length; i++) command.Parameters.Add(new MySqlParameter("@p" + i, modes[i] switch
            {
                "Integer" => MySqlDbType.Int64, "Real" => MySqlDbType.Double, "Text" => MySqlDbType.LongText, _ => MySqlDbType.LongBlob
            }));
            command.Prepare();
            string copied = CanonicalRows.HashRows(table.Columns.Length, table.Rows, writer => PackageFiles.ReadRows(directory, table, (rowid, cells) =>
            {
                command.Parameters[0].Value = rowid; writer.Write(rowid);
                for (int i = 0; i < cells.Length; i++)
                {
                    CanonicalRows.WriteCell(writer, cells[i]);
                    command.Parameters[i + 1].Value = modes[i] == "Encoded" && cells[i].Kind != Kind.Null ? CanonicalRows.Encode(cells[i]) : cells[i].DatabaseValue;
                }
                if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("Stage insert did not affect one row");
                afterRow?.Invoke(table.Name, rowid);
            }));
            if (copied != table.DataSha256) throw new InvalidDataException("Package changed during import");
            VerifyTable(db, tx, package, table);
            // 回执与该表数据原子提交；COMMIT应答不明时只能检查现场，不能重放已有run。
            using (var record = Command(db, tx, "INSERT INTO " + Qualified(package, "__r95_migration_tables") +
                "(table_name,row_count,data_sha256) VALUES(@name,@rows,@sha)"))
            {
                record.Parameters.AddWithValue("@name", table.Name);
                record.Parameters.AddWithValue("@rows", table.Rows);
                record.Parameters.AddWithValue("@sha", table.DataSha256);
                record.ExecuteNonQuery();
            }
            tx.Commit(); results.Add(new(table.Name, table.Rows, table.DataSha256, clock.ElapsedMilliseconds));
        }
        using (var tx = db.BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true))
        {
            CheckMeta(db, tx, package, "copying"); CheckStructure(db, tx, package); foreach (var table in package.Tables) VerifyTable(db, tx, package, table); tx.Commit();
        }
        using (var validate = Command(db, null, "UPDATE " + meta + " SET phase='transport_verified' WHERE id=1 AND phase='copying' AND source_sha256=@sha"))
        {
            validate.Parameters.AddWithValue("@sha", package.SourceSha256);
            if (validate.ExecuteNonQuery() != 1) throw new InvalidDataException("Stage phase transition failed");
        }
        return [.. results];
    }
    static void CheckMeta(MySqlConnection db, MySqlTransaction tx, Package package, string phase)
    {
        using var cmd = Command(db, tx, "SELECT phase,source_sha256,manifest FROM " + Qualified(package, "__r95_migration_meta") + " WHERE id=1"); using var r = cmd.ExecuteReader();
        if (!r.Read() || r.GetString(0) != phase || r.GetString(1) != package.SourceSha256 ||
            r.GetString(2) != System.Text.Json.JsonSerializer.Serialize(package, JsonFiles.Options) || r.Read())
            throw new InvalidDataException("Stage manifest/phase identity mismatch");
    }
    internal static TableResult[] Verify(string directory, Package package, string config)
    {
        using var db = Open(config); using var tx = db.BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
        CheckMeta(db, tx, package, "transport_verified"); CheckStructure(db, tx, package); var result = new List<TableResult>();
        foreach (var table in package.Tables)
        {
            var clock = Stopwatch.StartNew(); VerifyTable(db, tx, package, table);
            result.Add(new(table.Name, table.Rows, table.DataSha256, clock.ElapsedMilliseconds));
        }
        tx.Commit(); return [.. result];
    }
    static void VerifyTable(MySqlConnection db, MySqlTransaction tx, Package package, Table table)
    {
        using var count = Command(db, tx, "SELECT count(*) FROM " + Qualified(package, table.Name));
        if (Convert.ToInt64(count.ExecuteScalar()) != table.Rows) throw new InvalidDataException("Stage row count mismatch");
        long n = 0;
        string hash = CanonicalRows.HashRows(table.Columns.Length, table.Rows, writer => ReadRows(db, tx, package, table, (rowid, cells) =>
        {
            writer.Write(rowid); foreach (var cell in cells) CanonicalRows.WriteCell(writer, cell); n++;
        }));
        if (n != table.Rows || hash != table.DataSha256) throw new InvalidDataException("Stage values/rowids differ");
    }
    static void ReadRows(MySqlConnection db, MySqlTransaction tx, Package package, Table table, Action<long, Cell[]> row)
    {
        string[] modes = table.Columns.Select((_, i) => Mode(table, i)).ToArray();
        using var cmd = Command(db, tx, "SELECT __r95_rowid," + string.Join(',', table.Columns.Select(c => Quote(c.Name))) +
            " FROM " + Qualified(package, table.Name) + " ORDER BY __r95_rowid"); using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var cells = new Cell[table.Columns.Length];
            for (int i = 0; i < cells.Length; i++)
                cells[i] = r.IsDBNull(i + 1) ? new(Kind.Null) : modes[i] switch
                {
                    "Integer" => new(Kind.Integer, r.GetInt64(i + 1)),
                    "Real" => new(Kind.Real, Real: r.GetDouble(i + 1)),
                    "Text" => new(Kind.Text, Bytes: Cell.Utf8.GetBytes(r.GetString(i + 1))),
                    "Blob" => new(Kind.Blob, Bytes: (byte[])r.GetValue(i + 1)),
                    _ => CanonicalRows.Decode((byte[])r.GetValue(i + 1))
                };
            row(r.GetInt64(0), cells);
        }
    }
    internal static void Restore(string directory, Package package, string config, string output)
    {
        using var db = Open(config); using var tx = db.BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
        CheckMeta(db, tx, package, "transport_verified"); CheckStructure(db, tx, package);
        foreach (var table in package.Tables) VerifyTable(db, tx, package, table);
        PackageFiles.Restore(directory, package, output, (table, row) => ReadRows(db, tx, package, table, row)); tx.Commit();
    }

    static void CheckStructure(MySqlConnection db, MySqlTransaction tx, Package package)
    {
        using (var tables = Command(db, tx, "SELECT TABLE_NAME,ENGINE,TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA=@schema"))
        {
            tables.Parameters.AddWithValue("@schema", Schema(package));
            var expected = package.Tables.Select(t => t.Name).Append("__r95_migration_meta").Append("__r95_migration_tables").ToHashSet(StringComparer.Ordinal);
            using (var r = tables.ExecuteReader())
            {
                while (r.Read())
                {
                    if (!expected.Remove(r.GetString(0)) || r.IsDBNull(1) || r.GetString(1) != "InnoDB" || r.GetString(2) != "BASE TABLE")
                        throw new InvalidDataException("Stage table structure mismatch");
                }
            }
            if (expected.Count != 0) throw new InvalidDataException("Stage table structure mismatch");
            tables.CommandText = "SELECT count(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=@schema";
            if (Convert.ToInt64(tables.ExecuteScalar()) != 0) throw new InvalidDataException("Stage must not contain business triggers");
        }
        using (var ledger = Command(db, tx, "SELECT table_name,row_count,data_sha256 FROM " + Qualified(package, "__r95_migration_tables")))
        using (var r = ledger.ExecuteReader())
        {
            var expected = package.Tables.ToDictionary(t => t.Name, StringComparer.Ordinal);
            while (r.Read())
            {
                if (!expected.Remove(r.GetString(0), out var table) || r.GetInt64(1) != table.Rows || r.GetString(2) != table.DataSha256)
                    throw new InvalidDataException("Stage committed table ledger mismatch");
            }
            if (expected.Count != 0) throw new InvalidDataException("Stage committed table ledger incomplete");
        }
        foreach (var table in package.Tables)
        {
            using var columns = Command(db, tx, "SELECT COLUMN_NAME,DATA_TYPE,COLLATION_NAME,IS_NULLABLE,COLUMN_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=@schema AND TABLE_NAME=@table ORDER BY ORDINAL_POSITION");
            columns.Parameters.AddWithValue("@schema", Schema(package)); columns.Parameters.AddWithValue("@table", table.Name);
            using (var r = columns.ExecuteReader())
            {
                if (!r.Read() || r.GetString(0) != "__r95_rowid" || r.GetString(1) != "bigint" || r.GetString(3) != "NO" ||
                    r.GetString(4).Contains("unsigned", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Stage row identity structure mismatch");
                for (int i = 0; i < table.Columns.Length; i++)
                {
                    string mode = Mode(table, i), expected = mode switch { "Integer" => "bigint", "Real" => "double", "Text" => "longtext", _ => "longblob" };
                    if (!r.Read() || r.GetString(0) != table.Columns[i].Name || r.GetString(1) != expected || r.GetString(3) != "YES" ||
                        r.GetString(4).Contains("unsigned", StringComparison.OrdinalIgnoreCase) ||
                        mode == "Text" && (r.IsDBNull(2) || r.GetString(2) != "utf8mb4_nopad_bin"))
                        throw new InvalidDataException("Stage column mapping mismatch");
                }
                if (r.Read()) throw new InvalidDataException("Unexpected stage column");
            }
            using var indexes = Command(db, tx, "SELECT INDEX_NAME,COLUMN_NAME,NON_UNIQUE FROM information_schema.STATISTICS WHERE TABLE_SCHEMA=@schema AND TABLE_NAME=@table ORDER BY INDEX_NAME,SEQ_IN_INDEX");
            indexes.Parameters.AddWithValue("@schema", Schema(package));
            indexes.Parameters.AddWithValue("@table", table.Name);
            using var key = indexes.ExecuteReader();
            if (!key.Read() || key.GetString(0) != "PRIMARY" || key.GetString(1) != "__r95_rowid" || key.GetInt32(2) != 0 || key.Read())
                throw new InvalidDataException("Stage row identity key mismatch");
        }
    }
}
