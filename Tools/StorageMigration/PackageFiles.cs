using Microsoft.Data.Sqlite;

namespace StorageMigration;

internal static class PackageFiles
{
    internal static Package Load(string directory)
    {
        var package = JsonFiles.Read<Package>(Path.Combine(directory, "manifest.json"));
        if (package.Format != 1 || !Guid.TryParseExact(package.RunId, "N", out _) || !package.StageOnly ||
            package.SchemaSha256 != SqliteSnapshot.SchemaHash(package.Objects) ||
            package.Tables.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != package.Tables.Length ||
            package.Objects.Count(o => o.Type == "table") != package.Tables.Length)
            throw new InvalidDataException("Invalid transport manifest");
        foreach (var table in package.Tables)
        {
            if (table.Rows < 0 || table.Name.StartsWith("__r95_", StringComparison.OrdinalIgnoreCase) ||
                table.Columns.Length == 0 || table.Profiles.Length != table.Columns.Length ||
                table.Columns.Any(c => c.Hidden is not (0 or 2 or 3) || c.Name.StartsWith("__r95_", StringComparison.OrdinalIgnoreCase) || c.Name.Equals("_rowid_", StringComparison.OrdinalIgnoreCase)) ||
                table.Columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != table.Columns.Length ||
                table.DataFile != Path.GetFileName(table.DataFile) || table.DataFile.IndexOfAny(['/', '\\']) >= 0 ||
                package.Objects.Count(o => o.Type == "table" && o.Name == table.Name && o.Sql == table.Sql) != 1)
                throw new InvalidDataException("Invalid table mapping");
            string path = Path.Combine(directory, table.DataFile);
            if (CanonicalRows.HashFile(path) != table.DataSha256) throw new InvalidDataException("Row file SHA mismatch");
            // 整包预读再连接目标，坏数据包不创建半份目标。导入时还会在事务内按摘要复核。
            ReadRows(directory, table, static (rowid, cells) =>
            {
                foreach (var cell in cells)
                    if (cell.Kind == Kind.Text) _ = Cell.Utf8.GetString(cell.Bytes!);
            });
        }
        return package;
    }

    internal static void ReadRows(string directory, Table table, Action<long, Cell[]> row)
    {
        using var stream = new FileStream(Path.Combine(directory, table.DataFile), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream); CanonicalRows.ReadHeader(reader, table.Columns.Length, table.Rows);
        long? last = null;
        for (long n = 0; n < table.Rows; n++)
        {
            long rowid = reader.ReadInt64();
            if (last is { } previous && rowid <= previous) throw new InvalidDataException("Row identity is not strictly ordered");
            var cells = new Cell[table.Columns.Length];
            for (int i = 0; i < cells.Length; i++) cells[i] = CanonicalRows.ReadCell(reader);
            row(rowid, cells); last = rowid;
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Row file has trailing bytes");
    }

    internal static void Restore(string directory, Package package, string output, Action<Table, Action<long, Cell[]>> read)
    {
        output = Path.GetFullPath(output);
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("New restore directory required");
        Directory.CreateDirectory(output); JsonFiles.Create(Path.Combine(output, "intent.json"), new { package.RunId, package.SourceSha256, State = "restoring", package.StageOnly });
        string database = Path.Combine(output, "game.db");
        // 先独占创建文件，绝不打开/覆盖用户已有库。
        using (new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var db = SqliteSnapshot.Open(database, readOnly: false);
        using (var command = SqliteSnapshot.Command(db, null, "PRAGMA foreign_keys=OFF")) command.ExecuteNonQuery();
        using (var tx = db.BeginTransaction())
        {
            foreach (var table in package.Tables.Where(t => t.Name != "sqlite_sequence"))
            {
                using var create = SqliteSnapshot.Command(db, tx, table.Sql); create.ExecuteNonQuery();
            }
            foreach (var table in package.Tables.Where(t => t.Name != "sqlite_sequence")) Insert(table);
            if (package.Tables.SingleOrDefault(t => t.Name == "sqlite_sequence") is { } sequence)
            {
                using var clear = SqliteSnapshot.Command(db, tx, "DELETE FROM sqlite_sequence"); clear.ExecuteNonQuery(); Insert(sequence);
            }
            foreach (var obj in package.Objects.Where(o => o.Type is "index" or "trigger" && o.Sql is not null))
            {
                using var command = SqliteSnapshot.Command(db, tx, obj.Sql!); command.ExecuteNonQuery();
            }
            using (var version = SqliteSnapshot.Command(db, tx, "PRAGMA user_version=" + package.UserVersion + ";PRAGMA application_id=" + package.ApplicationId)) version.ExecuteNonQuery();
            SqliteSnapshot.Check(db, tx);
            if (SqliteSnapshot.SchemaHash(SqliteSnapshot.Objects(db, tx)) != package.SchemaSha256) throw new InvalidDataException("Restored schema differs");
            foreach (var table in package.Tables)
            {
                string digest = CanonicalRows.HashRows(table.Columns.Length, table.Rows, writer =>
                    SqliteSnapshot.ReadRows(db, tx, table.Name, table.Columns, (rowid, cells) =>
                    {
                        writer.Write(rowid); foreach (var cell in cells) CanonicalRows.WriteCell(writer, cell);
                    }));
                if (digest != table.DataSha256) throw new InvalidDataException("Restored values differ");
            }
            tx.Commit();

            void Insert(Table table)
            {
                // 生成列保留其源DDL与观测值；回SQLite时只写普通列，生成后再逐值比较。
                int[] writable = table.Columns.Select((c, i) => (c, i)).Where(p => p.c.Hidden == 0).Select(p => p.i).ToArray();
                using var insert = SqliteSnapshot.Command(db, tx, "INSERT INTO " + SqliteSnapshot.Quote(table.Name) +
                    "(_rowid_," + string.Join(',', writable.Select(i => SqliteSnapshot.Quote(table.Columns[i].Name))) + ") VALUES(@rowid," +
                    string.Join(',', writable.Select(i => "@p" + i)) + ")");
                insert.Parameters.AddWithValue("@rowid", 0L);
                foreach (int i in writable) insert.Parameters.AddWithValue("@p" + i, DBNull.Value);
                read(table, (rowid, cells) =>
                {
                    insert.Parameters[0].Value = rowid;
                    for (int i = 0; i < writable.Length; i++) insert.Parameters[i + 1].Value = cells[writable[i]].DatabaseValue;
                    if (insert.ExecuteNonQuery() != 1) throw new InvalidDataException("Restore did not insert exactly one row");
                });
            }
        }
        using (var command = SqliteSnapshot.Command(db, null, "PRAGMA foreign_keys=ON")) command.ExecuteNonQuery();
        SqliteSnapshot.Check(db, null);
        JsonFiles.Create(Path.Combine(output, "receipt.json"), new { State = "restored_verified", package.RunId, package.SourceSha256, package.SchemaSha256,
            Tables = package.Tables.Length, Rows = package.Tables.Sum(t => t.Rows), ForeignKeyViolations = 0, SourceFileByteIdentityClaim = false,
            ValuesAndRowidsEqual = true, RuntimeCompatibleClaim = false });
    }
}
