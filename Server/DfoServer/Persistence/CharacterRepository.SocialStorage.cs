using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static DbParameter TextParameter(DbCommand command, string name)
    {
        var parameter = command.CreateParameter(); parameter.ParameterName = name;
        parameter.DbType = DbType.String; command.Parameters.Add(parameter); return parameter;
    }

    // 原SQLite writer串行检查双方好友/请求容量；Maria只锁本次两账号，按原账号Ordinal顺序逐行取得。
    static void LockSocialAccounts(DbConnection db, DbTransaction tx, string first, string second)
    {
        if (db is SqliteConnection) return;
        foreach (string account in new[] { first, second }.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            using var command = db.CreateCommand(); command.Transaction = tx;
            command.CommandText = "SELECT account_id FROM accounts WHERE account_id=@account FOR UPDATE";
            GuildBind(command, "@account", account);
            if (command.ExecuteScalar() is null) throw new InvalidOperationException("社交参与账号已移除");
        }
    }
}
