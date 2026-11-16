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
    sealed record MariaFixture(string Purpose, string ConnectionString);

    internal static async Task RunAsync(string? configPath)
    {
        long started = Stopwatch.GetTimestamp();
        int before = TestCheck.Count;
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
            settings.UserID = user; settings.Password = password;
            try
            {
                var database = new MariaDbAccountDatabase(settings.ConnectionString);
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
