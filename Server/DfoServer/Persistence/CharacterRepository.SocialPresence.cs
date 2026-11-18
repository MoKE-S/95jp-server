using Microsoft.Data.Sqlite;
using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Social;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ISocialPresenceStore
{
    public void ObserveSocialAccountOnline(AccountOwners.Lease owner, long observedAtUnix) => owner.Execute(() =>
    {
        if (observedAtUnix <= 0) return false;
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ObserveSocialAccountOnline");

        var result = ObserveSocialAccountOnlineInTransaction(db, write.Transaction, out bool commit, owner, observedAtUnix);
        if (commit) write.Transaction.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool ObserveSocialAccountOnlineInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, long observedAtUnix)
    {
        commit = false;
        if (observedAtUnix <= 0) return false;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_social_presence(account,last_seen_unix) VALUES(@account,@observed)
            ON CONFLICT(account) DO UPDATE SET last_seen_unix=max(last_seen_unix,excluded.last_seen_unix)
            """ : "UPDATE account_social_presence SET last_seen_unix=GREATEST(last_seen_unix,@observed) WHERE account=@account; INSERT INTO account_social_presence(account,last_seen_unix) SELECT @account,@observed WHERE NOT EXISTS(SELECT 1 FROM account_social_presence WHERE account=@account)");
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@observed", observedAtUnix);
        bool changed = command.ExecuteNonQuery() != 0;
        commit = true;
        return changed;
    }
}
