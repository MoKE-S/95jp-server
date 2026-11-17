using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Pvp;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterManagementStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);
    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count; string root = Path.Combine(Path.GetTempPath(), "character-management-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Character management fixture required");
                if (fixture.Purpose != "isolated-r95-character-management-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal)) throw new InvalidDataException("Explicit isolated character management fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            Contract(storage, new CharacterRepository(control));
            if (config is null) { CharacterCopyTests.Run(); CharacterRenameCardTests.RunCore(); }
            else
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(query.ExecuteScalar()) == 0, "Maria角色管理未写默认SQLite角色库");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "character_management_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository)
    {
        string token = Guid.NewGuid().ToString("N"), prefix = "c" + token[..7];
        var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000); var owners = new AccountOwners();
        auth.Create(prefix + "a", "management-password"); auth.Create(prefix + "b", "management-password");
        using var owner = owners.Acquire(prefix + "a", () => { }); using var other = owners.Acquire(prefix + "b", () => { });
        T Write<T>(AccountOwners.Lease lease, Work<T> work) => lease.Execute(() =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "CharacterManagement.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
        T Query<T>(Func<DbConnection, DbTransaction, T> read)
        { using var db = storage.Open(); using var tx = Read(db); return read(db, tx); }
        void Sql(string sql, params (string Name, object Value)[] values)
        { using var db = storage.Open(); using var command = db.CreateCommand(); command.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(command, name, value); command.ExecuteNonQuery(); }
        long Number(string sql) => Query((db, tx) => { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); });
        Character Load(AccountOwners.Lease lease, ushort id) => Query((db, tx) => CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, tx, lease.Account).Single(r => r.Id == id), tx));
        var room = new Location(1, 1, 100, 100); Guid acceptance = Guid.NewGuid(), trainingCopy = Guid.NewGuid();
        var source = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) =>
        {
            commit = true; return repository.CreateInTransaction(db, tx, owner, new(prefix + "Src", room, room)
            {
                Level = 95, CompletedQuests = [100, 101], Skills = [new(1, 2)], ActiveMainQuests = [new(0, 102, 3) { AcceptanceId = acceptance }],
                Inventory = new([
                    new(0, new(InventoryListType.Main, 121), new(3175, ItemKind.Material, 13)),
                    new(0, new(InventoryListType.Main, 65), new(2660698, ItemKind.Consumable, 3)),
                    new(0, new(InventoryListType.Avatar, 0), new(6000001, ItemKind.Avatar, 0)) { Avatar = new() },
                    new(0, new(InventoryListType.Avatar, 1), new(6000002, ItemKind.Avatar, 0)) { Avatar = new() },
                    new(0, new(InventoryListType.Pet, 0), new(24, ItemKind.Creature, 0)) { Creature = new() { Name = "测试宠物", Level = 3 } }
                ], Gold: 12345)
            });
        });
        var foreign = Write(other, (DbConnection db, DbTransaction tx, out bool commit) => { commit = true; return repository.CreateInTransaction(db, tx, other, new(prefix + "Tkn", room, room)); });
        source = Load(owner, source.Id);
        var avatar = source.Inventory.Find(new(InventoryListType.Avatar, 0))!; var clone = source.Inventory.Find(new(InventoryListType.Avatar, 1))!;
        var sockets = Enumerable.Repeat(new AvatarSocket(0, 0), 5).ToImmutableArray();
        var after = source.Inventory with
        {
            AccountCargo = source.Inventory.AccountCargo with { Capacity = 8 },
            Items = source.Inventory.Items.Replace(clone, clone with { Avatar = clone.Avatar! with { ClearAvatarId = avatar.Core.ItemId, ClearAvatarSourceUid = avatar.Uid } })
                .Add(new(0, new(InventoryListType.AccountCargo, 0), new(3175, ItemKind.Material, 7)))
                .Add(new(0, new(InventoryListType.AccountCommon, 0), new(490013716, ItemKind.Material, 9))),
            AvatarPresets = new(1, [new(0, "套装", [new(0, clone.Uid, (uint)clone.Core.ItemId, (uint)avatar.Core.ItemId, 0, 0, sockets, avatar.Uid)])])
        };
        var expectedSource = source;
        Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => { var result = repository.CommitInventoryInTransaction(db, tx, owner, expectedSource, new(expectedSource.Inventory, after, "test_copy_source")); commit = true; return result; });
        var learning = new CharacterLearningState(0, [new(0, 0, 0, []), new(1, 0, 0, [])]);
        var training = new PvpTrainingSkills(learning, 102, acceptance) { CopyChoice = 1, CopyQuestId = 2674, CopyAcceptanceId = trainingCopy }; training.Validate();
        Sql($"INSERT INTO character_pvp_training_skills(character_id,state_json,operation_id,before_revision) VALUES({source.Id},@json,@operation,0)", ("@json", JsonSerializer.Serialize(training)), ("@operation", trainingCopy.ToString("N")));
        Sql($"INSERT INTO character_hotkey_settings(character_id,account,profile,hotkeys) VALUES({source.Id},@account,0,@keys)", ("@account", owner.Account), ("@keys", new byte[] { 73, 48, 49, 9, 55, 55, 10 }));
        source = Load(owner, source.Id); string sourceBefore = JsonSerializer.Serialize(source);
        var request = new CharacterCopyRequest(source.Name, source.Id, source.Revision, prefix + "Copy", room, room);
        Character Copy() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CopyCharacterInTransaction(db, tx, out commit, owner, request));
        Fault(storage, "character_hotkey_settings", "INSERT", true);
        try { RejectDb(() => Copy(), "复制关联行晚失败回滚新角色、私有UID和金币"); } finally { Fault(storage, "character_hotkey_settings", "INSERT", false); }
        TestCheck.That(Query((db, tx) => CharacterRepository.ListDirectory(db, tx, owner.Account)).Length == 1 && JsonSerializer.Serialize(Load(owner, source.Id)) == sourceBefore, "失败复制不留下半份角色，也不改原件和共享资产");
        var copied = Copy();
        TestCheck.That(copied.Id != source.Id && copied.Slot != source.Slot && copied.Inventory.Gold == source.Inventory.Gold && copied.CompletedQuests.SequenceEqual(source.CompletedQuests), "复制分配新身份/空槽，完整个人金币与任务保留");
        var privateItems = source.Inventory.Items.Where(i => i.Position.List is not (InventoryListType.AccountCargo or InventoryListType.AccountCommon)).ToArray();
        TestCheck.That(privateItems.All(i => copied.Inventory.Find(i.Position) is { } next && next.Uid != i.Uid) && copied.Inventory.AccountWallet.Same(source.Inventory.AccountWallet) &&
            source.Inventory.Items.Where(i => i.Position.List is InventoryListType.AccountCargo or InventoryListType.AccountCommon).All(i => copied.Inventory.Find(i.Position) == i), "私人物品新UID，与账号共享仓/钱包原实例隔离");
        var nextOriginal = copied.Inventory.Find(new(InventoryListType.Avatar, 0))!; var nextClone = copied.Inventory.Find(new(InventoryListType.Avatar, 1))!;
        TestCheck.That(nextClone.Avatar!.ClearAvatarSourceUid == nextOriginal.Uid && copied.Inventory.AvatarPresets.Presets.Single().Parts.Single().ClearAvatarSourceUid == nextOriginal.Uid &&
            copied.Inventory.Items.Single(i => i.Creature is not null).Core.Value == copied.Inventory.Items.Single(i => i.Creature is not null).Uid, "克隆装扮/预设/宠物完整引用只指向新角色私有实例");
        TestCheck.That(copied.ActiveMainQuests.Single().AcceptanceId != acceptance && copied.PvpTrainingSkills is { } copiedTraining &&
            copiedTraining.AcceptanceId == copied.ActiveMainQuests.Single().AcceptanceId && copiedTraining.CopyAcceptanceId != trainingCopy && copiedTraining.CopyAcceptanceId != Guid.Empty, "跨表接取GUID与训练JSON引用同一映射，不能消费原件资格");
        TestCheck.That(JsonSerializer.Serialize(Load(owner, source.Id)) == sourceBefore && copied.Guild is null && copied.Marriage is null, "复制不修改原角色、共享版本或社会身份");
        Reject<InvalidDataException>(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CopyCharacterInTransaction(db, tx, out commit, owner, request with { NewName = foreign.Name.ToUpperInvariant() })), "复制全局ASCII重名拒绝后可继续");
        string target = prefix + "Ren";
        Fault(storage, "character_name_history", "INSERT", true);
        try { RejectDb(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => { var result = repository.RenameInTransaction(db, tx, owner, copied, target); commit = true; return result; }), "GM改名历史晚失败回滚名称和版本"); } finally { Fault(storage, "character_name_history", "INSERT", false); }
        TestCheck.That(Load(owner, copied.Id).Name == copied.Name && Query((db, tx) => repository.ReadNameHistoryInTransaction(db, tx, owner, copied.Id)).IsEmpty, "失败改名不伪造曾用名");
        copied = Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => { var result = repository.RenameInTransaction(db, tx, owner, copied, target); commit = true; return result; });
        TestCheck.That(copied.Name == target && Query((db, tx) => repository.ReadNameHistoryInTransaction(db, tx, owner, copied.Id)).Single().Name == request.NewName, "GM改名和曾用名同事务提交");
        var cardSlot = new InventorySlot(InventoryListType.Main, 65); var cardBefore = copied;
        var remove = InventoryDeleteService.Plan(copied.Inventory, cardSlot, copied.Inventory.Find(cardSlot)!.Core.Value, 1);
        var cardPlan = new InventoryPlan(copied.Inventory, remove.Plan!.After, "character_rename_card", new(copied, requirePosition: true));
        Character? Activate() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.ActivateRenameCardInTransaction(db, tx, out commit, owner, cardBefore, cardPlan));
        Fault(storage, "character_rename_pending", "INSERT", true);
        try { RejectDb(() => Activate(), "更名资格晚失败回滚扣卡与版本"); } finally { Fault(storage, "character_rename_pending", "INSERT", false); }
        TestCheck.That(Load(owner, copied.Id).Inventory.Find(cardSlot)!.Core.Count == 3, "激活更名失败后卡片保留");
        copied = Activate()!;
        CharacterRenameFailure Complete(string name) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CompleteRenameCardInTransaction(db, tx, out commit, owner, copied, name));
        TestCheck.That(Complete(foreign.Name.ToUpperInvariant()) == CharacterRenameFailure.Duplicate && Complete("非法!") == CharacterRenameFailure.InvalidName, "普通重名/非法名不消费更名资格");
        Fault(storage, "character_rename_pending", "DELETE", true);
        try { RejectDb(() => Complete(prefix + "Card"), "更名卡清资格晚失败回滚名称与历史"); } finally { Fault(storage, "character_rename_pending", "DELETE", false); }
        TestCheck.That(Complete(prefix + "Card") == CharacterRenameFailure.None, "失败恢复后同一资格可正常完成更名"); copied = Load(owner, copied.Id);
        TestCheck.That(copied.Inventory.Find(cardSlot)!.Core.Count == 2 && Query((db, tx) => repository.ReadNameHistoryInTransaction(db, tx, owner, copied.Id)).Length == 2, "更名卡只扣一次并保存完整两次历史");
        var deletion = Query((db, tx) => repository.LoadDeletionTargetInTransaction(db, tx, owner, copied.Slot));
        string unknown = "character_management_extra_" + token[..6];
        Sql($"CREATE TABLE {unknown}(character_id BIGINT, value BIGINT, FOREIGN KEY(character_id) REFERENCES characters(id))");
        try
        {
            Reject<InvalidDataException>(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CopyCharacterInTransaction(db, tx, out commit, owner, request with { NewName = prefix + "More" })), "发现未知角色关联表时复制整体拒绝");
            Reject<InvalidDataException>(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.DeleteInTransaction(db, tx, out commit, owner, deletion)), "未知外键依赖不能被删角静默级联");
        }
        finally { Sql("DROP TABLE " + unknown); }
        string marriage = Guid.NewGuid().ToString("N"); long context = System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue);
        string Gifts(bool settled) => JsonSerializer.Serialize(new { Wedding = new { Gifts = new[] { new { CharacterId = copied.Id, Settled = settled } } } });
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Sql($"INSERT INTO marriage_records(marriage_id,context_id,revision,first_id,second_id,first_account,second_account,state,created_at,ended_at,aggregate_json) VALUES('{marriage}',{context},1,{source.Id},{foreign.Id},@first,@second,0,{unix},{unix},@json)", ("@first", owner.Account), ("@second", other.Account), ("@json", Gifts(false)));
        var busy = Query((db, tx) => repository.LoadDeletionTargetInTransaction(db, tx, owner, copied.Slot));
        TestCheck.That(busy.MarriageBusy, "历史婚礼未结礼金仍阻止受益角色删角，JSON false保持原数值语义");
        Reject<InvalidDataException>(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.DeleteInTransaction(db, tx, out commit, owner, busy)), "未结礼金拒绝不能删除角色或托管来源");
        Sql($"UPDATE marriage_records SET aggregate_json=@json WHERE marriage_id='{marriage}'", ("@json", Gifts(true)));
        deletion = Query((db, tx) => repository.LoadDeletionTargetInTransaction(db, tx, owner, copied.Slot));
        TestCheck.That(!deletion.MarriageBusy, "礼金结清后普通删角资格恢复，不置永久失败");
        Reject<InvalidDataException>(() => Write(other, (DbConnection db, DbTransaction tx, out bool commit) => repository.DeleteInTransaction(db, tx, out commit, other, deletion)), "跨账号删角拒绝不影响合法账号");
        Fault(storage, "characters", "DELETE", true, "OLD.id=" + copied.Id);
        try { RejectDb(() => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.DeleteInTransaction(db, tx, out commit, owner, deletion)), "删角最终主行失败回滚前面的物品和历史清理"); } finally { Fault(storage, "characters", "DELETE", false); }
        TestCheck.That(Load(owner, copied.Id).Inventory.Items.Length == copied.Inventory.Items.Length && Query((db, tx) => repository.ReadNameHistoryInTransaction(db, tx, owner, copied.Id)).Length == 2, "删角晚失败完整保留个人实例和曾用名");
        var originalSnapshot = JsonSerializer.Serialize(Load(owner, source.Id));
        Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.DeleteInTransaction(db, tx, out commit, owner, deletion));
        TestCheck.That(Query((db, tx) => CharacterRepository.ListDirectory(db, tx, owner.Account)).Length == 1 && JsonSerializer.Serialize(Load(owner, source.Id)) == originalSnapshot && Load(other, foreign.Id).Name == foreign.Name, "合法删角只清理目标，原件/共享资产/其它账号保持");
        TestCheck.That(Number($"SELECT count(*) FROM character_inventory_items WHERE character_id={copied.Id}") == 0 && Number($"SELECT count(*) FROM character_name_history WHERE character_id={copied.Id}") == 0, "目标私有UID和角色历史同事务清除");
        TestCheck.That(Number($"SELECT count(*) FROM marriage_records WHERE marriage_id='{marriage}'") == 1, "删角不清除历史婚礼聚合和已结礼金记录");
    }

    static DbTransaction Read(DbConnection db) => db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : ((MySqlConnection)db).BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true);
    static void Fault(AccountDatabase storage, string table, string operation, bool create, string condition = "1=1")
    {
        using var db = storage.Open(); using var command = db.CreateCommand(); string name = "r17_fault_" + table;
        command.CommandText = create ? db is SqliteConnection ? $"CREATE TRIGGER {name} BEFORE {operation} ON {table} WHEN {condition} BEGIN SELECT RAISE(ABORT,'fixture failure'); END" :
            $"CREATE TRIGGER {name} BEFORE {operation} ON {table} FOR EACH ROW BEGIN IF {condition} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Fixture failure'; END IF; END" : "DROP TRIGGER " + name;
        command.ExecuteNonQuery();
    }
    static void RejectDb(Action action, string message)
    { try { action(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException error) when (error.Number == 1644) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
