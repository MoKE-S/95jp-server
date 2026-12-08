using System.Data.Common;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Persistence;
using DfoServer.Testing;
using MySqlConnector;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class SqlBatchStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);

    internal static Task RunAsync(string root, TcpTestResources resources)
    {
        int before = Count;
        string? fixturePath = Environment.GetEnvironmentVariable("DFO_BATCH_MARIADB_FIXTURE");
        MySqlConnectionStringBuilder? maria = null;
        bool created = false;
        try
        {
            AccountDatabase storage;
            if (fixturePath is null) storage = new SqliteAccountDatabase(Path.Combine(root, "batch-storage.db"));
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(fixturePath))
                    ?? throw new InvalidDataException("批量SQL隔离夹具缺失");
                maria = new(fixture.ConnectionString) { Pooling = false, DefaultCommandTimeout = 30 };
                if (fixture.Purpose != "isolated-r95-sql-batch-tests" || maria.Server != "127.0.0.1" ||
                    maria.Port is <= 1024 or 3306 || !maria.Database.StartsWith("r95_batch_", StringComparison.Ordinal) ||
                    !maria.Database.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                    throw new InvalidDataException("只接受显式本机临时MariaDB批量SQL夹具");
                CreateMaria(maria, ref created);
                storage = new MariaDbAccountDatabase(maria.ConnectionString);
            }
            var repository = new CharacterRepository(storage);
            Inventory(storage, repository);
            RaidPhases(storage, repository, resources);
            Console.WriteLine(JsonSerializer.Serialize(new { State = "sql_batch_storage_passed",
                Provider = maria is null ? "SQLite" : "MariaDB", Assertions = Count - before }));
        }
        finally
        {
            if (created && maria is not null)
            {
                string schema = maria.Database;
                maria.Database = "";
                using var db = new MySqlConnection(maria.ConnectionString); db.Open();
                Execute(db, null, "DROP DATABASE `" + schema + "`");
                That(Scalar(db, null, "SELECT count(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@schema", ("@schema", schema)) == 0,
                    "本轮显式创建的MariaDB临时库已删除");
                Console.WriteLine("MariaDB batch fixture schema dropped: " + schema);
            }
        }
        return Task.CompletedTask;
    }

    internal static void CreateMaria(MySqlConnectionStringBuilder settings, ref bool created)
    {
        var admin = new MySqlConnectionStringBuilder(settings.ConnectionString) { Database = "" };
        using var db = new MySqlConnection(admin.ConnectionString); db.Open();
        Execute(db, null, "CREATE DATABASE `" + settings.Database + "`");
        created = true; // CREATE成功后才取得删除权，绝不接管已有同名库。
        db.ChangeDatabase(settings.Database);
        Execute(db, null, AccountSchemaDefinition.CreateMetadata);
        foreach (string ddl in GameSchema219.Tables) Execute(db, null, ddl);
        Execute(db, null, CharacterDirectorySchema.InsertGuard);
        Execute(db, null, CharacterDirectorySchema.UpdateGuard);
        foreach (string ddl in CharacterReadSchema.Triggers.Concat(CharacterWriteSchema.Triggers)
            .Concat(CharacterGrowthSchema.Triggers).Concat(CharacterTransferSchema.Triggers)
            .Concat(GuildStorageSchema.Triggers).Concat(RemainingGameSchema.Triggers)) Execute(db, null, ddl);
        Execute(db, null, AccountSchemaDefinition.CreateRuntimeFence);
        Execute(db, null, "INSERT INTO __r95_runtime_writer(id) VALUES(1)");
        Execute(db, null, "INSERT INTO __r95_account_schema VALUES(1,@physical,@business,@scope,'progress_verified',@source,@mapping)",
            ("@physical", GameSchema219.PhysicalRevision), ("@business", GameSchema219.BusinessVersion),
            ("@scope", RemainingGameSchema.Scope), ("@source", new string('0', 64)), ("@mapping", GameSchema219.MappingSha256));
    }

    static AccountOwners.Lease Owner(AccountDatabase storage, AccountOwners owners, string account)
    {
        new AuthenticationService(new AuthenticationRepository(storage), 100000).Create(account, "batch-fixture-password");
        return owners.Acquire(account, () => { });
    }

    static DbCommand Command(DbConnection db, DbTransaction? tx, string sql, params (string Name, object? Value)[] values)
    {
        var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var (name, value) in values) AccountDatabase.Bind(command, name, value ?? DBNull.Value);
        return command;
    }
    static void Execute(DbConnection db, DbTransaction? tx, string sql, params (string Name, object? Value)[] values)
    { using var command = Command(db, tx, sql, values); command.ExecuteNonQuery(); }
    static long Scalar(DbConnection db, DbTransaction? tx, string sql, params (string Name, object? Value)[] values)
    { using var command = Command(db, tx, sql, values); return Convert.ToInt64(command.ExecuteScalar()); }
    static object? Cell(object? value) => value switch
    {
        null or DBNull => null,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        byte or sbyte or short or ushort or int or uint or long => Convert.ToInt64(value),
        _ => value
    };
    static string Rows(DbConnection db, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(db, null, sql, values); using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.GetValue(i))).ToArray());
        return JsonSerializer.Serialize(rows);
    }
}
