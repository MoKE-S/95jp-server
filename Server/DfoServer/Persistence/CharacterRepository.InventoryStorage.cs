using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // DataSource不能区分同主机的不同端口/协议；证明绑定完整连接选项及实际数据库。
    // 清除账号口令后只保存摘要，既不保留凭据，也不跨实例复用物品快照。
    static string InventoryDatabaseIdentity(DbConnection db)
    {
        if (db is SqliteConnection) return db.DataSource;
        var identity = new MySqlConnectionStringBuilder(db.ConnectionString) { Database = db.Database, UserID = "", Password = "" };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ConnectionString)));
    }

    // SQLite的IS在此用于可空owner身份；MariaDB须显式使用NULL安全等号。
    const string MariaInventoryItemsQuery = """
        SELECT i.item_uid,COALESCE(s.list_type,b.list_type),COALESCE(s.slot_index,b.slot_index),i.item_core,a.detail,p.detail FROM character_inventory_items i
        LEFT JOIN character_inventory_slots s ON s.item_uid=i.item_uid AND s.account=i.account AND s.character_id <=> i.character_id
        LEFT JOIN character_title_book_slots b ON b.item_uid=i.item_uid AND b.account=i.account AND b.character_id=i.character_id
        LEFT JOIN inventory_avatar_details a ON a.item_uid=i.item_uid
        LEFT JOIN inventory_creature_details p ON p.item_uid=i.item_uid
        WHERE i.account=@account AND i.owner_character_id=COALESCE(@id,0) AND i.character_id <=> @id
          AND NOT EXISTS(SELECT 1 FROM mailbox_attachments m WHERE m.item_uid=i.item_uid)
        ORDER BY 2,3;
        """;
}
