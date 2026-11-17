using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 原SQLite writer把跨账号名称占用检查与写入串行化；Maria仅在实际改名时锁此行。
    // 锁随原事务结束释放，不取得其它账号owner，不把普通拒绝变成永久失败。
    static void LockAdventureName(DbConnection db, DbTransaction tx)
    {
        if (db is SqliteConnection) return;
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT id FROM __r95_account_schema WHERE id=1 FOR UPDATE";
        if (command.ExecuteScalar() is null) throw new InvalidDataException("冒险团名称写入缺少已审数据库身份");
    }
}
