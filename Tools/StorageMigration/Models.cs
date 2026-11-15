using System.Text.Json;

namespace StorageMigration;

internal sealed record SchemaObject(string Type, string Name, string Table, string? Sql);
internal sealed record Column(string Name, string Declaration, bool NotNull, string? Default, int PrimaryKey, int Hidden);
internal sealed record ForeignKey(int Id, int Sequence, string Parent, string From, string? To, string OnUpdate, string OnDelete, string Match);
internal sealed record IndexColumn(int Sequence, int Cid, string? Name, bool Descending, string Collation, bool Key);
internal sealed record Index(string Name, bool Unique, string Origin, bool Partial, IndexColumn[] Columns);
internal sealed record ColumnProfile(string Name, Dictionary<string, long> StorageClasses, long MaxBytes, long? MinInteger, long? MaxInteger);
internal sealed record Table(string Name, string Sql, Column[] Columns, ForeignKey[] ForeignKeys, Index[] Indexes,
    long Rows, string DataFile, string DataSha256, ColumnProfile[] Profiles);
internal sealed record Package(int Format, string RunId, string SourceSha256, int UserVersion, int ApplicationId,
    string SchemaSha256, SchemaObject[] Objects, Table[] Tables, bool StageOnly);

internal static class JsonFiles
{
    internal static readonly JsonSerializerOptions Options = new() { WriteIndented = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    internal static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? throw new InvalidDataException("JSON object required");
    internal static void Create(string path, object value)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, value, value.GetType(), Options);
    }
}
