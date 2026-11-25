using System.Collections.Immutable;
using System.Data.Common;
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

    static ImmutableSortedSet<int> ReadEpicCollection(DbConnection db, DbTransaction? tx, string account)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT item_id FROM account_epic_collection WHERE account=@account ORDER BY item_id";
        DirectoryBind(command, "@account", DirectoryText(db, account));
        using var reader = command.ExecuteReader();
        var owned = ImmutableSortedSet.CreateBuilder<int>();
        while (reader.Read()) owned.Add(reader.GetInt32(0));
        return owned.ToImmutable();
    }

    InventorySnapshot RecordEpicAcquisitions(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        InventoryPlan plan, InventorySnapshot result, IEnumerable<InventoryItem> written)
    {
        if (epicCollection is not { } catalog || plan.Reason is "gm_character_copy" or "gm_character_copy_references")
            return result;
        var ids = written.Where(item => (item.Position.List is InventoryListType.Main or InventoryListType.Equipment or
                InventoryListType.PersonalCargo or InventoryListType.AccountCargo) && item.Core.Kind == ItemKind.Equipment && !item.Core.IsRental &&
                plan.BeforeIndex.FindUid(item.Uid)?.Core.ItemId != item.Core.ItemId)
            .Select(item => catalog.Resolve(item.Core.ItemId)).Where(id => id != 0 && !result.EpicCollection.Contains(id))
            .Distinct().ToArray();
        if (ids.Length == 0) return result;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = db is SqliteConnection
            ? "INSERT INTO account_epic_collection(account,item_id) VALUES(@account,@id) ON CONFLICT(account,item_id) DO NOTHING"
            : "INSERT INTO account_epic_collection(account,item_id) VALUES(@account,@id) ON DUPLICATE KEY UPDATE item_id=VALUES(item_id)";
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@id", 0);
        var idParameter = command.Parameters["@id"];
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
        using var write = database.BeginWrite(db, "CharacterRepository.BackfillEpicCollection");
        using var tx = write.Transaction;
        using var query = db.CreateCommand();
        query.Transaction = tx;
        string metadataKey = db is SqliteConnection ? "key" : "`key`";
        string openingKey = "epic_collection_opening_v2:" + catalog.OpeningRevision;
        query.CommandText = $"SELECT value FROM schema_metadata WHERE {metadataKey}=@opening";
        DirectoryBind(query, "@opening", openingKey);
        if (query.ExecuteScalar() is not null) return 0;
        string changed = db is SqliteConnection
            ? "(item_uid_before IS NOT item_uid_after OR item_id_before IS NOT item_id_after)"
            : "(NOT (item_uid_before <=> item_uid_after) OR NOT (item_id_before <=> item_id_after))";
        string rental = db is SqliteConnection
            ? "coalesce(json_extract(owned.item_core,'$.IsRental'),0)<>0"
            : "COALESCE(JSON_UNQUOTE(JSON_EXTRACT(owned.item_core,'$.IsRental')),'0') NOT IN ('false','0')";
        query.Parameters.Clear();
        query.CommandText = $"""
            SELECT account,item_id_after,created_at FROM inventory_audit_log a
            WHERE list_type=0 AND item_kind_after=1 AND item_uid_after>0
              AND {changed}
              AND NOT EXISTS (SELECT 1 FROM character_inventory_items owned
                  WHERE owned.item_uid=a.item_uid_after AND owned.account=a.account AND {rental})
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
        insert.CommandText = db is SqliteConnection
            ? "INSERT INTO account_epic_collection(account,item_id,acquired_at) VALUES(@account,@id,@acquired) ON CONFLICT(account,item_id) DO NOTHING"
            : """
              INSERT INTO account_epic_collection(account,item_id,acquired_at) SELECT @account,@id,@acquired
              WHERE NOT EXISTS (SELECT 1 FROM account_epic_collection WHERE account=@account AND item_id=@id)
              """;
        DirectoryBind(insert, "@account", DirectoryText(db, ""));
        DirectoryBind(insert, "@id", 0);
        DirectoryBind(insert, "@acquired", "");
        var rows = new Dictionary<(string Account,int Item),string>();
        int imported = 0;
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                int resolved = catalog.Resolve(reader.GetInt32(1));
                if (resolved == 0) continue;
                rows.TryAdd((DirectoryName(reader, 0), resolved), DirectoryName(reader, 2));
            }
        }
        foreach (var ((account,id), acquired) in rows)
        {
            insert.Parameters["@account"].Value = DirectoryText(db, account);
            insert.Parameters["@id"].Value = id;
            insert.Parameters["@acquired"].Value = acquired;
            imported += insert.ExecuteNonQuery();
        }
        query.CommandText = $"INSERT INTO schema_metadata({metadataKey},value) VALUES(@opening,'complete')";
        DirectoryBind(query, "@opening", openingKey);
        query.ExecuteNonQuery();
        tx.Commit();
        return imported;
    }

    internal int BackfillEpicOwnedCollection()
    {
        if (epicCollection is not { } catalog) return 0;
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.BackfillEpicOwnedCollection");
        using var tx = write.Transaction;
        using var query = db.CreateCommand();
        query.Transaction = tx;
        string metadataKey = db is SqliteConnection ? "key" : "`key`";
        string openingKey = "epic_collection_owned_opening_v2:" + catalog.OpeningRevision;
        query.CommandText = $"SELECT value FROM schema_metadata WHERE {metadataKey}=@opening";
        DirectoryBind(query, "@opening", openingKey);
        if (query.ExecuteScalar() is not null) return 0;

        string sameOwner = db is SqliteConnection ? "IS" : "<=>";
        string isNotRental = db is SqliteConnection
            ? "coalesce(json_extract(i.item_core,'$.IsRental'),0)=0"
            : "COALESCE(JSON_UNQUOTE(JSON_EXTRACT(i.item_core,'$.IsRental')),'0') IN ('false','0')";
        query.Parameters.Clear();
        query.CommandText = $"""
            SELECT s.account,json_extract(i.item_core,'$.ItemId')
            FROM character_inventory_slots s
            JOIN character_inventory_items i ON i.item_uid=s.item_uid AND i.account=s.account
                AND i.character_id {sameOwner} s.character_id
            WHERE s.list_type IN (@main,@equipmentList,@personal,@warehouse)
                AND json_extract(i.item_core,'$.Kind')=@equipment
                AND {isNotRental}
            """;
        DirectoryBind(query, "@personal", (int)InventoryListType.PersonalCargo);
        DirectoryBind(query, "@main", (int)InventoryListType.Main);
        DirectoryBind(query, "@equipmentList", (int)InventoryListType.Equipment);
        DirectoryBind(query, "@warehouse", (int)InventoryListType.AccountCargo);
        DirectoryBind(query, "@equipment", (int)ItemKind.Equipment);
        var warehouseEntries = new HashSet<(string Account, int Item)>();
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                int resolved = catalog.Resolve(Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture));
                if (resolved != 0) warehouseEntries.Add((DirectoryName(reader, 0), resolved));
            }
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = db is SqliteConnection
            ? "INSERT INTO account_epic_collection(account,item_id) VALUES(@account,@item) ON CONFLICT(account,item_id) DO NOTHING"
            : """
                INSERT INTO account_epic_collection(account,item_id) SELECT @account,@item
                WHERE NOT EXISTS (SELECT 1 FROM account_epic_collection WHERE account=@account AND item_id=@item)
                """;
        DirectoryBind(insert, "@account", DirectoryText(db, ""));
        DirectoryBind(insert, "@item", 0);
        int imported = 0;
        foreach (var (account, item) in warehouseEntries)
        {
            insert.Parameters["@account"].Value = DirectoryText(db, account);
            insert.Parameters["@item"].Value = item;
            imported += insert.ExecuteNonQuery();
        }
        query.Parameters.Clear();
        query.CommandText = $"INSERT INTO schema_metadata({metadataKey},value) VALUES(@opening,'complete')";
        DirectoryBind(query, "@opening", openingKey);
        query.ExecuteNonQuery();
        tx.Commit();
        return imported;
    }

    internal (int Returned, int Accounts) ReturnLegacyCollectBoxes(ItemCatalog items, DateTimeOffset now)
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ReturnLegacyCollectBoxes");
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
                stored.Add((DirectoryName(reader, 0), checked((ushort)reader.GetInt32(1)), checked((byte)reader.GetInt32(2)),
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
        return (stored.Count, stored.Select(slot => slot.Account).Distinct(StringComparer.Ordinal).Count());
    }
}
