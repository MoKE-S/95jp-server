using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using DfoServer.Persistence;

namespace DfoServer.Development;

// 只为显式冻结源生成新副本；不打开原源的SQLite连接，也不启动监听或加载PVF。
internal static class StorageSourceCopy
{
    sealed record Options(string Purpose, string Source, string ExpectedSha256, string OutputDirectory);
    internal static void Run(string configuration)
    {
        var options = JsonSerializer.Deserialize<Options>(File.ReadAllText(configuration)) ?? throw new InvalidDataException("Source copy configuration required");
        if (options.Purpose != "offline-r95-migration-source-copy") throw new InvalidDataException("Explicit offline source copy purpose required");
        string source = Path.GetFullPath(options.Source), output = Path.GetFullPath(options.OutputDirectory);
        if (File.Exists(output) || Directory.Exists(output)) throw new IOException("New source copy directory required");
        if (File.Exists(source + "-wal") && new FileInfo(source + "-wal").Length != 0) throw new InvalidDataException("Live WAL is not a frozen migration source");
        using var held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        string Hash() { held.Position = 0; return Convert.ToHexStringLower(SHA256.HashData(held)); }
        if (Hash() != options.ExpectedSha256) throw new InvalidDataException("Frozen source SHA differs");
        held.Position = 0; byte[] header = new byte[64]; held.ReadExactly(header);
        int sourceVersion = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(60, 4));
        if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || sourceVersion is not (214 or 215))
            throw new InvalidDataException("Reviewed source version 214 or 215 required");
        Directory.CreateDirectory(output); string copy = Path.Combine(output, "game.db");
        using (var destination = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { held.Position = 0; held.CopyTo(destination); }
        var database = new SqliteGameDatabase(copy);
        long tables;
        using (var db = database.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version";
            if (command.ExecuteScalar() is not long version || version != GameSchema219.BusinessVersion)
                throw new InvalidDataException("Target copy did not reach reviewed version 219");
            command.CommandText = "PRAGMA foreign_key_check";
            using (var rows = command.ExecuteReader())
                if (rows.Read()) throw new InvalidDataException("Upgraded copy has foreign key violations");
            command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table'"; tables = (long)command.ExecuteScalar()!;
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)"; command.ExecuteNonQuery();
        }
        if (Hash() != options.ExpectedSha256) throw new InvalidDataException("Frozen source identity changed");
        using var copied = File.OpenRead(copy);
        var receipt = new { State = "source_copy_upgraded", SourceVersion = sourceVersion, TargetVersion = GameSchema219.BusinessVersion, Tables = tables,
            SourceSha256 = options.ExpectedSha256, CopySha256 = Convert.ToHexStringLower(SHA256.HashData(copied)),
            SourceUnchanged = true, DataValuesVerified = false, ProductionModified = false };
        using (var file = new FileStream(Path.Combine(output, "receipt.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(file, receipt);
        Console.WriteLine(JsonSerializer.Serialize(receipt));
    }
}
