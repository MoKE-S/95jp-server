using System.Collections.Immutable;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class SqlBatchStorageTests
{
    static void Inventory(AccountDatabase storage, CharacterRepository repository)
    {
        var owners = new AccountOwners();
        using var owner = Owner(storage, owners, "batchinv" + Guid.NewGuid().ToString("N")[..8]);
        var created = repository.Create(owner, new("BatchInv", new(1, 0, 10, 20), null)
        { Inventory = InventorySnapshot.Empty with { CargoCapacity = 264 } });
        using (var db = storage.Open())
        {
            Execute(db, null, "INSERT INTO account_cargo(account) SELECT @account WHERE NOT EXISTS(SELECT 1 FROM account_cargo WHERE account=@account)",
                ("@account", storage.AccountValue(owner.Account)));
            Execute(db, null, "UPDATE account_cargo SET capacity=240 WHERE account=@account", ("@account", storage.AccountValue(owner.Account)));
        }
        var character = repository.LoadCharacter(owner, created.Slot);
        That(character.Inventory.AccountCargo.Capacity == 240 && character.Inventory.CargoCapacity == 264, "隔离夹具显式准备角色和账号仓库容量");
        var items = ImmutableArray.CreateBuilder<InventoryItem>();
        void Item(InventoryListType list, int slot, int id, ItemKind kind, int value) =>
            items.Add(new(0, new(list, checked((short)slot)), new(id, kind, value)));
        for (int i = 0; i < 240; i++) Item(InventoryListType.PersonalCargo, i, 1001, ItemKind.Material, 1);
        for (int i = 0; i < 200; i++) Item(InventoryListType.AccountCargo, i, 1001, ItemKind.Material, 1);
        for (int i = 0; i < 56; i++)
        {
            Item(InventoryListType.Main, 9 + i, 2001, ItemKind.Equipment, 0);
            Item(InventoryListType.Main, 65 + i, 1002, ItemKind.Consumable, 1);
            Item(InventoryListType.Main, 121 + i, 1001, ItemKind.Material, 1);
        }
        for (int i = 0; i < 256; i++)
        {
            Item(InventoryListType.TitleGeneral, i, 2001, ItemKind.Equipment, 0);
            Item(InventoryListType.TitleSpecific, i, 2001, ItemKind.Equipment, 0);
        }
        for (short i = 0; i < 2; i++)
        {
            items.Add(new(0, new(InventoryListType.Avatar, i), new(2002, ItemKind.Avatar, 0)) { Avatar = new() });
            items.Add(new(0, new(InventoryListType.Pet, i), new(2003, ItemKind.Creature, 0)) { Creature = new() });
        }
        var after = character.Inventory with { Items = items.ToImmutable() };
        after.Validate(allocating: true);
        var grant = new InventoryPlan(character.Inventory, after, "batch-grant");
        CheckLimit(grant);
        var saved = repository.CommitInventory(owner, character, grant);
        That(saved.Inventory.Items.Length == 1124 && saved.Inventory.Items.All(item => item.Uid > 0), "1124槽批量发放保留全部实例");
        That(saved.Inventory.Items.Where(item => item.Avatar is not null || item.Creature is not null)
            .All(item => item.Core.Value == item.Uid), "宠物和时装核心回填真实UID");
        Audit(storage, owner, saved.Id, grant, saved.Inventory);
        long roleUid = saved.Inventory.Find(new(InventoryListType.PersonalCargo, 0))!.Uid;
        long sharedUid = saved.Inventory.Find(new(InventoryListType.AccountCargo, 0))!.Uid;
        var moved = saved.Inventory with { Items = saved.Inventory.Items.Select(item => item with
        {
            Position = item.Uid == roleUid ? new(InventoryListType.AccountCargo, 199) :
                item.Uid == sharedUid ? new(InventoryListType.PersonalCargo, 239) : item.Position.List switch
                {
                    InventoryListType.PersonalCargo => new(InventoryListType.PersonalCargo, checked((short)(239 - item.Position.Index))),
                    InventoryListType.AccountCargo => new(InventoryListType.AccountCargo, checked((short)(199 - item.Position.Index))),
                    _ => item.Position
                }
        }).ToImmutableArray() };
        var sort = new InventoryPlan(saved.Inventory, moved, "batch-sort");
        var sorted = repository.CommitInventory(owner, saved, sort);
        That(sorted.Inventory.Find(new(InventoryListType.AccountCargo, 199))!.Uid == roleUid &&
            sorted.Inventory.Find(new(InventoryListType.PersonalCargo, 239))!.Uid == sharedUid, "跨角色/账号NULL归属的大批整理保留UID");
        Audit(storage, owner, sorted.Id, sort, sorted.Inventory);
        using (var db = storage.Open())
        {
            That(Scalar(db, null, "SELECT count(*) FROM character_inventory_items WHERE item_uid=@uid AND character_id IS NULL AND account=@account",
                ("@uid", roleUid), ("@account", storage.AccountValue(owner.Account))) == 1, "迁入账号仓库实例真实NULL归属");
            var removed = sorted.Inventory.Items.Where(item => item.Uid == roleUid || item.Uid == sharedUid).ToArray();
            var plan = new InventoryPlan(sorted.Inventory, sorted.Inventory with
                { Items = sorted.Inventory.Items.RemoveRange(removed) }, "batch-lost-owner");
            string before = InventoryRows(db, owner.Account);
            bool rejected = false;
            using (var write = storage.BeginWrite(db, "batch-owner-fixture"))
            {
                Execute(db, write.Transaction, "DELETE FROM character_inventory_items WHERE item_uid=@uid", ("@uid", sharedUid));
                try { repository.WriteInventory(db, write.Transaction, owner, sorted.Id, plan, plan.After); }
                catch (InvalidOperationException error) when (error.Message == "物品删除失去所有权") { rejected = true; }
                write.Transaction.Rollback();
            }
            That(rejected && InventoryRows(db, owner.Account) == before, "分组删物部分失权时整笔位置、实例和审计事务回滚");
        }
        var dropping = new InventoryPlan(sorted.Inventory, sorted.Inventory with { Items = [] }, "batch-delete");
        CheckLimit(dropping);
        var dropped = repository.CommitInventory(owner, sorted, dropping);
        That(dropped.Inventory.Items.IsEmpty, "924个角色及200个账号废弃物品跨798 UID分片删除无遗漏");
        Audit(storage, owner, dropped.Id, dropping, dropped.Inventory);
        using (var db = storage.Open())
        {
            Execute(db, null, db is SqliteConnection
                ? "UPDATE sqlite_sequence SET seq=2147483647 WHERE name='character_inventory_items'"
                : "ALTER TABLE character_inventory_items AUTO_INCREMENT=2147483648");
        }
        var overflow = new InventoryPlan(dropped.Inventory, dropped.Inventory with { Items = dropped.Inventory.Items.Add(
            new(0, new(InventoryListType.Avatar, 2), new(2002, ItemKind.Avatar, 0)) { Avatar = new() }) }, "batch-overflow");
        bool overflowed = false;
        try { repository.CommitInventory(owner, dropped, overflow); }
        catch (OverflowException) { overflowed = true; }
        var reloaded = repository.LoadCharacter(owner, created.Slot);
        That(overflowed && reloaded.Revision == dropped.Revision && reloaded.Inventory.Items.IsEmpty,
            "UID超出i32时仍在原checked回写处失败并回滚整笔发放");

        void CheckLimit(InventoryPlan plan)
        {
            if (storage is not SqliteAccountDatabase) return;
            using var db = storage.Open(); var sqlite = (SqliteConnection)db;
            int previous = SQLitePCL.raw.sqlite3_limit(sqlite.Handle, 9, 800);
            try
            {
                using var write = storage.BeginWrite(db, "batch-limit-fixture");
                var trial = repository.WriteInventory(db, write.Transaction, owner, character.Id, plan, plan.After);
                That(trial.Items.Length == plan.After.Items.Length, "800变量实际硬限下跨399槽、798 UID、160插入及40审计分片完成");
                write.Transaction.Rollback();
            }
            finally { SQLitePCL.raw.sqlite3_limit(sqlite.Handle, 9, previous); }
        }
    }

    static string InventoryRows(DbConnection db, string account) =>
        Rows(db, "SELECT * FROM character_inventory_items WHERE account=@account ORDER BY item_uid", ("@account", account)) +
        Rows(db, "SELECT * FROM character_inventory_slots WHERE account=@account ORDER BY list_type,slot_index", ("@account", account)) +
        Rows(db, "SELECT * FROM inventory_audit_log WHERE account=@account ORDER BY audit_id", ("@account", account));

    static void Audit(AccountDatabase storage, AccountOwners.Lease owner, ushort character,
        InventoryPlan plan, InventorySnapshot after)
    {
        using var db = storage.Open();
        using var command = Command(db, null, "SELECT account,character_id,generation,action_name,list_type,slot_index,item_uid_before,item_uid_after,item_id_before,item_id_after,value_before,value_after,item_kind_before,item_kind_after,count_before,count_after,count_delta,core_hash_before,core_hash_after FROM inventory_audit_log WHERE account=@account AND action_name=@action ORDER BY audit_id",
            ("@account", storage.AccountValue(owner.Account)), ("@action", plan.Reason));
        using var reader = command.ExecuteReader();
        foreach (var slot in plan.ChangedSlots)
        {
            That(reader.Read(), "跨40行审计分片保留原slots顺序与行数");
            var old = plan.BeforeIndex.Find(slot); var current = after.Find(slot);
            object?[] expected = [owner.Account, character, owner.Generation, plan.Reason, (byte)slot.List, slot.Index,
                old?.Uid, current?.Uid, old?.Core.ItemId, current?.Core.ItemId, old?.Core.Value, current?.Core.Value,
                old is null ? null : (byte)old.Core.Kind, current is null ? null : (byte)current.Core.Kind,
                old?.Core.Count ?? 0, current?.Core.Count ?? 0, (current?.Core.Count ?? 0) - (old?.Core.Count ?? 0), Hash(old), Hash(current)];
            That(Enumerable.Range(0, 19).All(i => Equals(Cell(reader.GetValue(i)), Cell(expected[i]))), "审计19列含角色归属、UID、数量及完整核心摘要保持一致");
        }
        That(!reader.Read(), "审计不重复插入额外行");
        static string? Hash(InventoryItem? item)
        {
            if (item is null) return null;
            string core = JsonSerializer.Serialize(item.Core);
            string json = item.Avatar is null && item.Creature is null ? core :
                "{\"Core\":" + core + ",\"Avatar\":" + JsonSerializer.Serialize(item.Avatar) + ",\"Creature\":" + JsonSerializer.Serialize(item.Creature) + "}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        }
    }
}
