using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterProgressStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count;
        if (config is null)
        {
            CharacterReadTests.Run(); PvpPrivateCharacterTests.Run();
            Strongway2019RewardTests.EventClaims();
            RunSqliteContract();
        }
        else
        {
            var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Progress fixture required");
            var settings = new MySqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false };
            if (fixture.Purpose != "isolated-r95-character-progress-tests" || !settings.Database.StartsWith("r95_progress_", StringComparison.Ordinal))
                throw new InvalidDataException("Explicit isolated progress fixture required");
            using var admin = OpenMaria(settings.ConnectionString);
            string user = "r95_" + Guid.NewGuid().ToString("N")[..16], password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            using (var create = admin.CreateCommand())
            {
                create.CommandText = "CREATE USER '" + user + "'@'%' IDENTIFIED BY @password";
                AccountDatabase.Bind(create, "@password", password); create.ExecuteNonQuery();
            }
            try
            {
                string schema = "`" + settings.Database.Replace("`", "``", StringComparison.Ordinal) + "`";
                foreach (string table in new[] { "characters", "character_completed_quests", "account_completed_quests", "character_skills", "character_active_main_quests", "account_strongway2019_event_claims" }.Where(table => table != "account_strongway2019_event_claims" || HasLedger(admin)))
                    Execute(admin, null, "GRANT SELECT,INSERT,UPDATE,DELETE ON " + schema + "." + table + " TO '" + user + "'@'%'");
                Execute(admin, null, "GRANT SELECT,INSERT,UPDATE ON " + schema + ".accounts TO '" + user + "'@'%'");
                Execute(admin, null, "GRANT SELECT ON " + schema + ".__r95_account_schema TO '" + user + "'@'%'");
                foreach (var table in CharacterStateSchema.Sources)
                    if (HasTable(admin, table.Name)) Execute(admin, null, "GRANT SELECT,INSERT,UPDATE,DELETE ON " + schema + "." + table.Name + " TO '" + user + "'@'%'");
                foreach (var table in CharacterLearningSchema.Sources)
                    if (HasTable(admin, table.Name)) Execute(admin, null, "GRANT SELECT,INSERT,UPDATE,DELETE ON " + schema + "." + table.Name + " TO '" + user + "'@'%'");
                foreach (var table in AccountWalletSchema.Sources)
                    if (HasTable(admin, table.Name)) Execute(admin, null, "GRANT SELECT,INSERT,UPDATE,DELETE ON " + schema + "." + table.Name + " TO '" + user + "'@'%'");
                settings.UserID = user; settings.Password = password;
                var database = new MariaDbAccountDatabase(settings.ConnectionString);
                Contract(database.Open, database, admin);
                using var runtime = database.Open();
                Reject(() => Execute(runtime, null, "UPDATE __r95_account_schema SET phase='wrong' WHERE id=0"), 1142, "progress runtime cannot alter mapping");
                Reject(() => Execute(runtime, null, "CREATE TABLE forbidden_progress(id INT)"), 1142, "progress runtime cannot execute DDL");
            }
            finally { Execute(admin, null, "DROP USER '" + user + "'@'%'"); }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "character_progress_passed", Provider = config is null ? "SQLite" : "MariaDB",
            Assertions = TestCheck.Count - before, FullCharacterProgress = false, RuntimeGameProviderSelected = false }));
        return Task.CompletedTask;
    }
    internal static void RunSqliteContract()
    {
        string root = Path.Combine(Path.GetTempPath(), "progress-storage-" + Guid.NewGuid().ToString("N"));
        try { var db = new SqliteAccountDatabase(Path.Combine(root, "game.db")); Contract(db.Open, db); }
        finally { if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true); }
    }

    static void Contract(Func<DbConnection> open, AccountDatabase accounts, DbConnection? administrator = null)
    {
        string prefix = "p" + Guid.NewGuid().ToString("N")[..7], otherAccount = prefix + "other";
        var authentication = new AuthenticationService(new AuthenticationRepository(accounts), 100000);
        authentication.Create(prefix, "progress-password"); authentication.Create(otherAccount, "progress-password");
        NewCharacter Role(string suffix) => new(prefix + suffix, new Location(1, 0, 10, 20), null);
        Guid acceptance = Guid.NewGuid(), sharedAcceptance = Guid.NewGuid();
        ushort first, second, outsider;
        using (var db = open())
        using (var write = accounts.BeginWrite(db, "ProgressContract.Create"))
        {
            first = CharacterRepository.InsertDirectory(db, write.Transaction, prefix, 0, Role("A"));
            second = CharacterRepository.InsertDirectory(db, write.Transaction, prefix, 1, Role("B"));
            outsider = CharacterRepository.InsertDirectory(db, write.Transaction, otherAccount, 0, Role("C"));
            CharacterRepository.InsertInitialProgress(db, write.Transaction, first, [2, 1], [new(7, 2), new(5, 1)],
                [new(1, 30, uint.MaxValue) { AcceptanceId = acceptance }, new(0, 31, 0)]);
            CharacterRepository.InsertInitialProgress(db, write.Transaction, second, [], [], [new(0, 31, 0)]);
            Execute(db, write.Transaction, "UPDATE character_completed_quests SET daily_period=20261116,answer=254 WHERE character_id=" + first + " AND quest_id=2");
            AccountQuest(db, write.Transaction, accounts.AccountValue(prefix), 99, first, sharedAcceptance, 20261116, 1);
            AccountQuest(db, write.Transaction, accounts.AccountValue(prefix), 100, null, Guid.NewGuid(), 0, null);
            using var observer = open();
            TestCheck.That(!CharacterRepository.DirectoryNameExists(observer, null, Role("A").Name), "progress initialization never commits the caller's character head");
            CheckRead(db, write.Transaction);
            write.Transaction.Commit();
        }
        using (var db = open())
        using (var read = Read(db)) { CheckRead(db, read); }

        DbTransaction? current = null;
        // 复合FK既保留可空历史来源，也拒绝把另一个账号的角色冒充任务来源。
        using (var db = open())
        {
            Attempt(() => AccountQuest(db, current!, accounts.AccountValue(otherAccount), 99, first, Guid.NewGuid(), 0, null), 1452, "cross-account character source rejected");
            Attempt(() => AccountQuest(db, current!, accounts.AccountValue(prefix + "missing"), 99, null, Guid.NewGuid(), 0, null), 1452, "missing account rejected even for nullable source");
            Attempt(() => Execute(db, current, "INSERT INTO character_skills(character_id,skill_id,level) VALUES(65535,1,1)"), 1452, "orphan character skill rejected");
            Attempt(() => Execute(db, current, "DELETE FROM characters WHERE id=" + first), 1451, "referenced character cannot be deleted");
            Attempt(() => Execute(db, current, "UPDATE characters SET account='moved' WHERE id=" + first), 1451, "parent account identity cannot escape its composite references");
            Attempt(() => AccountQuest(db, current!, accounts.AccountValue(prefix), 99, first, Guid.NewGuid(), 0, null), 1062, "shared quest natural key remains unique");
            Attempt(() => Execute(db, current, "INSERT INTO character_active_main_quests(character_id,slot,quest_id,acceptance_id) VALUES(" + first + ",2,32,'" + acceptance.ToString("N") + "')"), 1062, "nonzero acceptance cannot occupy two slots");
            foreach (string update in new[] { "answer=255", "daily_period=-1", "quest_id=30000" })
                Attempt(() => Execute(db, current, "UPDATE character_completed_quests SET " + update + " WHERE character_id=" + first + " AND quest_id=2"), 4025, "completed quest retains " + update + " bound");
            Attempt(() => Execute(db, current, "UPDATE character_skills SET level=0 WHERE character_id=" + first), 4025, "skill level zero rejected");
            Attempt(() => Execute(db, current, "UPDATE character_active_main_quests SET condition_state=4294967296 WHERE character_id=" + first), 4025, "condition state keeps unsigned wire range within signed storage");
            using (var write = accounts.BeginWrite(db, "ProgressContract.ZeroAcceptance"))
            {
                Execute(db, write.Transaction, "INSERT INTO character_active_main_quests(character_id,slot,quest_id) VALUES(" + first + ",2,32),(" + first + ",3,33)");
                Execute(db, write.Transaction, "INSERT INTO character_active_main_quests(character_id,slot,quest_id,acceptance_id) VALUES(" + second + ",1,30,'" + acceptance.ToString("N") + "')");
                AccountQuest(db, write.Transaction, accounts.AccountValue(prefix), 101, null, sharedAcceptance, 0, 0);
                write.Transaction.Commit();
            }
            using (var write = accounts.BeginWrite(db, "ProgressContract.NulStorage"))
            {
                InsertAcceptance(db, write.Transaction, first, 4, acceptance.ToString("N") + "\0a");
                InsertAcceptance(db, write.Transaction, first, 5, acceptance.ToString("N") + "\0b");
                InsertAcceptance(db, write.Transaction, first, 6, CharacterProgressSchema.ZeroAcceptance + "\0a");
                using (var count = db.CreateCommand())
                {
                    count.Transaction = write.Transaction;
                    count.CommandText = "SELECT count(*) FROM character_active_main_quests WHERE character_id=" + first + " AND slot BETWEEN 4 AND 6";
                    TestCheck.That(Convert.ToInt64(count.ExecuteScalar()) == 3, "NUL suffixes retain distinct full binary acceptance keys");
                }
                Reject(() => InsertAcceptance(db, write.Transaction, first, 7, CharacterProgressSchema.ZeroAcceptance + "\0a"), 1062,
                    "zero prefix with a NUL suffix is not the partial-index exemption");
                write.Transaction.Rollback();
            }
            using (var read = Read(db))
            {
                TestCheck.That(CharacterRepository.ReadActiveMainQuests(db, first, read).Count(q => q.AcceptanceId == Guid.Empty) == 3, "partial uniqueness preserves repeated zero acceptance");
                TestCheck.That(CharacterRepository.ReadAccountQuests(db, second, read).Answers[101] == 0, "zero answer is distinct from NULL");
                TestCheck.That(CharacterRepository.ReadActiveMainQuests(db, second, read).Any(q => q.AcceptanceId == acceptance), "same acceptance is allowed for a different character");
            }
            void Attempt(Action action, int code, string message)
            {
                using var write = accounts.BeginWrite(db, "ProgressContract.Reject"); current = write.Transaction;
                try { Reject(action, code, message); } finally { write.Transaction.Rollback(); current = null; }
            }
        }
        // 初始化后半段失败必须连角色头、前面的任务与技能一起回滚。
        using (var db = open())
        {
            using (var write = accounts.BeginWrite(db, "ProgressContract.LateFailure"))
            {
                ushort failed = CharacterRepository.InsertDirectory(db, write.Transaction, prefix, 2, Role("D"));
                Reject(() => CharacterRepository.InsertInitialProgress(db, write.Transaction, failed, [1], [new(5, 1)],
                    [new(0, 1, 0) { AcceptanceId = acceptance }, new(1, 2, 0) { AcceptanceId = acceptance }]), 1062, "late acceptance conflict rejects entire initialization");
                write.Transaction.Rollback();
            }
            TestCheck.That(!CharacterRepository.DirectoryNameExists(db, null, Role("D").Name), "failed initialization leaves no occupied name");
            using var recover = accounts.BeginWrite(db, "ProgressContract.Recover");
            ushort recovered = CharacterRepository.InsertDirectory(db, recover.Transaction, prefix, 2, Role("D"));
            CharacterRepository.InsertInitialProgress(db, recover.Transaction, recovered, [1], [new(5, 1)], [new(0, 1, 0) { AcceptanceId = Guid.NewGuid() }]);
            recover.Transaction.Commit();
        }
        using (var db = open())
        using (var snapshot = Read(db))
        {
            var before = CharacterRepository.ReadQuestProgress(db, Header(first), snapshot);
            using (var writer = open())
            using (var write = accounts.BeginWrite(writer, "ProgressContract.Concurrent"))
            {
                Execute(writer, write.Transaction, "UPDATE character_completed_quests SET answer=2 WHERE character_id=" + first + " AND quest_id=2");
                Execute(writer, write.Transaction, "INSERT INTO character_skills(character_id,skill_id,level) VALUES(" + first + ",9,3)");
                write.Transaction.Commit();
            }
            TestCheck.That(before.QuestAnswers[2] == 254 && CharacterRepository.ReadQuestProgress(db, Header(first), snapshot).QuestAnswers[2] == 254 &&
                CharacterRepository.ReadCharacterSkills(db, first, snapshot).Length == 2, "quest and skill reads keep one snapshot while another connection commits");
        }
        using (var db = open())
        using (var read = Read(db))
            TestCheck.That(CharacterRepository.ReadQuestProgress(db, Header(first), read).QuestAnswers[2] == 2 &&
                CharacterRepository.ReadCharacterSkills(db, first, read).Length == 3 && CharacterRepository.ListDirectory(db, read, prefix).Length == 3,
                "reopened progress sees committed changes and a normal request after rejection");

        using (var ledgerDb = open())
            if (HasLedger(ledgerDb)) Ledger(open, accounts, prefix);

        using (var stateDb = open())
            if (HasTable(stateDb, "character_dungeon_state")) CharacterStateStorageTests.Run(open, accounts);

        using (var learningDb = open())
            if (HasTable(learningDb, "character_skill_points")) CharacterLearningStorageTests.Run(open, accounts);

        using (var walletDb = open())
            if (HasTable(walletDb, "account_currency_balances")) AccountWalletStorageTests.Run(open, accounts, administrator);

        void CheckRead(DbConnection db, DbTransaction tx)
        {
            var shared = CharacterRepository.ReadAccountQuests(db, first, tx);
            var a = CharacterRepository.ReadQuestProgress(db, Header(first), tx, shared);
            var b = CharacterRepository.ReadQuestProgress(db, Header(second), tx);
            TestCheck.That(a.CompletedQuests.SequenceEqual(new[] { 1, 2 }) && a.QuestDailyClaims[2] == 20261116 && a.QuestAnswers[2] == 254 && !a.QuestAnswers.ContainsKey(1), "character quest ordering, daily and nullable answers round-trip");
            TestCheck.That(a.AccountCompletedQuests.SequenceEqual(new[] { 99, 100 }) && b.AccountCompletedQuests.SequenceEqual(a.AccountCompletedQuests) && b.AccountQuestAnswers[99] == 1, "same-account characters share exact quest facts");
            TestCheck.That(CharacterRepository.ReadAccountQuests(db, outsider, tx).Completed.Length == 0, "other account has its own quest facts");
            TestCheck.That(CharacterRepository.ReadCharacterSkills(db, first, tx).SequenceEqual(new CharacterSkill[] { new(5, 1), new(7, 2) }), "skills retain sorted IDs and levels");
            var active = CharacterRepository.ReadActiveMainQuests(db, first, tx);
            TestCheck.That(active.Length == 2 && active[0].Slot == 0 && active[1].ConditionState == uint.MaxValue && active[1].AcceptanceId == acceptance, "active quests retain slot order, uint state and frozen acceptance");
        }
    }

    static bool HasTable(DbConnection db, string name)
    {
        using var command = db.CreateCommand();
        command.CommandText = db is SqliteConnection ? "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name=@name" :
            "SELECT count(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@name";
        AccountDatabase.Bind(command, "@name", name); return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }
    static bool HasLedger(DbConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = db is SqliteConnection
            ? "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='account_strongway2019_event_claims'"
            : "SELECT count(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='account_strongway2019_event_claims'";
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }
    static void Ledger(Func<DbConnection> open, AccountDatabase accounts, string prefix)
    {
        string account = prefix + "historical"; const int week = 77;
        using (var db = open())
        using (var write = accounts.BeginWrite(db, "ClaimLedger.Commit"))
        {
            CharacterRepository.InsertStrongwayClaim(db, write.Transaction, account, 0, week, 65000, 1, long.MaxValue);
            CharacterRepository.InsertStrongwayClaim(db, write.Transaction, account, 2, 0, 65000, 2, 2);
            using var observer = open(); using var read = Read(observer);
            TestCheck.That(CharacterRepository.ReadStrongwayClaims(observer, read, account, week).All(value => !value), "ledger helper never commits its caller transaction");
            write.Transaction.Commit();
        }
        using (var db = open())
        {
            using (var read = Read(db))
            {
                TestCheck.That(CharacterRepository.ReadStrongwayClaims(db, read, account, week).SequenceEqual(new[] { true, false, true, false, false }),
                    "historical claim survives without account, character or mailbox FK");
                TestCheck.That(CharacterRepository.ReadStrongwayClaims(db, read, account, week + 1).SequenceEqual(new[] { false, false, true, false, false }),
                    "weekly and cumulative eligibility have separate periods");
                TestCheck.That(CharacterRepository.ReadStrongwayClaims(db, read, account + " ", week).All(value => !value), "ledger account keys retain binary padding identity");
            }
            foreach (var bad in new[] { (Spec: 0, Period: 0, Code: 4025), (Spec: 2, Period: 1, Code: 4025), (Spec: 5, Period: 0, Code: 4025), (Spec: 0, Period: week, Code: 1062) })
            {
                using var write = accounts.BeginWrite(db, "ClaimLedger.Reject");
                Reject(() => CharacterRepository.InsertStrongwayClaim(db, write.Transaction, account, bad.Spec, bad.Period, 1, 1, 1), bad.Code, "ledger period/range/duplicate rejects only current transaction");
                write.Transaction.Rollback();
            }
            using (var write = accounts.BeginWrite(db, "ClaimLedger.LateFailure"))
            {
                ushort id = CharacterRepository.InsertDirectory(db, write.Transaction, prefix, 4, new(prefix + "L", new Location(1, 0, 0, 0), null));
                CharacterRepository.InsertStrongwayClaim(db, write.Transaction, account, 1, week, id, 1, 3);
                Reject(() => CharacterRepository.InsertStrongwayClaim(db, write.Transaction, account, 4, 0, id, -1, 0), 4025, "late invalid claim refuses after prior writes");
                write.Transaction.Rollback();
            }
            using (var read = Read(db))
                TestCheck.That(!CharacterRepository.ReadStrongwayClaims(db, read, account, week)[1] && !CharacterRepository.DirectoryNameExists(db, read, prefix + "L"),
                    "outer rollback removes ledger and character head together");
        }
        using (var db = open())
        using (var snapshot = Read(db))
        {
            TestCheck.That(!CharacterRepository.ReadStrongwayClaims(db, snapshot, account, week)[1], "ledger snapshot starts before new claim");
            using (var other = open())
            using (var write = accounts.BeginWrite(other, "ClaimLedger.Recover"))
            { CharacterRepository.InsertStrongwayClaim(other, write.Transaction, account, 1, week, 65000, 3, 3); write.Transaction.Commit(); }
            TestCheck.That(!CharacterRepository.ReadStrongwayClaims(db, snapshot, account, week)[1], "ledger read keeps original snapshot across other writer");
        }
        using (var db = open())
        using (var read = Read(db)) TestCheck.That(CharacterRepository.ReadStrongwayClaims(db, read, account, week)[1], "normal claim recovers after rejection and reopens");
    }
    static Character Header(ushort id) => new(id, 0, "Test", 0, new Location(1, 0, 0, 0), null);
    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginRead() : db.BeginTransaction(IsolationLevel.RepeatableRead);
    static void AccountQuest(DbConnection db, DbTransaction tx, object account, int quest, ushort? source, Guid acceptance, int day, int? answer)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO account_completed_quests(account,quest_id,character_id,acceptance_id,daily_period,answer) VALUES(@account,@quest,@source,@acceptance,@day,@answer)";
        foreach (var (name, value) in new (string, object?)[] { ("@account", account), ("@quest", quest), ("@source", source), ("@acceptance", acceptance.ToString("N")), ("@day", day), ("@answer", answer) })
            AccountDatabase.Bind(command, name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
    static void InsertAcceptance(DbConnection db, DbTransaction tx, ushort id, int slot, string acceptance)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO character_active_main_quests(character_id,slot,quest_id,acceptance_id) VALUES(@id,@slot,1,@acceptance)";
        AccountDatabase.Bind(command, "@id", id); AccountDatabase.Bind(command, "@slot", slot); AccountDatabase.Bind(command, "@acceptance", acceptance);
        command.ExecuteNonQuery();
    }
    static DbConnection OpenMaria(string connection) { var database = new MariaDbAccountDatabase(connection); return database.Open(); }
    static void Execute(DbConnection db, DbTransaction? tx, string sql) { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; command.ExecuteNonQuery(); }
    static void Reject(Action action, int code, string message)
    {
        bool rejected = false;
        try { action(); } catch (DbException error) when (error is SqliteException { SqliteErrorCode: 19 } || error is MySqlException maria && maria.Number == code) { rejected = true; }
        TestCheck.That(rejected, message);
    }
}
