using Microsoft.Data.Sqlite;

namespace StorageMigration;

internal static class SqliteSnapshot
{
    internal static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    internal static SqliteConnection Open(string path, bool readOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path), Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false, DefaultTimeout = 5
        }.ToString());
        connection.Open(); return connection;
    }
    internal static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql)
    {
        var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; return command;
    }
    internal static SchemaObject[] Objects(SqliteConnection db, SqliteTransaction? tx)
    {
        using var command = Command(db, tx, "SELECT type,name,tbl_name,sql FROM sqlite_schema ORDER BY type,name");
        using var rows = command.ExecuteReader(); var objects = new List<SchemaObject>();
        while (rows.Read()) objects.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3)));
        return [.. objects];
    }
    internal static string SchemaHash(SchemaObject[] objects) => CanonicalRows.HashText(System.Text.Json.JsonSerializer.Serialize(objects));

    internal static Package Export(string source, string expectedSha256, string output)
    {
        source = Path.GetFullPath(source); output = Path.GetFullPath(output);
        if (!File.Exists(source) || File.Exists(output) || Directory.Exists(output)) throw new IOException("Offline source and new output directory required");
        // 必须是冻结副本；拒绝活WAL而不是只复制主文件。SHA校验在读取前/后各做一次。
        if (File.Exists(source + "-wal") && new FileInfo(source + "-wal").Length != 0)
            throw new InvalidDataException("Active WAL is not an offline snapshot");
        using var heldFile = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (CanonicalRows.HashFile(source) != expectedSha256) throw new InvalidDataException("Snapshot SHA mismatch");
        using var db = Open(source, readOnly: true); using var tx = db.BeginTransaction(deferred: true);
        Check(db, tx);
        var objects = Objects(db, tx);
        if (objects.Any(o => o.Type is not ("table" or "index" or "trigger")))
            throw new InvalidDataException("Unsupported schema object in this transport version");
        Directory.CreateDirectory(output);
        JsonFiles.Create(Path.Combine(output, "intent.json"), new { Format = 1, ExpectedSha256 = expectedSha256, StageOnly = true });
        var tables = new List<Table>(); int ordinal = 0;
        foreach (var table in objects.Where(o => o.Type == "table"))
        {
            if (table.Sql is null || table.Name.StartsWith("__r95_", StringComparison.OrdinalIgnoreCase) || table.Sql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsupported row identity");
            var columns = ReadColumns(db, tx, table.Name);
            if (columns.Any(c => c.Hidden is not (0 or 2 or 3) || c.Name.Equals("_rowid_", StringComparison.OrdinalIgnoreCase) || c.Name.StartsWith("__r95_", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Hidden/reserved columns need explicit mapping");
            var foreignKeys = ReadForeignKeys(db, tx, table.Name);
            var indexes = ReadIndexes(db, tx, table.Name);
            using var count = Command(db, tx, "SELECT count(*) FROM " + Quote(table.Name)); long rows = (long)count.ExecuteScalar()!;
            string dataFile = "table-" + ordinal++.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + ".rows";
            var profiles = columns.Select(c => new ColumnProfile(c.Name, new(), 0, null, null)).ToArray();
            using (var file = new FileStream(Path.Combine(output, dataFile), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file))
            {
                CanonicalRows.Header(writer, columns.Length, rows);
                ReadRows(db, tx, table.Name, columns, (rowid, cells) =>
                {
                    writer.Write(rowid);
                    for (int i = 0; i < cells.Length; i++)
                    {
                        var cell = cells[i]; CanonicalRows.WriteCell(writer, cell); var previous = profiles[i];
                        string kind = cell.Kind.ToString(); previous.StorageClasses[kind] = previous.StorageClasses.GetValueOrDefault(kind) + 1;
                        profiles[i] = previous with
                        {
                            MaxBytes = Math.Max(previous.MaxBytes, cell.Bytes?.LongLength ?? 0),
                            MinInteger = cell.Kind == Kind.Integer ? Math.Min(previous.MinInteger ?? cell.Integer, cell.Integer) : previous.MinInteger,
                            MaxInteger = cell.Kind == Kind.Integer ? Math.Max(previous.MaxInteger ?? cell.Integer, cell.Integer) : previous.MaxInteger
                        };
                    }
                });
            }
            tables.Add(new(table.Name, table.Sql, columns, foreignKeys, indexes, rows, dataFile, CanonicalRows.HashFile(Path.Combine(output, dataFile)), profiles));
        }
        using var version = Command(db, tx, "PRAGMA user_version"); using var application = Command(db, tx, "PRAGMA application_id");
        var package = new Package(1, Guid.NewGuid().ToString("N"), expectedSha256, Convert.ToInt32(version.ExecuteScalar()),
            Convert.ToInt32(application.ExecuteScalar()), SchemaHash(objects), objects, [.. tables], StageOnly: true);
        if (CanonicalRows.HashFile(source) != expectedSha256) throw new InvalidDataException("Snapshot changed during export");
        JsonFiles.Create(Path.Combine(output, "manifest.json"), package); return package;
    }

    internal static Column[] ReadColumns(SqliteConnection db, SqliteTransaction? tx, string table)
    {
        using var cmd = Command(db, tx, "PRAGMA table_xinfo(" + Quote(table) + ")"); using var reader = cmd.ExecuteReader(); var result = new List<Column>();
        while (reader.Read()) result.Add(new(reader.GetString(1), reader.GetString(2), reader.GetInt32(3) != 0,
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5), reader.GetInt32(6)));
        return [.. result];
    }
    static ForeignKey[] ReadForeignKeys(SqliteConnection db, SqliteTransaction tx, string table)
    {
        using var cmd = Command(db, tx, "PRAGMA foreign_key_list(" + Quote(table) + ")"); using var reader = cmd.ExecuteReader(); var result = new List<ForeignKey>();
        while (reader.Read()) result.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
        return [.. result];
    }
    static Index[] ReadIndexes(SqliteConnection db, SqliteTransaction tx, string table)
    {
        var result = new List<Index>();
        using (var cmd = Command(db, tx, "PRAGMA index_list(" + Quote(table) + ")"))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) result.Add(new(reader.GetString(1), reader.GetInt32(2) != 0, reader.GetString(3), reader.GetInt32(4) != 0, []));
        for (int i = 0; i < result.Count; i++)
        {
            using var cmd = Command(db, tx, "PRAGMA index_xinfo(" + Quote(result[i].Name) + ")"); using var reader = cmd.ExecuteReader(); var cols = new List<IndexColumn>();
            while (reader.Read()) cols.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3) != 0, reader.IsDBNull(4) ? "BINARY" : reader.GetString(4), reader.GetInt32(5) != 0));
            result[i] = result[i] with { Columns = [.. cols] };
        }
        // index_list的枚举位置随创建顺序变化，不属于索引身份；元数据按名称稳定排序。
        return [.. result.OrderBy(index => index.Name, StringComparer.Ordinal)];
    }
    internal static void ReadRows(SqliteConnection db, SqliteTransaction? tx, string table, Column[] columns, Action<long, Cell[]> row)
    {
        string projection = string.Join(",", columns.Select(c => "typeof(" + Quote(c.Name) + "),CASE WHEN typeof(" + Quote(c.Name) + ")='text' THEN CAST(" + Quote(c.Name) + " AS BLOB) ELSE " + Quote(c.Name) + " END"));
        using var cmd = Command(db, tx, "SELECT _rowid_," + projection + " FROM " + Quote(table) + " ORDER BY _rowid_"); using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var cells = new Cell[columns.Length];
            for (int i = 0; i < cells.Length; i++)
            {
                int type = i * 2 + 1, value = type + 1;
                cells[i] = reader.GetString(type) switch
                {
                    "null" => new(Kind.Null),
                    "integer" => new(Kind.Integer, reader.GetInt64(value)),
                    "real" => new(Kind.Real, Real: reader.GetDouble(value)),
                    "text" => new(Kind.Text, Bytes: (byte[])reader.GetValue(value)),
                    "blob" => new(Kind.Blob, Bytes: (byte[])reader.GetValue(value)),
                    _ => throw new InvalidDataException("Unknown SQLite storage class")
                };
            }
            row(reader.GetInt64(0), cells);
        }
    }
    internal static void Check(SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = Command(db, tx, "PRAGMA integrity_check"); using (var r = cmd.ExecuteReader())
        {
            if (!r.Read() || r.GetString(0) != "ok" || r.Read()) throw new InvalidDataException("Source integrity check failed");
        }
        cmd.CommandText = "PRAGMA foreign_key_check"; using var violations = cmd.ExecuteReader();
        if (violations.Read()) throw new InvalidDataException("Source contains foreign key violations");
    }
}
