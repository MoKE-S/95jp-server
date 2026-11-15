using Microsoft.Data.Sqlite;

namespace StorageMigration;

internal static class Tests
{
    internal static void Run(string output)
    {
        output = Path.GetFullPath(output);
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("New test directory required");
        Directory.CreateDirectory(output); int assertions = 0;
        void Check(bool ok) { assertions++; if (!ok) throw new InvalidOperationException("Transport boundary assertion failed"); }
        void Refuse(Action work)
        {
            bool rejected = false;
            try { work(); } catch (Exception error) when (error is InvalidDataException or IOException) { rejected = true; }
            Check(rejected);
        }
        string source = Path.Combine(output, "fixture.db");
        using (var db = SqliteSnapshot.Open(source, false))
        {
            using var command = db.CreateCommand(); command.CommandText = """
                CREATE TABLE parent(id INTEGER PRIMARY KEY AUTOINCREMENT,name TEXT COLLATE BINARY UNIQUE,
                  hi INTEGER,lo INTEGER,zero_text TEXT,zero_blob BLOB,optional INTEGER,version INTEGER NOT NULL DEFAULT 0,fp REAL,
                  derived INTEGER GENERATED ALWAYS AS (coalesce(optional,0)) STORED,
                  virtual_text TEXT GENERATED ALWAYS AS (name || '!') VIRTUAL);
                CREATE TABLE child(owner INTEGER REFERENCES parent(id) DEFERRABLE INITIALLY DEFERRED, payload TEXT CHECK(json_valid(payload)));
                CREATE TABLE mixed(value BLOB);
                CREATE INDEX named_partial ON parent(name) WHERE optional IS NOT NULL;
                CREATE TRIGGER counted AFTER INSERT ON child BEGIN UPDATE parent SET version=version+1 WHERE id=NEW.owner; END;
                INSERT INTO parent(id,name) VALUES(500,'deleted-high-water');DELETE FROM parent WHERE id=500;
                INSERT INTO parent(id,name,hi,lo,zero_text,zero_blob) VALUES(1,'汉字 A ',9223372036854775807,-9223372036854775808,'',X'');
                INSERT INTO parent(id,name,hi,lo) VALUES(2,'汉字 a',4294967295,9007199254740993);
                UPDATE parent SET fp=CASE id WHEN 1 THEN 1e999 ELSE -1e999 END;
                INSERT INTO child VALUES(1,'{"名字":"🙂","null":null,"number":9007199254740993}');
                INSERT INTO mixed VALUES(1),(1.5),('中文'),(X'00FF'),(NULL);
                PRAGMA user_version=214;
                """; command.ExecuteNonQuery();
        }
        string sha = CanonicalRows.HashFile(source), directory = Path.Combine(output, "package");
        var package = SqliteSnapshot.Export(source, sha, directory);
        Check(package.StageOnly && package.Tables.Length == 4 && package.UserVersion == 214);
        var loaded = PackageFiles.Load(directory); Check(package.SchemaSha256 == loaded.SchemaSha256);
        Check(package.Tables.Single(t => t.Name == "parent").Profiles.Single(p => p.Name == "hi").MaxInteger == long.MaxValue);
        Check(package.Tables.Single(t => t.Name == "parent").Profiles.Single(p => p.Name == "lo").MinInteger == long.MinValue);
        Check(package.Tables.Single(t => t.Name == "mixed").Profiles[0].StorageClasses.Count == 5);
        Check(package.Tables.Single(t => t.Name == "parent").Columns.Count(c => c.Hidden is 2 or 3) == 2);
        Check(package.Tables.Single(t => t.Name == "parent").Profiles.Single(p => p.Name == "fp").StorageClasses["Real"] == 2);
        Refuse(() => SqliteSnapshot.Export(source, new string('0', 64), Path.Combine(output, "wrong-sha")));
        Check(!Directory.Exists(Path.Combine(output, "wrong-sha")));
        Refuse(() => SqliteSnapshot.Export(source, sha, directory));
        string restored = Path.Combine(output, "restored");
        PackageFiles.Restore(directory, loaded, restored, (table, row) => PackageFiles.ReadRows(directory, table, row));
        Check(File.Exists(Path.Combine(restored, "receipt.json")));
        Refuse(() => PackageFiles.Restore(directory, loaded, restored, (table, row) => PackageFiles.ReadRows(directory, table, row)));
        using (var db = SqliteSnapshot.Open(Path.Combine(restored, "game.db"), false))
        {
            using var command = db.CreateCommand(); command.CommandText = "SELECT version FROM parent WHERE id=1"; Check(Convert.ToInt64(command.ExecuteScalar()) == 1);
            command.CommandText = "INSERT INTO parent(name) VALUES('新角色') RETURNING id"; Check(Convert.ToInt64(command.ExecuteScalar()) == 501);
            command.CommandText = "INSERT INTO child VALUES(1,'{}');SELECT version FROM parent WHERE id=1";
            command.ExecuteNonQuery(); command.CommandText = "SELECT version FROM parent WHERE id=1"; Check(Convert.ToInt64(command.ExecuteScalar()) == 2);
        }
        var rowTable = package.Tables.Single(t => t.Name == "parent"); string rowsPath = Path.Combine(directory, rowTable.DataFile);
        byte[] original = File.ReadAllBytes(rowsPath); var corrupt = original.ToArray(); corrupt[^1] ^= 1; File.WriteAllBytes(rowsPath, corrupt);
        Refuse(() => PackageFiles.Load(directory)); File.WriteAllBytes(rowsPath, original);
        // 事务晚失败必须留下原数据；恢复不会在失败处写完成receipt。
        string failed = Path.Combine(output, "late-failure");
        Refuse(() => PackageFiles.Restore(directory, loaded, failed, (table, row) =>
        {
            if (table.Name == "parent") throw new InvalidDataException("Injected late data failure");
            PackageFiles.ReadRows(directory, table, row);
        }));
        Check(!File.Exists(Path.Combine(failed, "receipt.json")));
        using (var db = SqliteSnapshot.Open(Path.Combine(failed, "game.db"), true))
        {
            using var command = db.CreateCommand(); command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table'";
            Check(Convert.ToInt64(command.ExecuteScalar()) == 0);
        }
        File.WriteAllBytes(source + "-wal", [1]);
        Refuse(() => SqliteSnapshot.Export(source, sha, Path.Combine(output, "active-wal"))); File.Delete(source + "-wal");
        Check(!Directory.Exists(Path.Combine(output, "active-wal")));
        foreach (var cell in new[] { new Cell(Kind.Null), new Cell(Kind.Integer, long.MinValue), new Cell(Kind.Text, Bytes: []), new Cell(Kind.Blob, Bytes: []) })
        {
            var encoded = CanonicalRows.Encode(cell); Check(CanonicalRows.Encode(CanonicalRows.Decode(encoded)).SequenceEqual(encoded));
        }
        Check(CanonicalRows.HashText("A ") != CanonicalRows.HashText("A"));
        JsonFiles.Create(Path.Combine(output, "selftest-receipt.json"), new { Assertions = assertions, Passed = true, RealMariaDbTest = false });
        Program.Print(new { State = "selftest_passed", Assertions = assertions, RealMariaDbTest = false });
    }
}
