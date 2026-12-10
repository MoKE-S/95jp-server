using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class AccountStorageProviderTests
{
    sealed record MariaFixture(string Purpose, string ConnectionString, string? OtherSchema = null);

    internal static async Task RunAsync(string? configPath)
    {
        long started = Stopwatch.GetTimestamp();
        int before = TestCheck.Count;
        ConnectionStringContract();
        RuntimeConfigurationContract();
        if (configPath is null)
        {
            AuthenticationServiceTests.Run();
            AuthenticationRepositoryTests.Run();
            await AccountCredentialStoreTests.RunAsync();
            await GmWebServerTests.RunAccountRegistrationAsync();
            await GmWebServerTests.RunAccountAdministrationRegistrationAsync();
            await GmWebServerTests.RunAccountAdministrationAsync();
            await GmWebServerTests.RunAccountVerificationAsync();
            await GmWebServerTests.RunPlayerPasswordAsync();
            await RunSqliteContractAsync();
        }
        else
        {
            var fixture = JsonSerializer.Deserialize<MariaFixture>(File.ReadAllText(configPath)) ?? throw new InvalidDataException("Fixture configuration required");
            if (fixture.Purpose != "isolated-r95-account-tests") throw new InvalidDataException("Explicit isolated account fixture required");
            var settings = new MySqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false };
            if (!settings.Database.StartsWith("r95_accounts_", StringComparison.Ordinal) && !settings.Database.StartsWith("r95_progress_", StringComparison.Ordinal)) throw new InvalidDataException("Account fixture schema required");
            using var admin = new MySqlConnection(settings.ConnectionString);
            admin.Open();
            string user = "r95_" + Guid.NewGuid().ToString("N")[..16];
            string password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            using (var create = admin.CreateCommand())
            {
                create.CommandText = "CREATE USER '" + user + "'@'%' IDENTIFIED BY @password";
                create.Parameters.AddWithValue("@password", password);
                create.ExecuteNonQuery();
            }
            string schema = "`" + settings.Database.Replace("`", "``", StringComparison.Ordinal) + "`";
            Execute(admin, "GRANT SELECT,INSERT,UPDATE ON " + schema + ".accounts TO '" + user + "'@'%'");
            Execute(admin, "GRANT SELECT ON " + schema + ".__r95_account_schema TO '" + user + "'@'%'");
            if (new MariaDbAccountDatabase(settings.ConnectionString).IsFullGameSchema)
            {
                Execute(admin, "GRANT SELECT ON " + schema + ".__r95_runtime_writer TO '" + user + "'@'%'");
                Execute(admin, "GRANT SELECT ON " + schema + ".retired_accounts TO '" + user + "'@'%'");
                // 完整schema构造会只读核验邮件回执表；测试账号仅补该元数据可见权限。
                Execute(admin, "GRANT SELECT ON " + schema + ".__r95_mail_rewards TO '" + user + "'@'%'");
            }
            settings.UserID = user; settings.Password = password;
            try
            {
                var database = new MariaDbAccountDatabase(settings.ConnectionString);
                VerifyBusinessPool(database);
                if (settings.Database.StartsWith("r95_accounts_", StringComparison.Ordinal))
                {
                    string partialRuntime = Path.Combine(Path.GetTempPath(), "partial-schema-refused-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(partialRuntime);
                    try
                    {
                        bool partialSchemaRefused = false;
                        try { _ = new RuntimeDatabaseConfiguration(1, "MariaDB", settings.ConnectionString).Open(partialRuntime); }
                        catch (InvalidDataException error) when (error.Message.Contains("完整游戏schema", StringComparison.Ordinal))
                        { partialSchemaRefused = true; }
                        TestCheck.That(partialSchemaRefused && !File.Exists(Path.Combine(partialRuntime, "game.db")),
                            "MariaDB完整服务配置拒绝账户only profile，不先创建本地SQLite库");
                    }
                    finally { TestFiles.DeleteDirectory(partialRuntime, true); }
                }
                if (database.IsFullGameSchema)
                {
                    await VerifyRuntimeWriterKeepAliveAsync(admin, settings.ConnectionString, settings.Database);
                    string runtimeRoot = Path.Combine(Path.GetTempPath(), "runtime-provider-maria-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(runtimeRoot);
                    try
                    {
                        var configuration = new RuntimeDatabaseConfiguration(1, "MariaDB", settings.ConnectionString);
                        using (var selected = configuration.Open(runtimeRoot))
                        {
                            TestCheck.That(selected.Provider == RuntimeDatabaseProvider.MariaDb && selected.Identity == settings.Database &&
                                !File.Exists(Path.Combine(runtimeRoot, "game.db")),
                                "完整Maria schema的runtime选择保持单后端并且不创建SQLite影子库");
                            bool secondRefused = false;
                            try { using var duplicate = configuration.Open(runtimeRoot); }
                            catch (InvalidOperationException error) when (error.Message == "MariaDB游戏库已有运行实例持有writer锁")
                            { secondRefused = true; }
                            TestCheck.That(secondRefused && !File.Exists(Path.Combine(runtimeRoot, "game.db")),
                                "Maria命名锁等待失败时不打开监听后端或创建本地游戏库");
                            using var work = selected.Database.Open();
                            using var activeWrite = selected.Database.BeginWrite(work, "FixtureActiveWriter");
                            using var parallelWork = selected.Database.Open();
                            using (var parallel = selected.Database.BeginWrite(parallelWork, "FixtureParallelWriter"))
                                TestCheck.That(true, "同一实例的写事务共享准入行锁，无须串行等待");
                            using var lockOwner = admin.CreateCommand();
                            lockOwner.CommandText = "SELECT IS_USED_LOCK(@name)";
                            lockOwner.Parameters.AddWithValue("@name", MariaDbAccountDatabase.RuntimeWriterLockName(settings.Database));
                            long session = Convert.ToInt64(lockOwner.ExecuteScalar());
                            TestCheck.That(session > 0 && session != admin.ServerThread, "只断开本次隔离夹具的命名锁连接");
                            Execute(admin, "KILL CONNECTION " + session.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            bool drainRequired = false;
                            try { using var duplicate = configuration.Open(runtimeRoot); }
                            catch (InvalidDataException error) when (error.Message.EndsWith("1205", StringComparison.Ordinal)) { drainRequired = true; }
                            TestCheck.That(drainRequired, "旧实例锁连接断开后，新实例不能越过仍在途的写事务");
                            bool oldWriterRefused = false;
                            try { using var stale = selected.Database.BeginWrite(parallelWork, "FixtureStaleWriter"); }
                            catch (InvalidOperationException error) when (error.Message.Contains("已失去writer锁", StringComparison.Ordinal))
                            { oldWriterRefused = true; }
                            TestCheck.That(oldWriterRefused, "丢失锁的旧实例无法开启新写事务");
                        }
                        using (var retry = configuration.Open(runtimeRoot))
                            TestCheck.That(retry.Identity == settings.Database, "数据库实例锁释放后相同schema可以重新启动");
                    }
                    finally { if (Directory.Exists(runtimeRoot)) TestFiles.DeleteDirectory(runtimeRoot, true); }
                }
                using (database.AcquireRuntimeWriterLease())
                {
                    bool duplicateWriterRefused = false;
                    try { _ = new MariaDbAccountDatabase(settings.ConnectionString).AcquireRuntimeWriterLease(); }
                    catch (InvalidOperationException error) when (error.Message == "MariaDB游戏库已有运行实例持有writer锁")
                    { duplicateWriterRefused = true; }
                    TestCheck.That(duplicateWriterRefused, "同schema第二MariaDB实例在取得写事务前被唯一writer锁拒绝");
                    using (var otherLock = admin.CreateCommand())
                    {
                        string otherName = MariaDbAccountDatabase.RuntimeWriterLockName(settings.Database + "-separate-schema");
                        otherLock.CommandText = "SELECT GET_LOCK(@name,0)";
                        otherLock.Parameters.AddWithValue("@name", otherName);
                        TestCheck.That(Convert.ToInt32(otherLock.ExecuteScalar()) == 1, "不同schema的独占锁名可同时获得");
                        otherLock.CommandText = "SELECT RELEASE_LOCK(@name)";
                        TestCheck.That(Convert.ToInt32(otherLock.ExecuteScalar()) == 1, "不同schema独占锁测试完成后准确释放");
                    }
                    if (fixture.OtherSchema is { } otherSchema)
                    {
                        var otherSettings = new MySqlConnectionStringBuilder(settings.ConnectionString) { Database = otherSchema };
                        var otherDatabase = new MariaDbAccountDatabase(otherSettings.ConnectionString);
                        using var independent = otherDatabase.AcquireRuntimeWriterLease();
                        TestCheck.That(true, "不同schema的权威实例互不阻挡");
                    }
                }
                using (database.AcquireRuntimeWriterLease())
                    TestCheck.That(true, "持有者释放后MariaDB writer锁可由后续实例重试获取");
                using (var runtime = database.Open())
                {
                    RefusePermission(() => Execute(runtime, "DELETE FROM accounts WHERE account_id=0x00"));
                    RefusePermission(() => Execute(runtime, "CREATE TABLE __forbidden(id INT)"));
                    RefusePermission(() => Execute(runtime, "UPDATE __r95_account_schema SET phase='wrong' WHERE id=0"));
                }
                await ContractAsync(database, admin);
                if (settings.Database.StartsWith("r95_accounts_", StringComparison.Ordinal))
                {
                    Execute(admin, "ALTER TABLE accounts DROP KEY uq_accounts_account_id");
                    bool invalidKey = false;
                    try { _ = new MariaDbAccountDatabase(settings.ConnectionString); }
                    catch (InvalidDataException) { invalidKey = true; }
                    finally { Execute(admin, "ALTER TABLE accounts ADD UNIQUE KEY uq_accounts_account_id(account_id)"); }
                    TestCheck.That(invalidKey, "account factory rejects missing full identity key");
                    _ = new MariaDbAccountDatabase(settings.ConnectionString);
                }
                else
                {
                    TestCheck.That(CharacterProgressSchema.MaxAccountBytes == AuthenticationService.MaxAccountLength * 3, "binary key covers all legal UTF16 account inputs");
                    string maximum = new string(Guid.NewGuid().ToString("N").Select(c => (char)('一' + c)).ToArray()).PadRight(AuthenticationService.MaxAccountLength, '汉');
                    var service = new AuthenticationService(new AuthenticationRepository(database), 100000);
                    service.Create(maximum, "boundary-password");
                    TestCheck.That(new AuthenticationRepository(database).Find(maximum) is not null, "64 Chinese account units fit full 192-byte identity without truncation");
                    var boundaryStore = new AuthenticationRepository(database);
                    bool oversized = false;
                    try { boundaryStore.TryCreate(maximum + "汉", boundaryStore.Find(maximum)!.Password); }
                    catch (MySqlException error) when (error.Number == 1406) { oversized = true; }
                    TestCheck.That(oversized && boundaryStore.Find(maximum + "汉") is null && boundaryStore.Find(maximum) is not null,
                        "oversized binary identity rejects without truncating or changing the valid account");
                }
                Execute(admin, "UPDATE __r95_account_schema SET phase='copying' WHERE id=1");
                bool rejected = false;
                try { _ = new MariaDbAccountDatabase(settings.ConnectionString); }
                catch (InvalidDataException) { rejected = true; }
                finally { Execute(admin, "UPDATE __r95_account_schema SET phase='" + (settings.Database.StartsWith("r95_progress_", StringComparison.Ordinal) ? "progress_verified" : "account_verified") + "' WHERE id=1"); }
                TestCheck.That(rejected, "account factory rejects incomplete mapping phase");
                _ = new MariaDbAccountDatabase(settings.ConnectionString);
            }
            finally { Execute(admin, "DROP USER '" + user + "'@'%'"); }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "account_storage_passed", Provider = configPath is null ? "SQLite" : "MariaDB",
            Assertions = TestCheck.Count - before, Milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            RuntimeGameProviderSelected = false }));
    }

    static async Task VerifyRuntimeWriterKeepAliveAsync(MySqlConnection admin, string connectionString, string schema)
    {
        using var owner = admin.CreateCommand();
        owner.CommandText = "SELECT IS_USED_LOCK(@name)";
        owner.Parameters.AddWithValue("@name", MariaDbAccountDatabase.RuntimeWriterLockName(schema));
        var noKeepAlive = new MariaDbAccountDatabase(connectionString, runtime: true);
        using (noKeepAlive.AcquireRuntimeWriterLease(sessionWaitTimeoutSeconds: 3))
        {
            TestCheck.That(owner.ExecuteScalar() is not DBNull, "无短间隔保活的对照连接先持有租约");
            await Task.Delay(TimeSpan.FromSeconds(5));
            TestCheck.That(owner.ExecuteScalar() is DBNull, "三秒空闲超时会释放无保活租约");
        }

        var database = new MariaDbAccountDatabase(connectionString, runtime: true);
        using (database.AcquireRuntimeWriterLease(TimeSpan.FromSeconds(1), sessionWaitTimeoutSeconds: 3))
        {
            long session = Convert.ToInt64(owner.ExecuteScalar());
            TestCheck.That(session > 0 && session != admin.ServerThread, "三秒空闲超时夹具绑定原专用连接");
            await Task.Delay(TimeSpan.FromSeconds(8));
            TestCheck.That(Convert.ToInt64(owner.ExecuteScalar()) == session, "八秒后仍由原 MariaDB 连接持有命名锁");
            var repository = new AuthenticationRepository(database);
            var service = new AuthenticationService(repository, 100000);
            string account = "writer" + Guid.NewGuid().ToString("N")[..12];
            service.Create(account, "fixture-password");
            TestCheck.That(repository.Find(account) is not null, "跨超时窗口后 BeginWrite 可提交真实数据并回读");

            Execute(admin, "KILL CONNECTION " + session.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Task.Delay(TimeSpan.FromSeconds(3));
            TestCheck.That(owner.ExecuteScalar() is DBNull, "强制断线后跨多次保活机会仍无持锁者");
            using var work = database.Open();
            TestCheck.Reject<InvalidOperationException>(() => { using var rejected = database.BeginWrite(work, "DeadLease"); },
                "断线后旧实例仍然拒绝 BeginWrite");
            var successor = new MariaDbAccountDatabase(connectionString, runtime: true);
            using var next = successor.AcquireRuntimeWriterLease();
            long successorSession = Convert.ToInt64(owner.ExecuteScalar());
            TestCheck.That(successorSession > 0 && successorSession != session, "显式新实例可以取得独立租约");
            TestCheck.Reject<InvalidOperationException>(() => { using var rejected = database.BeginWrite(work, "ReplacedLease"); },
                "新实例取锁后旧实例仍拒绝 BeginWrite");
        }
        TestCheck.That(owner.ExecuteScalar() is DBNull, "释放保活租约后无持锁连接");
        Console.WriteLine("PASS MariaDB writer keepalive: idle timeout 3s, heartbeat 1s, same session after 8s, write committed, KILL fenced");
    }

    static void ConnectionStringContract()
    {
        const string source = "Server=127.0.0.1;Port=13307;Database=r95_accounts_fixture;User ID=fixture;Password=pool-test-secret;";
        VerifyPoolOverrides();
        foreach (string overrides in new[] { "", "Pooling=false;MinimumPoolSize=99;MaximumPoolSize=99;ConnectionReset=false;ConnectionIdleTimeout=0;" +
            "AllowLoadLocalInfile=true;AllowUserVariables=true;UseAffectedRows=true;AutoEnlist=true;ConnectionTimeout=99;DefaultCommandTimeout=99" })
        {
            var strings = MariaDbAccountDatabase.CreateConnectionStrings(source + overrides);
            var business = new MySqlConnectionStringBuilder(strings.Business);
            var writer = new MySqlConnectionStringBuilder(strings.WriterLease);
            TestCheck.That(business.Pooling && business.MinimumPoolSize == 0 && business.MaximumPoolSize == (overrides.Length == 0 ? 64u : 99u) &&
                !business.ConnectionReset && business.ConnectionIdleTimeout == 60, "普通MariaDB连接采用配置的最大池大小、按物理会话初始化及60秒空闲回收");
            TestCheck.That(!writer.Pooling, "writer租约独占非池化连接，释放时物理断连而非归还池");
            foreach (var settings in new[] { business, writer })
            {
                TestCheck.That(!settings.AllowLoadLocalInfile && !settings.AllowUserVariables && !settings.UseAffectedRows &&
                    !settings.AutoEnlist && settings.ConnectionTimeout == 5 && settings.DefaultCommandTimeout == (overrides.Length == 0 ? 15u : 99u),
                    "两种连接保留基础安全选项和可配置命令超时");
                TestCheck.That(settings.Server == "127.0.0.1" && settings.Port == 13307 && settings.Database == "r95_accounts_fixture" &&
                    settings.UserID == "fixture" && settings.Password == "pool-test-secret", "拆分保留相同端点、schema与认证身份");
            }
        }
        foreach (string invalid in new[] { source + "UnknownSecret=do-not-log", "Password=do-not-log", source + "MaximumPoolSize=not-a-number" })
        {
            bool sanitized = false;
            try { _ = MariaDbAccountDatabase.CreateConnectionStrings(invalid); }
            catch (InvalidDataException error)
            {
                sanitized = error.Message == "MariaDB account storage configuration is invalid" && error.InnerException is null &&
                    !error.ToString().Contains("do-not-log", StringComparison.Ordinal) && !error.ToString().Contains("pool-test-secret", StringComparison.Ordinal);
            }
            TestCheck.That(sanitized, "解析错误不携带原始连接串、密码或嵌套驱动异常");
        }
    }

    static void VerifyPoolOverrides()
    {
        const string pool = "DFO_MARIADB_MAXIMUM_POOL_SIZE", timeout = "DFO_MARIADB_DEFAULT_COMMAND_TIMEOUT";
        string? priorPool = Environment.GetEnvironmentVariable(pool), priorTimeout = Environment.GetEnvironmentVariable(timeout);
        try
        {
            Environment.SetEnvironmentVariable(pool, "48");
            Environment.SetEnvironmentVariable(timeout, "12");
            Check("", 48, 12);
            Check(";Max Pool Size=80;DefaultCommandTimeout=5", 80, 5);
            Environment.SetEnvironmentVariable(pool, "invalid");
            TestCheck.Reject<InvalidDataException>(() => Check("", 48, 12), "拒绝无效连接池环境配置");
        }
        finally
        {
            Environment.SetEnvironmentVariable(pool, priorPool);
            Environment.SetEnvironmentVariable(timeout, priorTimeout);
        }

        static void Check(string suffix, uint maximum, uint commandTimeout)
        {
            var (business, writer) = MariaDbAccountDatabase.CreateConnectionStrings("Database=fixture" + suffix);
            var settings = new MySqlConnectionStringBuilder(business);
            TestCheck.That(settings.MaximumPoolSize == maximum && settings.DefaultCommandTimeout == commandTimeout &&
                new MySqlConnectionStringBuilder(writer).DefaultCommandTimeout == commandTimeout, "连接串优先于环境变量");
        }
    }

    static void VerifyBusinessPool(MariaDbAccountDatabase database)
    {
        long session, waitTimeout;
        using (var first = database.Open())
        {
            var settings = new MySqlConnectionStringBuilder(first.ConnectionString);
            TestCheck.That(settings.Pooling && settings.MaximumPoolSize == 64 && !settings.ConnectionReset && settings.ConnectionIdleTimeout == 60,
                "实际Open使用普通业务池配置");
            using var command = first.CreateCommand();
            command.CommandText = "SELECT CONNECTION_ID(),@@SESSION.wait_timeout";
            using (var row = command.ExecuteReader()) { row.Read(); session = row.GetInt64(0); waitTimeout = row.GetInt64(1); }
        }
        using var reused = database.Open();
        using var check = reused.CreateCommand();
        check.CommandText = "SELECT CONNECTION_ID(),@@SESSION.wait_timeout,@@SESSION.sql_mode";
        using var actual = check.ExecuteReader();
        TestCheck.That(actual.Read() && actual.GetInt64(0) == session, "连续短业务连接复用同一物理会话");
        TestCheck.That(actual.GetInt64(1) == waitTimeout && actual.GetString(2).Split(',').Order().SequenceEqual(
            new[] { "STRICT_ALL_TABLES", "NO_AUTO_VALUE_ON_ZERO", "ERROR_FOR_DIVISION_BY_ZERO", "NO_ENGINE_SUBSTITUTION" }.Order()),
            "同一物理会话复用不重复发送sql_mode且保留正确会话状态");
    }

    static void RuntimeConfigurationContract()
    {
        string directory = Path.Combine(Path.GetTempPath(), "runtime-db-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var absent = RuntimeDatabaseConfiguration.Read(directory);
            TestCheck.That(absent.Backend == RuntimeDatabaseProvider.Sqlite && absent.ConnectionString is null,
                "未配置数据库时保留原SQLite默认选择");
            string path = Path.Combine(directory, RuntimeDatabaseConfiguration.FileName);
            File.WriteAllText(path, "{\"schema_version\":1,\"provider\":\"SQLite\"}");
            TestCheck.That(RuntimeDatabaseConfiguration.Read(directory).Backend == RuntimeDatabaseProvider.Sqlite,
                "显式SQLite配置不改变默认数据库文件身份");
            File.WriteAllText(path, "{\"schema_version\":1,\"provider\":\"MariaDB\",\"connection_string\":\"Server=127.0.0.1;User ID=fixture;Password=fixture;Database=r95_progress_fixture\"}");
            TestCheck.That(RuntimeDatabaseConfiguration.Read(directory).Backend == RuntimeDatabaseProvider.MariaDb,
                "完整MariaDB配置明确选择唯一后端");
            File.WriteAllText(path, "{\"schema_version\":1,\"provider\":\"MariaDB\"}");
            bool missingConnection = false;
            try { using var rejected = RuntimeDatabaseConfiguration.Read(directory).Open(directory); }
            catch (InvalidDataException error) when (!error.Message.Contains("password", StringComparison.OrdinalIgnoreCase))
            { missingConnection = true; }
            TestCheck.That(missingConnection && !File.Exists(Path.Combine(directory, "game.db")),
                "MariaDB缺少连接串时明确失败且不创建或回落SQLite");
            File.WriteAllText(path, "{\"schema_version\":1,\"provider\":\"SQLite\",\"secret\":\"do-not-log\"}");
            bool unknownRejected = false;
            try { _ = RuntimeDatabaseConfiguration.Read(directory); }
            catch (InvalidDataException) { unknownRejected = true; }
            TestCheck.That(unknownRejected, "数据库配置拒绝未识别字段");
        }
        finally { Directory.Delete(directory, true); }
    }

    internal static async Task RunSqliteContractAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "account-provider-" + Guid.NewGuid().ToString("N"));
        try { await ContractAsync(new SqliteAccountDatabase(Path.Combine(root, "game.db")), null); }
        finally { if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true); }
    }

    static async Task ContractAsync(AccountDatabase database, MySqlConnection? admin)
    {
        var store = new AuthenticationRepository(database);
        var service = new AuthenticationService(store, 100000);
        string prefix = "p" + Guid.NewGuid().ToString("N")[..8];
        string id = prefix + "stable";
        const string first = "e10adc3949ba59abbe56e057f20f883e", second = "00000000000000000000000000000001";
        string native = prefix + "native";
        service.Create(native, first);
        TestCheck.That(service.VerifyNativeCredentials(native, first) == AuthenticationFailure.None && store.Find(native)!.Revision == 1,
            "主开发启动前凭据核验不改版本");
        TestCheck.That(service.VerifyNativeCredentials(native, second) == AuthenticationFailure.InvalidCredentials && store.Find(native)!.Revision == 1,
            "错误预检可恢复且不改凭据");
        var nativeOwners = new AccountOwners();
        using (var online = nativeOwners.Acquire(native, () => { }))
            TestCheck.That(service.ChangeNativePassword(nativeOwners, native, first, second) == PlayerPasswordChangeStatus.Online && store.Find(native)!.Revision == 1,
                "在线owner保留原密码和凭据版本");
        TestCheck.That(service.ChangeNativePassword(nativeOwners, native, first, second) == PlayerPasswordChangeStatus.Changed &&
            service.VerifyNativeCredentials(native, first) == AuthenticationFailure.InvalidCredentials && service.VerifyNativeCredentials(native, second) == AuthenticationFailure.None && store.Find(native)!.Revision == 2,
            "离线玩家改密通过所选provider原子CAS并恢复新凭据预检");
        service.Create(id, first);
        var generated = service.CreateCredential(second);
        TestCheck.That(store.TryCreate(prefix + "generated", generated) && Login(service, prefix + "generated", second).Succeeded,
            "merged GM credential preparation persists through the selected provider");
        bool invalidGenerated = false;
        try { service.CreateCredential(""); } catch (ArgumentException) { invalidGenerated = true; }
        TestCheck.That(invalidGenerated, "GM credential preparation retains password validation");
        var original = store.Find(id)!;
        TestCheck.That(original.Revision == 1 && !original.Disabled, "new credential committed at revision one");
        var duplicateCreated = store.TryCreate(id, original.Password);
        var duplicateState = store.Find(id)!;
        TestCheck.That(!duplicateCreated && duplicateState.Revision == original.Revision && duplicateState.Disabled == original.Disabled &&
            duplicateState.Password.Salt.AsSpan().SequenceEqual(original.Password.Salt.AsSpan()) &&
            duplicateState.Password.Hash.AsSpan().SequenceEqual(original.Password.Hash.AsSpan()), "duplicate must retain original immutable credential");
        TestCheck.That(!store.ChangePassword(prefix + "missing", original.Password) && !store.SetDisabled(prefix + "missing", true), "missing update never inserts");
        TestCheck.That(store.TryUpdate(id, 0, null, true) is null, "stale revision rejected without mutation");
        TestCheck.That(store.TryUpdate(id, 1, null, true) == new AccountCredentialState(true, 2), "CAS returns committed state");
        TestCheck.That(Login(service, id, first).Failure == AuthenticationFailure.AccountDisabled, "disabled credential refuses current login");
        TestCheck.That(store.TryUpdate(id, 2, null, false) == new AccountCredentialState(false, 3) && Login(service, id, first).Succeeded, "enable permits a fresh normal login");
        service.ChangePassword(id, second);
        TestCheck.That(!Login(service, id, first).Succeeded && Login(service, id, second).Succeeded && store.Find(id)!.Revision == 4, "password revision and rejection recovery persist");
        var raced = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => new AuthenticationRepository(database).TryUpdate(id, 4, null, true))));
        TestCheck.That(raced.Count(r => r is not null) == 1 && store.Find(id)!.Revision == 5, "only one concurrent revision update commits");
        service.Enable(id);
        TestCheck.That(Login(service, id, second).Succeeded, "CAS conflict does not permanently reject later input");

        var owners = new AccountOwners();
        long revision = store.Find(id)!.Revision;
        using (var online = owners.Acquire(id, () => { }))
            TestCheck.That(service.UpdateNativeAccount(owners, id, revision, null, true).Status == AccountAdministrationStatus.Online && online.IsCurrent,
                "online owner refuses offline administration without replacing owner");
        TestCheck.That(service.UpdateNativeAccount(owners, id, revision, null, true).Status == AccountAdministrationStatus.Updated,
            "same administration input recovers after online owner leaves");
        service.Enable(id);
        TestCheck.That(owners.TrackedAccounts == 0 && Login(service, id, second).Succeeded, "admin releases exact owner and next login succeeds");

        foreach (string suffix in new[] { "A", "a", "A ", "é", "e\u0301", "汉🙂", "nul\0tail" })
        {
            string name = prefix + suffix;
            TestCheck.That(store.TryCreate(name, original.Password) && store.Find(name) is { Revision: 1 }, "binary identity preserves case, padding, unicode and NUL");
        }
        TestCheck.That(store.Find(prefix + "A  ") is null, "tail spaces remain distinct");
        await RaceCreateAsync(database, prefix + "different", first, second, 1);
        await RaceCreateAsync(database, prefix + "same", first, first, 2);

        using (var writer = database.Open())
        using (var tx = writer.BeginTransaction(IsolationLevel.Serializable))
        {
            using var command = writer.CreateCommand(); command.Transaction = tx;
            command.CommandText = "UPDATE accounts SET disabled=1 WHERE account_id=@id";
            AccountDatabase.Bind(command, "@id", database.AccountValue(id)); command.ExecuteNonQuery();
            var read = await Task.Run(() => Login(service, id, second)).WaitAsync(TimeSpan.FromSeconds(3));
            TestCheck.That(read.Succeeded, "committed credential read does not queue behind an uncommitted writer");
            tx.Rollback();
        }
        if (admin is not null)
        {
            Execute(admin, "INSERT INTO accounts(account_id,salt,password_hash,iterations) VALUES(NULL,0x01,0x02,100000),(NULL,0x03,0x04,100000)");
            using (var nulls = admin.CreateCommand())
            {
                nulls.CommandText = "SELECT count(*) FROM accounts WHERE account_id IS NULL";
                TestCheck.That(Convert.ToInt64(nulls.ExecuteScalar()) >= 2, "nullable source identity retains multiple NULL keys");
            }
            string trigger = "reject_" + prefix;
            Execute(admin, "CREATE TRIGGER " + trigger + " AFTER UPDATE ON accounts FOR EACH ROW BEGIN IF NEW.account_id=OLD.account_id THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic account failure'; END IF; END");
            var before = store.Find(id)!;
            bool failed = false;
            try { store.TryUpdate(id, before.Revision, null, true); }
            catch (MySqlException error) when (error.Number == 1644) { failed = true; }
            finally { Execute(admin, "DROP TRIGGER " + trigger); }
            var after = store.Find(id)!;
            TestCheck.That(failed && after.Revision == before.Revision && after.Disabled == before.Disabled, "late engine failure rolls back complete update");
            TestCheck.That(store.TryUpdate(id, before.Revision, null, true) is not null, "same revision can retry after failure is removed");
            service.Enable(id);
            Execute(admin, "CREATE TRIGGER " + trigger + " BEFORE INSERT ON accounts FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic insert failure'");
            failed = false;
            try { store.TryCreate(prefix + "blocked", original.Password); }
            catch (MySqlException error) when (error.Number == 1644) { failed = true; }
            finally { Execute(admin, "DROP TRIGGER " + trigger); }
            TestCheck.That(failed && store.Find(prefix + "blocked") is null, "non duplicate create errors propagate and do not authenticate");
            TestCheck.That(store.TryCreate(prefix + "blocked", original.Password), "normal create recovers after engine rejection");
        }
        // 只度量合成账号的已实现仓储调用/实际owner持有；不把测试整段PBKDF耗时当数据库优化收益。
        var measurements = new List<object>();
        var samples = new double[32];
        for (int i = 0; i < samples.Length; i++)
        {
            long clock = Stopwatch.GetTimestamp();
            _ = store.Find(id);
            samples[i] = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
        }
        measurements.Add(Statistics("credential_read", samples, 1));
        using (var owner = owners.Acquire(id, () => { }))
        {
            for (int i = 0; i < samples.Length; i++)
            {
                long expected = store.Find(id)!.Revision;
                long clock = Stopwatch.GetTimestamp();
                var state = owner.Execute(() => store.TryUpdate(id, expected, null, i % 2 != 0));
                if (state is null) throw new InvalidOperationException("measurement CAS failed");
                samples[i] = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
            }
        }
        measurements.Add(Statistics("owner_credential_cas", samples, database.UsesUpdateReturning ? 1 : 2));
        Console.WriteLine(JsonSerializer.Serialize(new { AccountStorageMeasurements = measurements,
            SqlCounts = "repository execute calls per operation; excludes provider session/transaction/connection protocol",
            WireRoundTripsMeasured = false, WholeGamePerformanceValidated = false }));
    }

    static object Statistics(string operation, double[] samples, int commandCalls)
    {
        var sorted = samples.Order().ToArray();
        double At(double q) => sorted[Math.Max(0, (int)Math.Ceiling(q * sorted.Length) - 1)];
        return new { Operation = operation, Samples = sorted.Length, P50Ms = At(.5), P95Ms = At(.95), P99Ms = At(.99),
            MaxMs = sorted[^1], RepositoryCommandCalls = commandCalls };
    }

    static async Task RaceCreateAsync(AccountDatabase database, string id, string firstDigest, string secondDigest, int successes)
    {
        using var barrier = new Barrier(2);
        Task<AuthenticationResult> Run(string digest) => Task.Run(() => Login(new AuthenticationService(new AccountCredentialStoreTests.FirstReadBarrier(new AuthenticationRepository(database), barrier), 100000), id, digest));
        var outcomes = await Task.WhenAll(Run(firstDigest), Run(secondDigest)).WaitAsync(TimeSpan.FromSeconds(10));
        var reopened = new AuthenticationService(new AuthenticationRepository(database), 100000);
        TestCheck.That(outcomes.Count(r => r.Succeeded) == successes && outcomes.Where(r => r.Succeeded).All(r => r.Identity!.AuthGeneration == 1), "first create race authenticates only persisted credential");
        TestCheck.That(Login(reopened, id, firstDigest).Succeeded == outcomes[0].Succeeded && Login(reopened, id, secondDigest).Succeeded == outcomes[1].Succeeded,
            "race outcome survives reopening independent connections");
    }
    static AuthenticationResult Login(AuthenticationService service, string id, string digest) =>
        service.VerifyOrCreateLogin(id, digest, IPAddress.Loopback, "fixture", TimeSpan.FromMinutes(1));
    static void Execute(DbConnection db, string sql) { using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
    static void RefusePermission(Action action)
    {
        bool rejected = false;
        try { action(); } catch (MySqlException error) when (error.Number is 1142 or 1044) { rejected = true; }
        TestCheck.That(rejected, "runtime principal has only required account permissions");
    }
}
