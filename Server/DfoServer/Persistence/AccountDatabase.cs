using DfoServer.Game;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer.Persistence;

// 同一运行仓储显式共享ADO后端；路径兼容入口仍由原SQLite引导/闸门负责。
internal abstract class AccountDatabase
{
    internal abstract DbConnection Open();
    internal virtual DbConnection OpenIsolated() => Open();
    internal abstract AccountWriteLease BeginWrite(DbConnection connection, string action);
    internal AccountWriteLease BeginWrite(DbConnection connection, string action, bool deferred)
    {
        if (connection is SqliteConnection sqlite)
        {
            var write = sqlite.BeginWrite(action, deferred: deferred);
            return new(write.Transaction, write);
        }
        return BeginWrite(connection, action);
    }
    internal virtual T RunReplayableWrite<T>(string action, Func<DbConnection, DbTransaction, T> body,
        Action<int, int, int>? onRetry = null, bool deferred = false)
    {
        using var db = Open();
        using var write = BeginWrite(db, action, deferred);
        var result = body(db, write.Transaction);
        write.Transaction.Commit();
        return result;
    }
    internal static DbTransaction ReadSnapshot(DbConnection connection) => connection is SqliteConnection sqlite
        ? sqlite.BeginRead() : ((MySqlConnection)connection).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    internal abstract object AccountValue(string account);
    internal virtual bool UsesUpdateReturning => true;
    internal virtual bool IsAccountCreateConflict(DbException error) => false;

    internal static void Bind(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        if (value is byte[]) parameter.DbType = DbType.Binary;
        command.Parameters.Add(parameter);
    }
}

internal sealed class SqliteAccountDatabase(string path) : AccountDatabase
{
    readonly SqliteGameDatabase database = new(path);
    internal ImmediateConnection OpenImmediate() => database.OpenImmediate();
    internal override DbConnection Open()
    {
        if (!DirectoryMetrics.Enabled) return database.Open();
        using var measurement = DirectoryMetrics.Begin(DirectoryMetrics.Source + ".lease", false);
        return database.Open();
    }
    internal override object AccountValue(string account) => account;
    internal override AccountWriteLease BeginWrite(DbConnection connection, string action)
    {
        var write = ((SqliteConnection)connection).BeginWrite(action);
        return new(write.Transaction, write);
    }
}

internal sealed class AccountWriteLease(DbTransaction transaction, IDisposable? writerGate = null) : IDisposable
{
    internal DbTransaction Transaction => transaction;
    public void Dispose()
    {
        // 未提交的事务先回滚/释放，随后才归还SQLite准入；不能在活事务时放行下一位writer。
        try { transaction.Dispose(); }
        finally { writerGate?.Dispose(); }
    }
}

internal sealed class MariaDbAccountDatabase : AccountDatabase
{
    readonly string connectionString;
    readonly string writerLeaseConnectionString;
    readonly bool boundedAccountKeys;
    readonly MySqlDataSource businessDataSource;
    static readonly ConcurrentDictionary<string, MySqlDataSource> businessDataSources = new(StringComparer.Ordinal);
    readonly bool runtime;
    string? runtimeWriterToken;
    internal string Schema { get; }
    internal int BusinessVersion { get; }
    internal int PhysicalRevision { get; }
    internal bool IsFullGameSchema { get; }
    internal uint BusinessPoolSize { get; }

    internal static string RuntimeWriterLockName(string schema) => AccountSchemaDefinition.RuntimeWriterLockName(schema);
    internal override bool UsesUpdateReturning => false;

    internal MariaDbAccountDatabase(string selectedConnectionString, bool runtime = false)
    {
        this.runtime = runtime;
        (connectionString, writerLeaseConnectionString) = CreateConnectionStrings(selectedConnectionString);
        businessDataSource = businessDataSources.GetOrAdd(connectionString, CreateBusinessDataSource);
        var poolSettings = new MySqlConnectionStringBuilder(connectionString);
        Schema = poolSettings.Database;
        BusinessPoolSize = poolSettings.MaximumPoolSize;
        using var db = Open();
        using var metadata = db.CreateCommand();
        metadata.CommandText = "SELECT physical_revision,business_version,scope,phase,mapping_sha256 FROM __r95_account_schema WHERE id=1";
        string mapping = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(AccountSchemaDefinition.CreateAccounts + "\n" + AccountSchemaDefinition.CreateMetadata)));
        using (var row = metadata.ExecuteReader())
        {
            if (!row.Read()) throw new InvalidDataException("MariaDB account schema metadata missing");
            PhysicalRevision = row.GetInt32(0);
            BusinessVersion = row.GetInt32(1);
            bool legacy = row.GetInt32(0) == AccountSchemaDefinition.PhysicalRevision && row.GetInt32(1) == AccountSchemaDefinition.BusinessVersion &&
                row.GetString(2) == AccountSchemaDefinition.Scope && row.GetString(3) == "account_verified" && row.GetString(4) == mapping;
            int business = row.GetInt32(1);
            bool progress = business is 214 or 215 && row.GetInt32(0) == CharacterProgressSchema.RevisionFor(business) &&
                row.GetString(2) == CharacterProgressSchema.Scope && row.GetString(3) == "progress_verified" && row.GetString(4) == CharacterProgressSchema.MappingFor(business);
            bool state = business == 215 && row.GetInt32(0) == CharacterStateSchema.PhysicalRevision && row.GetString(2) == CharacterStateSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == CharacterStateSchema.MappingSha256;
            bool learning = business == 215 && row.GetInt32(0) == CharacterLearningSchema.PhysicalRevision && row.GetString(2) == CharacterLearningSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == CharacterLearningSchema.MappingSha256;
            bool wallet = business == 215 && row.GetInt32(0) == AccountWalletSchema.PhysicalRevision && row.GetString(2) == AccountWalletSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == AccountWalletSchema.MappingSha256;
            bool characterRead = business == 215 && row.GetInt32(0) == CharacterReadSchema.PhysicalRevision && row.GetString(2) == CharacterReadSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == CharacterReadSchema.MappingSha256;
            bool characterWrite = business == 215 && row.GetInt32(0) == CharacterWriteSchema.PhysicalRevision && row.GetString(2) == CharacterWriteSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == CharacterWriteSchema.MappingSha256;
            bool growth = business == 215 && row.GetInt32(0) == CharacterGrowthSchema.PhysicalRevision && row.GetString(2) == CharacterGrowthSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == CharacterGrowthSchema.MappingSha256;
            bool transfer = business == 215 && row.GetInt32(0) == CharacterTransferSchema.PhysicalRevision && row.GetString(2) == CharacterTransferSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == CharacterTransferSchema.MappingSha256;
            bool guild = business == 215 && row.GetInt32(0) == GuildStorageSchema.PhysicalRevision && row.GetString(2) == GuildStorageSchema.Scope &&
                row.GetString(3) == "progress_verified" && row.GetString(4) == GuildStorageSchema.MappingSha256;
            bool verifiedGame = row.GetString(2) == RemainingGameSchema.Scope && row.GetString(3) == "progress_verified";
            bool current = verifiedGame && business == GameSchema219.BusinessVersion && row.GetInt32(0) == GameSchema219.PhysicalRevision &&
                row.GetString(4) == GameSchema219.MappingSha256;
            if (runtime && verifiedGame && business == GameSchema219.BusinessVersion &&
                row.GetInt32(0) == GameSchema219.PreviousPhysicalRevision && row.GetString(4) == GameSchema219.PreviousMappingSha256)
                throw new InvalidDataException("MariaDB 219/physical14 需停服后执行 upgrade-game-schema");
            if (runtime && verifiedGame && business == GameSchema219.BusinessVersion &&
                row.GetInt32(0) == GameSchema219.LegacyPhysicalRevision && row.GetString(4) == GameSchema219.LegacyMappingSha256)
                throw new InvalidDataException("MariaDB 219/physical13 需停服后执行 upgrade-game-schema");
            bool previousGame = !runtime && verifiedGame && business == GameSchema219.BusinessVersion &&
                row.GetInt32(0) == GameSchema219.PreviousPhysicalRevision && row.GetString(4) == GameSchema219.PreviousMappingSha256;
            bool all = current || previousGame || verifiedGame && business == 215 && row.GetInt32(0) == RemainingGameSchema.PhysicalRevision &&
                row.GetString(4) == RemainingGameSchema.MappingSha256;
            IsFullGameSchema = current;
            if (!(legacy || progress || state || learning || wallet || characterRead || characterWrite || growth || transfer || guild || all) || row.Read()) throw new InvalidDataException("MariaDB account schema mapping/phase is not supported");
            boundedAccountKeys = progress || state || learning || wallet || characterRead || characterWrite || growth || transfer || guild || all;
        }
        ValidateStructure(db);
        if (IsFullGameSchema) MailRewardSchema.ValidateMaria(db);
    }

    internal static (string Business, string WriterLease) CreateConnectionStrings(string selectedConnectionString)
    {
        try
        {
            var settings = new MySqlConnectionStringBuilder(selectedConnectionString)
            {
                // 普通借用不改会话变量；需要改变量的入口使用独立物理连接。
                Pooling = true, MinimumPoolSize = 0, ConnectionReset = false, ConnectionIdleTimeout = 60,
                AllowLoadLocalInfile = false, AllowUserVariables = false, UseAffectedRows = false,
                AutoEnlist = false, ConnectionTimeout = 5
            };
            if (!settings.ShouldSerialize("Maximum Pool Size"))
                settings.MaximumPoolSize = ReadUnsignedSetting("DFO_MARIADB_MAXIMUM_POOL_SIZE", 64);
            if (!settings.ShouldSerialize("Default Command Timeout"))
                settings.DefaultCommandTimeout = ReadUnsignedSetting("DFO_MARIADB_DEFAULT_COMMAND_TIMEOUT", 15);
            if (settings.MaximumPoolSize == 0) throw new ArgumentException("Positive maximum pool size required");
            if (string.IsNullOrWhiteSpace(settings.Database)) throw new ArgumentException("Explicit account schema required");
            // 租约必须物理断连释放GET_LOCK，不能随普通业务连接归还连接池。
            var writer = new MySqlConnectionStringBuilder(settings.ConnectionString) { Pooling = false };
            return (settings.ConnectionString, writer.ConnectionString);
        }
        catch (ArgumentException)
        {
            // 配置解析错误不传播原连接字符串，不能被应用异常日志带出私有材料。
            throw new InvalidDataException("MariaDB account storage configuration is invalid");
        }
    }

    static uint ReadUnsignedSetting(string variable, uint fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return uint.TryParse(value, out uint number) ? number : throw new ArgumentException("Invalid MariaDB setting");
    }

    void ValidateStructure(DbConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COLUMN_NAME,DATA_TYPE,IS_NULLABLE,EXTRA,COLUMN_DEFAULT,COLUMN_TYPE,CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='accounts' ORDER BY ORDINAL_POSITION";
        string[] names = ["__r95_rowid", "account_id", "salt", "password_hash", "iterations", "disabled", "revision"];
        using (var row = command.ExecuteReader())
        {
            for (int i = 0; i < names.Length; i++)
            {
                string type = i == 1 && boundedAccountKeys ? "varbinary" : i is 1 or 2 or 3 ? "longblob" : "bigint";
                if (!row.Read() || row.GetString(0) != names[i] || row.GetString(1) != type ||
                    row.GetString(2) != (i == 1 ? "YES" : "NO") || row.GetString(3) != (i == 0 ? "auto_increment" : "") ||
                    row.GetString(5).Contains("unsigned", StringComparison.OrdinalIgnoreCase) ||
                    i == 1 && boundedAccountKeys && (row.IsDBNull(6) || row.GetInt64(6) != CharacterProgressSchema.MaxAccountBytes) ||
                    i >= 5 && (row.IsDBNull(4) || row.GetString(4) != (i == 5 ? "0" : "1")))
                    throw new InvalidDataException("MariaDB account column structure differs");
            }
            if (row.Read()) throw new InvalidDataException("MariaDB account has unexpected columns");
        }
        command.CommandText = "SELECT INDEX_NAME,COLUMN_NAME,NON_UNIQUE,SUB_PART FROM information_schema.STATISTICS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='accounts' ORDER BY INDEX_NAME,SEQ_IN_INDEX";
        using (var row = command.ExecuteReader())
        {
            foreach (var expected in new[] { (Name: "PRIMARY", Column: "__r95_rowid"), (Name: "uq_accounts_account_id", Column: "account_id") })
                if (!row.Read() || row.GetString(0) != expected.Name || row.GetString(1) != expected.Column || row.GetInt32(2) != 0 || !row.IsDBNull(3))
                    throw new InvalidDataException("MariaDB account identity index differs");
            if (row.Read()) throw new InvalidDataException("MariaDB account has unexpected identity indexes");
        }
        command.CommandText = "SELECT ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='accounts'";
        if (command.ExecuteScalar() is not "InnoDB") throw new InvalidDataException("MariaDB account transactional engine differs");
    }

    internal override DbConnection Open()
    {
        try
        {
            if (!DirectoryMetrics.Enabled) return businessDataSource.OpenConnection();
            using var measurement = DirectoryMetrics.Begin(DirectoryMetrics.Source + ".lease", false);
            using var rent = new DirectoryMetrics.HotSelection.Rent(DirectoryMetrics.Selection);
            return businessDataSource.OpenConnection();
        }
        catch (MySqlException error)
        { throw new InvalidDataException("MariaDB account connection failed, provider code " + error.Number); }
    }

    internal override DbConnection OpenIsolated() => Open(writerLeaseConnectionString);

    static MySqlDataSource CreateBusinessDataSource(string selectedConnectionString) =>
        new MySqlDataSourceBuilder(selectedConnectionString).UseConnectionOpenedCallback(async (context, cancellationToken) =>
        {
            if ((context.Conditions & (MySqlConnectionOpenedConditions.New | MySqlConnectionOpenedConditions.Reset)) == 0)
                return;
            await using var settings = context.Connection.CreateCommand();
            settings.CommandText = "SET SESSION sql_mode='STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION'";
            await settings.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }).Build();

    static MySqlConnection Open(string connectionString)
    {
        var db = new MySqlConnection(connectionString);
        try
        {
            db.Open();
            using var settings = db.CreateCommand();
            settings.CommandText = "SET SESSION sql_mode='STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION'";
            settings.ExecuteNonQuery();
            return db;
        }
        catch (MySqlException error)
        {
            db.Dispose();
            throw new InvalidDataException("MariaDB account connection failed, provider code " + error.Number);
        }
    }

    internal override object AccountValue(string account) => new UTF8Encoding(false, true).GetBytes(account);
    internal override AccountWriteLease BeginWrite(DbConnection connection, string action)
    {
        var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            if (runtime)
            {
                // 两项身份校验在一个批量往返中完成；共享行锁一直持有到业务事务结束。
                string? token = Volatile.Read(ref runtimeWriterToken);
                if (token is null) throw new InvalidOperationException("MariaDB运行实例已失去writer锁，请停止旧实例后重启");
                using var batch = new MySqlBatch((MySqlConnection)connection, (MySqlTransaction)transaction);
                batch.BatchCommands.Add(new MySqlBatchCommand(
                    "SELECT id FROM __r95_runtime_writer WHERE id=1 LOCK IN SHARE MODE"));
                var lockCheck = new MySqlBatchCommand("SELECT IS_USED_LOCK(@name)=IS_USED_LOCK(@token)");
                lockCheck.Parameters.Add(new MySqlParameter("@name", RuntimeWriterLockName(Schema)));
                lockCheck.Parameters.Add(new MySqlParameter("@token", token));
                batch.BatchCommands.Add(lockCheck);
                using var reader = batch.ExecuteReader();
                if (!reader.Read() || Convert.ToInt32(reader.GetValue(0)) != 1)
                    throw new InvalidDataException("MariaDB运行实例锁行缺失");
                if (!reader.NextResult() || !reader.Read() || reader.IsDBNull(0) || Convert.ToInt32(reader.GetValue(0)) != 1)
                    throw new InvalidOperationException("MariaDB运行实例已失去writer锁，请停止旧实例后重启");
            }
            return new(transaction);
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }
    // 调用方只传入可完整重放的 SQL 主体。开事务或 COMMIT 出错不进入重试。
    internal override T RunReplayableWrite<T>(string action, Func<DbConnection, DbTransaction, T> body,
        Action<int, int, int>? onRetry = null, bool deferred = false)
    {
        const int retries = 2;
        for (int attempt = 0; ; attempt++)
        {
            int code;
            using (var db = Open())
            using (var write = BeginWrite(db, action, deferred))
            {
                var tx = write.Transaction;
                T result = default!;
                code = 0;
                try { result = body(db, tx); }
                catch (MySqlException error) when (error.Number is 1213 or 1205)
                {
                    // 1205 可能只回滚当前语句。必须收到整个事务的 ROLLBACK 成功响应。
                    // 1213 若服务器已撤销事务，ROLLBACK 仍可确认当前连接无原事务。
                    try { tx.Rollback(); }
                    catch (Exception rollbackError) when (rollbackError is DbException or InvalidOperationException)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                    }
                    if (attempt == retries)
                    {
                        error.Data[SqliteBusyRetry.RolledBackAttempts] = attempt + 1;
                        throw;
                    }
                    code = error.Number;
                }
                if (code == 0)
                {
                    tx.Commit();
                    return result;
                }
            }
            int delayMs = (8 << attempt) + Random.Shared.Next(0, 9);
            onRetry?.Invoke(code, attempt + 1, delayMs);
            Thread.Sleep(delayMs);
        }
    }

    static void RequireRuntimeFence(DbConnection connection, DbTransaction transaction, bool exclusive)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = exclusive ? "SELECT id FROM __r95_runtime_writer WHERE id=1 FOR UPDATE NOWAIT"
            : "SELECT id FROM __r95_runtime_writer WHERE id=1 LOCK IN SHARE MODE";
        if (Convert.ToInt32(command.ExecuteScalar()) != 1)
            throw new InvalidDataException("MariaDB运行实例锁行缺失");
    }

    internal IDisposable AcquireRuntimeWriterLease(TimeSpan? keepAliveInterval = null, int? sessionWaitTimeoutSeconds = null)
    {
        var connection = Open(writerLeaseConnectionString);
        string name = RuntimeWriterLockName(Schema);
        try
        {
            using var command = connection.CreateCommand();
            if (sessionWaitTimeoutSeconds is { } timeout)
            {
                command.CommandText = "SET SESSION wait_timeout = @seconds";
                command.Parameters.AddWithValue("@seconds", timeout);
                command.ExecuteNonQuery();
                command.Parameters.Clear();
            }
            command.CommandText = "SELECT GET_LOCK(@name,0)";
            command.Parameters.AddWithValue("@name", name);
            // Each running game process must be the sole writer for this schema. A busy lock refuses
            // this start; after the owning process releases its connection, a later start may retry.
            if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                throw new InvalidOperationException("MariaDB游戏库已有运行实例持有writer锁");
            if (runtime)
            {
                // 命名锁连接可能断开。接管时先确认旧实例已进入的写事务全部结束。
                command.CommandText = "SELECT ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='__r95_runtime_writer'";
                command.Parameters.Clear();
                if (command.ExecuteScalar() is not "InnoDB")
                    throw new InvalidDataException("MariaDB运行实例锁表缺失或非InnoDB");
                using (var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted))
                {
                    RequireRuntimeFence(connection, transaction, exclusive: true);
                    transaction.Commit();
                }
                // 每次启动独有；数据库重启后连接编号复用不能给旧实例恢复写权限。
                string token = "dfo95-instance:" + Guid.NewGuid().ToString("N");
                command.CommandText = "SELECT GET_LOCK(@token,0)";
                Bind(command, "@token", token);
                if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                    throw new InvalidOperationException("MariaDB运行实例身份获取失败");
                Volatile.Write(ref runtimeWriterToken, token);
            }
            return new MariaDbRuntimeWriterLease(connection, () => Volatile.Write(ref runtimeWriterToken, null), keepAliveInterval);
        }
        catch (MySqlException error)
        {
            connection.Dispose();
            throw new InvalidDataException("MariaDB运行实例锁获取失败，provider code " + error.Number);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal override bool IsAccountCreateConflict(DbException error) => error is MySqlException { Number: 1062 } duplicate &&
        (duplicate.Message.Contains("for key 'uq_accounts_account_id'", StringComparison.Ordinal) ||
         duplicate.Message.Contains("for key 'accounts.uq_accounts_account_id'", StringComparison.Ordinal));
}
