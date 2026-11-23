using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterReadStorageTests
{
    sealed record Fixture(string Purpose, string? Source, string? SourceSha256, string? ConnectionString,
        string? Expected, string Output);
    sealed record Row(ushort Id, string Sha256, int Items);
    sealed record Report(string State, string Provider, Row[] Characters, int Assertions);

    internal static Task RunAsync(string config)
    {
        int before = TestCheck.Count;
        var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Read fixture required");
        if (fixture.Purpose != "isolated-r95-character-read-tests" || File.Exists(fixture.Output))
            throw new InvalidDataException("Explicit read fixture and new report required");
        AccountDatabase? database = null;
        Func<DbConnection> open;
        if (fixture.Source is { } source)
        {
            using var file = File.OpenRead(source);
            if (Convert.ToHexStringLower(SHA256.HashData(file)) != fixture.SourceSha256) throw new InvalidDataException("Read source fingerprint differs");
            open = () =>
            {
                var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
                db.Open(); return db;
            };
        }
        else
        {
            var selected = new MySqlConnectionStringBuilder(fixture.ConnectionString ?? "");
            if (!selected.Database.StartsWith("r95_progress_", StringComparison.Ordinal)) throw new InvalidDataException("Isolated read schema required");
            database = new MariaDbAccountDatabase(selected.ConnectionString); open = database.Open;
        }
        Report? expected = fixture.Expected is null ? null : JsonSerializer.Deserialize<Report>(File.ReadAllText(fixture.Expected));
        var expectedIds = expected?.Characters.Select(row => row.Id).ToHashSet();
        var rows = new List<Row>();
        using (var db = open())
        using (var tx = Read(db))
        {
            var accounts = new List<string>();
            using (var command = db.CreateCommand())
            {
                command.Transaction = tx; command.CommandText = "SELECT DISTINCT account FROM characters ORDER BY account";
                using var reader = command.ExecuteReader();
                while (reader.Read()) accounts.Add(reader.GetValue(0) is byte[] bytes ? new System.Text.UTF8Encoding(false, true).GetString(bytes) : reader.GetString(0));
            }
            foreach (string account in accounts)
            {
                var directory = CharacterRepository.ListDirectory(db, tx, account);
                if (expectedIds is not null) directory = directory.Where(role => expectedIds.Contains(role.Id)).ToArray();
                if (directory.Length == 0) continue;
                var shared = CharacterRepository.ReadAccountInventory(db, account, tx);
                foreach (var header in directory)
                {
                    var role = CharacterRepository.ReadProgress(db, header, tx, shared);
                    string hash = Hash(role);
                    TestCheck.That(Hash(CharacterRepository.ReadProgress(db, header, tx)) == hash, "完整角色的独立读取与账号共享读取一致");
                    var reused = CharacterRepository.ReadProgress(db, header, tx, reuseInventory: role.Inventory);
                    TestCheck.That(Hash(reused) == hash && reused.Inventory.Items == role.Inventory.Items, "同库同版本复用实际物品快照且保留完整角色");
                    rows.Add(new(role.Id, hash, role.Inventory.Items.Length));
                }
            }
        }
        rows.Sort((a, b) => a.Id.CompareTo(b.Id));
        TestCheck.That(rows.Count > 0 && rows.Select(row => row.Id).Distinct().Count() == rows.Count, "完整角色读取具有唯一持久身份");
        if (expected is not null) TestCheck.That(rows.SequenceEqual(expected.Characters), "MariaDB完整角色逐角色与冻结SQLite的规范化快照一致");
        if (database is not null) InventoryContract(database);
        var report = new Report("character_read_passed", database is null ? "SQLite" : "MariaDB", rows.ToArray(), TestCheck.Count - before);
        File.WriteAllText(fixture.Output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(new { report.State, report.Provider, Characters = rows.Count, Items = rows.Sum(row => row.Items), report.Assertions,
            FullReadProgress = true, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static string Hash(Character character)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(character));
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) Canonical(document.RootElement, writer);
        return Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
    }

    static void Canonical(JsonElement element, Utf8JsonWriter writer)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(property.Name); Canonical(property.Value, writer); }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray(); foreach (var value in element.EnumerateArray()) Canonical(value, writer); writer.WriteEndArray();
        }
        else element.WriteTo(writer);
    }

    static void InventoryContract(AccountDatabase database)
    {
        var repository = new CharacterRepository(database);
        string account = "i" + Guid.NewGuid().ToString("N")[..8];
        new AuthenticationService(new AuthenticationRepository(database), 100000).Create(account, "inventory-password");
        var owners = new AccountOwners(); using var owner = owners.Acquire(account, () => { });
        owner.Execute(() =>
        {
            ushort id;
            using (var db = database.Open()) using (var write = database.BeginWrite(db, "ReadStorage.Create"))
            {
                id = CharacterRepository.InsertDirectory(db, write.Transaction, account, 0, new(account + "A", new Location(1, 0, 0, 0), null));
                Execute(db, write.Transaction, "INSERT INTO account_cargo(account,capacity) VALUES(@account,8)", ("@account", database.AccountValue(account)));
                SeedReads(db, write.Transaction, database, account, id);
                write.Transaction.Commit();
            }
            InventorySnapshot initial;
            using (var db = database.Open()) using (var tx = Read(db)) initial = CharacterRepository.ReadInventory(db, id, tx);
            var planned = initial with { Items = [new(0, new(InventoryListType.Main, 121), new(1001, ItemKind.Material, 3)),
                new(0, new(InventoryListType.Avatar, 0), new(2001, ItemKind.Avatar, 0)) { Avatar = new() { ClearAvatarId = 2002 } },
                new(0, new(InventoryListType.AccountCargo, 0), new(1002, ItemKind.Material, 7))] };
            InventorySnapshot committed;
            using (var db = database.Open()) using (var write = database.BeginWrite(db, "ReadStorage.Items"))
            {
                committed = repository.WriteInventory(db, write.Transaction, owner, id, new(initial, planned, "read.items"), planned);
                TestCheck.That(committed.Items.All(item => item.Uid > 0) && committed.Items.Single(item => item.Avatar is not null).Core.Value == committed.Items.Single(item => item.Avatar is not null).Uid,
                    "物品与详情同连接生成持久UID并回填核心");
                using var other = database.Open(); using var read = Read(other);
                TestCheck.That(CharacterRepository.ReadInventory(other, id, read).Items.IsEmpty, "物品参与者不提交外层事务");
                write.Transaction.Commit();
            }
            using (var db = database.Open()) using (var read = Read(db))
            {
                var actual = CharacterRepository.ReadInventory(db, id, read);
                TestCheck.That(HashInventory(actual) == HashInventory(committed), "重开读取保留角色物品、详情与可空owner的账号仓");
                committed = actual; // 复用证明须来自实际读取，不能把参与者返回值冒充已读版本。
            }
            var material = committed.Items.Single(item => item.Core.ItemId == 1001);
            var moved = committed with { Items = committed.Items.Replace(material, material with { Position = new(InventoryListType.AccountCargo, 1) }) };
            using (var db = database.Open()) using (var write = database.BeginWrite(db, "ReadStorage.MoveRollback"))
            {
                repository.WriteInventory(db, write.Transaction, owner, id, new(committed, moved, "read.rollback"), moved);
                write.Transaction.Rollback();
            }
            using (var db = database.Open()) using (var read = Read(db))
                TestCheck.That(CharacterRepository.ReadInventory(db, id, read, reuseInventory: committed).Items == committed.Items && AuditCount(db, read, account, database) == 3,
                    "回滚恢复物品owner、位置、版本和审计");
            using (var db = database.Open()) using (var write = database.BeginWrite(db, "ReadStorage.Move"))
            {
                repository.WriteInventory(db, write.Transaction, owner, id, new(committed, moved, "read.move"), moved);
                write.Transaction.Commit();
            }
            InventorySnapshot after;
            using (var db = database.Open()) using (var read = Read(db))
            {
                after = CharacterRepository.ReadInventory(db, id, read, reuseInventory: committed);
                TestCheck.That(after.Items != committed.Items && after.Items.Single(item => item.Uid == material.Uid).Position.List == InventoryListType.AccountCargo,
                    "角色转账号仓保持UID并由事务版本使旧快照失效");
            }
            using (var db = database.Open()) using (var write = database.BeginWrite(db, "ReadStorage.RejectOwner"))
            {
                Execute(db, write.Transaction, "DELETE FROM character_inventory_slots WHERE item_uid=@uid", ("@uid", material.Uid));
                Reject(() => Execute(db, write.Transaction, "INSERT INTO character_title_book_slots(character_id,account,list_type,slot_index,item_uid) VALUES(@id,@account,18,0,@uid)",
                    ("@id", id), ("@account", database.AccountValue(account)), ("@uid", material.Uid)), 1452, "不符物品owner的称号位置被拒绝");
                write.Transaction.Rollback();
            }
            var avatar = after.Items.Single(item => item.Avatar is not null);
            using (var db = database.Open()) using (var write = database.BeginWrite(db, "ReadStorage.Exclusive"))
            {
                Reject(() => Execute(db, write.Transaction, "INSERT INTO character_title_book_slots(character_id,account,list_type,slot_index,item_uid) VALUES(@id,@account,18,1,@uid)",
                    ("@id", id), ("@account", database.AccountValue(account)), ("@uid", avatar.Uid)), 1644, "同一物品不可同时占背包和称号簿");
                write.Transaction.Rollback();
            }
            var modified = after with { Items = after.Items.Replace(avatar, avatar with { Avatar = avatar.Avatar! with { ClearAvatarId = 2003 } }) };
            using (var db = database.Open()) using (var write = database.BeginWrite(db, "ReadStorage.Detail"))
            {
                repository.WriteInventory(db, write.Transaction, owner, id, new(after, modified, "read.detail"), modified);
                write.Transaction.Commit();
            }
            using (var db = database.Open()) using (var read = Read(db))
            {
                TestCheck.That(CharacterRepository.ReadInventory(db, id, read, reuseInventory: after).Items.Single(item => item.Uid == avatar.Uid).Avatar!.ClearAvatarId == 2003,
                    "普通拒绝后详情upsert正常恢复且旧详情快照失效");
                var role = CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, read, account).Single(), read);
                TestCheck.That(role.Guild?.Name == "迁移" + account && role.Guild.Appearance.Mark == 3 && role.PvpPrivate?.RecreateDays == 1 &&
                    role.CollectBox.Items.Length == 1 && role.TitleProgress.Count == 1 && role.Inventory.ConsumableStates.Length == 1,
                    "公会与外观、专用角色、收集箱、称号和二进制账号持续状态非空读取贯通");
            }
            ConcurrentPositions(database, account, id);
            return true;
        });
    }

    static void SeedReads(DbConnection db, DbTransaction tx, AccountDatabase database, string account, ushort id)
    {
        using var guild = db.CreateCommand(); guild.Transaction = tx;
        guild.CommandText = "INSERT INTO guilds(name,address,master_character_id,created_at_unix) VALUES(@name,@address,@id,1) RETURNING guild_id";
        AccountDatabase.Bind(guild, "@name", database.AccountValue("迁移" + account)); AccountDatabase.Bind(guild, "@address", account); AccountDatabase.Bind(guild, "@id", id);
        long guildId = Convert.ToInt64(guild.ExecuteScalar());
        Execute(db, tx, "INSERT INTO guild_members(guild_id,character_id,joined_at_unix) VALUES(@guild,@id,1)", ("@guild", guildId), ("@id", id));
        Execute(db, tx, "INSERT INTO guild_appearance(guild_id,mark) VALUES(@guild,3)", ("@guild", guildId));
        (string Name, object Value)[] owner = [("@id", id), ("@account", database.AccountValue(account))];
        foreach (string sql in new[] {
            "INSERT INTO account_pvp_private_characters(account,job,grow_type,character_id,blocked_until,recreate_days) VALUES(@account,0,0,@id,0,1)",
            "INSERT INTO character_consumable_states(character_id,account,kind,item_id,until_ms,maintenance,cool_group) VALUES(@id,@account,0,1003,10000,0,0)",
            "INSERT INTO character_collectbox_state(character_id,account,selected_box) VALUES(@id,@account,1)",
            "INSERT INTO character_collectbox_slots(character_id,account,box_index,slot_index,item_id) VALUES(@id,@account,1,0,1001)",
            "INSERT INTO character_title_progress(character_id,account,quest_id,remaining1,remaining2,remaining3) VALUES(@id,@account,10,1,0,0)",
            "INSERT INTO character_various_buffs(character_id,account,buffs) VALUES(@id,@account,'[]')",
            "INSERT INTO item_making_skill_info(charac_no,account,weapon) VALUES(@id,@account,123)" }) Execute(db, tx, sql, owner);
    }

    static long AuditCount(DbConnection db, DbTransaction tx, string account, AccountDatabase database)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT count(*) FROM inventory_audit_log WHERE account=@account";
        AccountDatabase.Bind(command, "@account", database.AccountValue(account)); return Convert.ToInt64(command.ExecuteScalar());
    }

    static void ConcurrentPositions(AccountDatabase database, string account, ushort id)
    {
        using var first = database.Open(); using var second = database.Open();
        using var tx = first.BeginTransaction(IsolationLevel.ReadCommitted);
        using var create = first.CreateCommand(); create.Transaction = tx;
        create.CommandText = "INSERT INTO character_inventory_items(character_id,account,item_core) VALUES(@id,@account,@core) RETURNING item_uid";
        AccountDatabase.Bind(create, "@id", id); AccountDatabase.Bind(create, "@account", database.AccountValue(account));
        AccountDatabase.Bind(create, "@core", JsonSerializer.Serialize(new ItemCore(1001, ItemKind.Material, 1)));
        long uid = Convert.ToInt64(create.ExecuteScalar()); tx.Commit();
        using var held = first.BeginTransaction(IsolationLevel.ReadCommitted);
        Execute(first, held, "INSERT INTO character_title_book_slots(character_id,account,list_type,slot_index,item_uid) VALUES(@id,@account,18,2,@uid)",
            ("@id", id), ("@account", database.AccountValue(account)), ("@uid", uid));
        using var entered = new ManualResetEventSlim();
        // 此夹具要观察真实SQL等待；用独立线程并确认已BEGIN，避免把线程池排队算进锁等待窗口。
        var waiting = Task.Factory.StartNew(() =>
        {
            using var write = second.BeginTransaction(IsolationLevel.ReadCommitted);
            entered.Set();
            try
            {
                Execute(second, write, "INSERT INTO character_inventory_slots(character_id,account,list_type,slot_index,item_uid) VALUES(@id,@account,0,122,@uid)",
                    ("@id", id), ("@account", database.AccountValue(account)), ("@uid", uid));
                write.Commit(); return 0;
            }
            catch (MySqlException error) { write.Rollback(); return error.Number; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            TestCheck.That(entered.Wait(TimeSpan.FromSeconds(5)), "跨容器争用线程已进入真实事务");
            using var observer = database.Open(); using var observe = observer.CreateCommand();
            observe.CommandText = "SELECT count(*) FROM information_schema.INNODB_LOCK_WAITS w JOIN information_schema.INNODB_TRX t ON t.trx_id=w.requesting_trx_id WHERE t.trx_mysql_thread_id=@thread";
            AccountDatabase.Bind(observe, "@thread", ((MySqlConnection)second).ServerThread);
            var deadline = System.Diagnostics.Stopwatch.StartNew(); bool blocked = false;
            while (!waiting.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(4))
            { if (Convert.ToInt64(observe.ExecuteScalar()) > 0) { blocked = true; break; } Thread.Sleep(20); }
            TestCheck.That(blocked, "同UID跨容器争用真实等待物品行锁");
            held.Commit();
            TestCheck.That(waiting.GetAwaiter().GetResult() == 1644, "前一位置提交后第二容器拒绝重复归属");
        }
        finally
        {
            if (held.Connection is not null) held.Rollback();
            waiting.GetAwaiter().GetResult();
        }
    }

    static string HashInventory(InventorySnapshot value) => JsonSerializer.Serialize(value.Items);
    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : ((MySqlConnection)db).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    static void Execute(DbConnection db, DbTransaction tx, string sql, params (string Name, object Value)[] values)
    { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(command, name, value); command.ExecuteNonQuery(); }
    static void Reject(Action action, int code, string message)
    { try { action(); } catch (MySqlException error) when (error.Number == code) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
