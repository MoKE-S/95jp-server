using System.Data;
using System.Data.Common;
using DfoServer.Game.Accounts;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class ClientSettingsRepository
{
    public bool SaveSeenNotice(AccountOwners.Lease owner, byte id) => owner.Execute(() =>
    {
        if (id >= 128) throw new InvalidDataException("已看提示编号无效");
        using var db = database.Open();
        using (var query = db.CreateCommand())
        {
            query.CommandText = "SELECT 1 FROM account_seen_notices WHERE account=@account AND notice_id=@id";
            SettingsBind(query, "@account", owner.Account);
            SettingsBind(query, "@id", id);
            if (query.ExecuteScalar() is not null) return false;
        }
        using var write = database.BeginWrite(db, "ClientSettingsRepository.SaveSeenNotice");
        using var tx = write.Transaction;
        using var update = db.CreateCommand();
        update.Transaction = tx;
        update.CommandText = (db is SqliteConnection ? "INSERT INTO account_seen_notices(account,notice_id) VALUES(@account,@id) ON CONFLICT DO NOTHING" : "INSERT INTO account_seen_notices(account,notice_id) SELECT @account,@id WHERE NOT EXISTS(SELECT 1 FROM account_seen_notices WHERE account=@account AND notice_id=@id)");
        SettingsBind(update, "@account", owner.Account);
        SettingsBind(update, "@id", id);
        bool changed = update.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    });
}
