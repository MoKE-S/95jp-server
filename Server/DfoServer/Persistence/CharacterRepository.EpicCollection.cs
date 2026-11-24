using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    internal const string EpicCollectionSchema = """
        CREATE TABLE account_epic_collection (
            account TEXT NOT NULL,
            item_id INTEGER NOT NULL CHECK(item_id>0),
            acquired_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            PRIMARY KEY(account,item_id)
        ) STRICT;
        """;

    static ImmutableSortedSet<int> ReadEpicCollection(SqliteConnection db, SqliteTransaction? tx, string account)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT item_id FROM account_epic_collection WHERE account=$account ORDER BY item_id";
        command.Parameters.AddWithValue("$account", account);
        using var reader = command.ExecuteReader();
        var owned = ImmutableSortedSet.CreateBuilder<int>();
        while (reader.Read()) owned.Add(reader.GetInt32(0));
        return owned.ToImmutable();
    }

    InventorySnapshot RecordEpicAcquisitions(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        InventoryPlan plan, InventorySnapshot result, IEnumerable<InventoryItem> written)
    {
        if (epicCollection is not { } catalog || plan.Reason is "gm_character_copy" or "gm_character_copy_references")
            return result;
        var ids = written.Where(item => item.Position.List == InventoryListType.Main && item.Core.Kind == ItemKind.Equipment &&
                plan.BeforeIndex.FindUid(item.Uid)?.Core.ItemId != item.Core.ItemId)
            .Select(item => catalog.Resolve(item.Core.ItemId)).Where(id => id != 0 && !result.EpicCollection.Contains(id))
            .Distinct().ToArray();
        if (ids.Length == 0) return result;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO account_epic_collection(account,item_id) VALUES($account,$id) ON CONFLICT(account,item_id) DO NOTHING";
        command.Parameters.AddWithValue("$account", owner.Account);
        var idParameter = command.Parameters.Add("$id", SqliteType.Integer);
        foreach (int id in ids)
        {
            idParameter.Value = id;
            command.ExecuteNonQuery();
        }
        return result with { EpicCollection = result.EpicCollection.Union(ids) };
    }

    internal int BackfillEpicCollection()
    {
        if (epicCollection is not { } catalog) return 0;
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.BackfillEpicCollection");
        using var tx = write.Transaction;
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT value FROM schema_metadata WHERE key='epic_collection_opening_v1'";
        if (query.ExecuteScalar() is not null) return 0;
        query.CommandText = """
            SELECT account,item_id_after,created_at FROM inventory_audit_log
            WHERE list_type=0 AND item_kind_after=1 AND item_uid_after>0
              AND (item_uid_before IS NOT item_uid_after OR item_id_before IS NOT item_id_after)
              AND action_name IN (
                'reward_grant','reward_grant_core','dungeon_direct_pickup','dungeon_card_reward',
                'raid_reward','clear_reward','special_dungeon_clear_reward','boss_rush_reward',
                'altar_clear_reward','grief_tower_reward','despair_clear_reward','operation_hope_reward',
                'mail_claim','auction_buy','npc_shop_buy','cash_shop_buy','secret_shop_buy',
                'recipe_craft','epic_production_complete','epic_book_craft','reward_epic_exchange',
                'epic_piece_shop_exchange','epic_exchange','quest_complete','booster_open','lottery_open',
                'battle_pass_reward','expedition_claim','monster_mock_battle_reward','privilege_login_reward')
            ORDER BY audit_id
            """;
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO account_epic_collection(account,item_id,acquired_at)
            VALUES($account,$id,$acquired) ON CONFLICT(account,item_id) DO NOTHING
            """;
        var account = insert.Parameters.Add("$account", SqliteType.Text);
        var id = insert.Parameters.Add("$id", SqliteType.Integer);
        var acquired = insert.Parameters.Add("$acquired", SqliteType.Text);
        int imported = 0;
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                int resolved = catalog.Resolve(reader.GetInt32(1));
                if (resolved == 0) continue;
                account.Value = reader.GetString(0);
                id.Value = resolved;
                acquired.Value = reader.GetString(2);
                imported += insert.ExecuteNonQuery();
            }
        }
        query.CommandText = "INSERT INTO schema_metadata(key,value) VALUES('epic_collection_opening_v1','complete')";
        query.ExecuteNonQuery();
        tx.Commit();
        return imported;
    }

    internal int BackfillEpicWarehouseCollection()
    {
        if (epicCollection is not { } catalog) return 0;
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.BackfillEpicWarehouseCollection");
        using var tx = write.Transaction;
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT value FROM schema_metadata WHERE key='epic_collection_warehouse_opening_v1'";
        if (query.ExecuteScalar() is not null) return 0;

        query.CommandText = """
            SELECT s.account,json_extract(i.item_core,'$.ItemId')
            FROM character_inventory_slots s
            JOIN character_inventory_items i ON i.item_uid=s.item_uid AND i.account=s.account
                AND i.character_id IS s.character_id
            WHERE s.list_type IN ($personal,$account)
                AND json_extract(i.item_core,'$.Kind')=$equipment
                AND coalesce(json_extract(i.item_core,'$.IsRental'),0)=0
            """;
        query.Parameters.AddWithValue("$personal", (int)InventoryListType.PersonalCargo);
        query.Parameters.AddWithValue("$account", (int)InventoryListType.AccountCargo);
        query.Parameters.AddWithValue("$equipment", (int)ItemKind.Equipment);
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO account_epic_collection(account,item_id)
            VALUES($account,$item) ON CONFLICT(account,item_id) DO NOTHING
            """;
        var account = insert.Parameters.Add("$account", SqliteType.Text);
        var item = insert.Parameters.Add("$item", SqliteType.Integer);
        int imported = 0;
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                int resolved = catalog.Resolve(reader.GetInt32(1));
                if (resolved == 0) continue;
                account.Value = reader.GetString(0);
                item.Value = resolved;
                imported += insert.ExecuteNonQuery();
            }
        }
        query.Parameters.Clear();
        query.CommandText = "INSERT INTO schema_metadata(key,value) VALUES('epic_collection_warehouse_opening_v1','complete')";
        query.ExecuteNonQuery();
        tx.Commit();
        return imported;
    }

    internal int ReturnLegacyCollectBoxes(ItemCatalog items, DateTimeOffset now)
    {
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ReturnLegacyCollectBoxes");
        using var tx = write.Transaction;
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT account,character_id,box_index,slot_index,item_id FROM character_collectbox_slots
            ORDER BY account,character_id,box_index,slot_index
            """;
        var stored = new List<(string Account, ushort Character, byte Box, ushort Slot, int Item)>();
        using (var reader = query.ExecuteReader())
            while (reader.Read())
                stored.Add((reader.GetString(0), checked((ushort)reader.GetInt32(1)), checked((byte)reader.GetInt32(2)),
                    checked((ushort)reader.GetInt32(3)), reader.GetInt32(4)));
        foreach (var slot in stored)
        {
            var recipient = FindMailRecipientById(db, tx, slot.Character);
            if (recipient is null || recipient.Account != slot.Account)
                throw new InvalidDataException("旧收集箱宝珠归属无效");
            var core = InventoryRewardGrantService.Create(items.Get(slot.Item), 1, now, 0, 0, shopExpiration: true);
            if (!core.IsStackable) throw new InvalidDataException($"旧宝珠返还物品不能堆叠：{slot.Item}");
            var item = new InventoryItem(0, new(InventoryListType.Main, 0), core);
            var (error, mail) = DeliverMailInTransaction(db, tx, new(
                FormattableString.Invariant($"epic-collection-retire:{slot.Character}:{slot.Box}:{slot.Slot}:{Guid.NewGuid():N}"),
                recipient, "收集箱", "旧收集箱返还", 0, [item], now.ToUnixTimeSeconds()));
            if (error != MailboxError.None || mail == 0)
                throw new InvalidOperationException($"旧收集箱宝珠返还失败：{error}");
        }
        query.CommandText = "DELETE FROM character_collectbox_slots; DELETE FROM character_collectbox_expirations; DELETE FROM character_collectbox_state;";
        query.ExecuteNonQuery();
        tx.Commit();
        return stored.Count;
    }
}
