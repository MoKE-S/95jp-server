using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static ImmutableArray<ShopPurchaseCount> ReadShopPurchases(DbConnection db, string account, ushort characterId, DbTransaction? transaction)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT npc_id,item_id,character_id,reset_daily,day,count FROM shop_purchase_counts
            WHERE account=@account AND character_id=@id ORDER BY npc_id,item_id,character_id,reset_daily;
            """;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@id", characterId);
        var rows = ImmutableArray.CreateBuilder<ShopPurchaseCount>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                rows.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2) == 0, reader.GetBoolean(3), reader.GetInt32(4), reader.GetInt32(5)));
        command.CommandText = """
            SELECT item_id,period,day,count FROM item_purchase_counts
            WHERE account=@account AND character_id=@id ORDER BY item_id,period;
            """;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                rows.Add(new(0, reader.GetInt32(0), characterId == 0, false, reader.GetInt32(2), reader.GetInt32(3))
                { Period = (ItemPurchasePeriod)reader.GetInt32(1) });
        return rows.ToImmutable();
    }

    static void WriteShopPurchases(DbConnection db, DbTransaction transaction, string account, ushort characterId,
        InventorySnapshot before, InventorySnapshot after)
    {
        if (ShopPurchaseCount.Same(before.ShopPurchases, after.ShopPurchases))
            return;
        if (before.ShopPurchases.Any(old => !after.ShopPurchases.Any(old.SameKey)))
            throw new InvalidOperationException("商店业务不能删除既有限购记录");
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        string legacySql = (db is SqliteConnection ? """
            INSERT INTO shop_purchase_counts(account,character_id,npc_id,item_id,reset_daily,day,count)
            VALUES(@account,@id,@npc,@item,@daily,@day,@count)
            ON CONFLICT(account,character_id,npc_id,item_id,reset_daily) DO UPDATE SET day=excluded.day,count=excluded.count;
            """ : "INSERT INTO shop_purchase_counts(account,character_id,npc_id,item_id,reset_daily,day,count) VALUES(@account,@id,@npc,@item,@daily,@day,@count) ON DUPLICATE KEY UPDATE day=VALUES(day),count=VALUES(count)");
        foreach (var row in after.ShopPurchases.Where(row => !before.ShopPurchases.Contains(row)))
        {
            // CommitInventory 已在同一写事务内核对角色 revision 与完整旧限购快照。
            command.Parameters.Clear();
            command.CommandText = row.Period == ItemPurchasePeriod.Legacy ? legacySql : (db is SqliteConnection ? """
                INSERT INTO item_purchase_counts(account,character_id,item_id,period,day,count)
                VALUES(@account,@id,@item,@period,@day,@count)
                ON CONFLICT(account,character_id,item_id,period) DO UPDATE SET day=excluded.day,count=excluded.count;
                """ : "INSERT INTO item_purchase_counts(account,character_id,item_id,period,day,count) VALUES(@account,@id,@item,@period,@day,@count) ON DUPLICATE KEY UPDATE day=VALUES(day),count=VALUES(count)");
            DirectoryBind(command, "@account", DirectoryText(db, account));
            DirectoryBind(command, "@id", row.AccountWide ? 0 : characterId);
            DirectoryBind(command, "@item", row.ItemId);
            if (row.Period == ItemPurchasePeriod.Legacy)
            {
                DirectoryBind(command, "@npc", row.NpcId);
                DirectoryBind(command, "@daily", row.ResetDaily);
            }
            else DirectoryBind(command, "@period", (int)row.Period);
            DirectoryBind(command, "@day", row.Day);
            DirectoryBind(command, "@count", row.Count);
            command.ExecuteNonQuery();
        }
    }
}
