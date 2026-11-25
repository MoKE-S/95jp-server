using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MySqlConnector;

namespace DfoServer.Persistence;

internal enum RuntimeDatabaseProvider
{
    Sqlite,
    MariaDb
}

internal sealed record RuntimeDatabaseConfiguration(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("connection_string")] string? ConnectionString)
{
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal const string FileName = "database.json";

    internal RuntimeDatabaseProvider Backend => Provider switch
    {
        "SQLite" => RuntimeDatabaseProvider.Sqlite,
        "MariaDB" => RuntimeDatabaseProvider.MariaDb,
        _ => throw new InvalidDataException("数据库provider仅允许SQLite或MariaDB")
    };

    internal static bool IsMariaDbConfigured(string dataDirectory) =>
        Read(dataDirectory).Backend == RuntimeDatabaseProvider.MariaDb;

    internal static RuntimeDatabaseConfiguration ReadForServe(string dataDirectory)
    {
        var value = Read(dataDirectory);
        if (value.Backend != RuntimeDatabaseProvider.MariaDb)
            throw new InvalidDataException("server-MariaDB 要求在 Data/database.json 配置 MariaDB");
        return value;
    }

    internal static RuntimeDatabaseConfiguration Read(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, FileName);
        RuntimeDatabaseConfiguration value;
        try
        {
            value = JsonSerializer.Deserialize<RuntimeDatabaseConfiguration>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException("数据库配置不能为空");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(1, "SQLite", null);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("数据库配置无法读取或格式无效");
        }
        if (value.SchemaVersion != 1) throw new InvalidDataException("数据库配置版本不受支持");
        if (value.Backend == RuntimeDatabaseProvider.Sqlite && value.ConnectionString is not null ||
            value.Backend == RuntimeDatabaseProvider.MariaDb && string.IsNullOrWhiteSpace(value.ConnectionString))
            throw new InvalidDataException("数据库连接配置与所选provider不匹配");
        return value;
    }

    internal ServerDatabaseSelection Open(string dataDirectory)
    {
        AccountDatabase database = Backend == RuntimeDatabaseProvider.Sqlite
            ? new SqliteAccountDatabase(Path.Combine(dataDirectory, "game.db"))
            : new MariaDbAccountDatabase(ConnectionString!, runtime: true);
        if (database is MariaDbAccountDatabase selectedMaria && !selectedMaria.IsFullGameSchema)
            throw new InvalidDataException($"MariaDB运行模式要求219/physical{GameSchema219.PhysicalRevision}完整游戏schema");
        IDisposable? writer = database is MariaDbAccountDatabase maria ? maria.AcquireRuntimeWriterLease() : null;
        return new(database, Backend, Backend == RuntimeDatabaseProvider.Sqlite ? "game.db" : ((MariaDbAccountDatabase)database).Schema, writer);
    }
}

internal sealed class ServerDatabaseSelection(AccountDatabase database, RuntimeDatabaseProvider provider,
    string identity, IDisposable? writerLease) : IDisposable
{
    internal AccountDatabase Database => database;
    internal RuntimeDatabaseProvider Provider => provider;
    // 身份仅包含本地文件名或schema，不包含服务器、用户名、密码或完整连接串。
    internal string Identity => identity;
    internal bool IsSqlite => provider == RuntimeDatabaseProvider.Sqlite;
    internal int BusinessVersion => database is MariaDbAccountDatabase maria ? maria.BusinessVersion : SqliteMigrations.CurrentVersion;
    internal int PhysicalRevision => database is MariaDbAccountDatabase maria ? maria.PhysicalRevision : SqliteMigrations.CurrentVersion;
    public void Dispose() => writerLease?.Dispose();
}

internal sealed class MariaDbRuntimeWriterLease : IDisposable
{
    static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(90);
    readonly MySqlConnection connection;
    readonly Action invalidate;
    readonly TimeSpan keepAliveInterval;
    readonly object gate = new();
    readonly Timer timer;
    bool disposed;

    internal MariaDbRuntimeWriterLease(MySqlConnection connection, Action invalidate, TimeSpan? keepAliveInterval)
    {
        this.connection = connection;
        this.invalidate = invalidate;
        this.keepAliveInterval = keepAliveInterval ?? DefaultKeepAliveInterval;
        timer = new Timer(KeepAlive, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(this.keepAliveInterval, Timeout.InfiniteTimeSpan);
    }

    void KeepAlive(object? state)
    {
        lock (gate)
        {
            if (disposed) return;
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                _ = command.ExecuteScalar();
            }
            catch (Exception error) when (error is MySqlException or InvalidOperationException)
            {
                // 关停保活并使原写入身份失效。启动路径才有资格获取新租约。
                invalidate();
                Console.Error.WriteLine("MariaDB writer lease keepalive failed. Restart the game server to acquire a new lease.");
                return;
            }
            // 一次只排队一次，关停时序与连接释放共用同一把锁。
            timer.Change(keepAliveInterval, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            timer.Dispose();
            invalidate();
            // 非池化连接关闭时同时释放 schema 锁与本次实例身份锁。
            connection.Dispose();
        }
    }
}
