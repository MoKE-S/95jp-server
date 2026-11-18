using System.Data.Common;
using System.Text;

namespace DfoServer.Persistence;

internal sealed record GmAccountRow(string Account, bool Disabled, long Revision, int Characters);
internal sealed record GmCharacterRow(int Id, int Slot, string Name, int Job, int GrowType, int Level, long Gold, long Revision);

// GM 站点的只读账号目录：只执行 SELECT，不取账号 owner，因此不会顶掉在线玩家；不读取口令字段。
internal sealed class GmAccountDirectory(AccountDatabase database)
{
    internal GmAccountDirectory(string path) : this(new SqliteAccountDatabase(path)) { }

    public GmAccountRow[] ListAccounts()
    {
        using var db = database.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT a.account_id,a.disabled,a.revision,(SELECT count(*) FROM characters c WHERE c.account=a.account_id)
            FROM accounts a WHERE a.account_id IS NOT NULL ORDER BY a.account_id
            """;
        using var reader = cmd.ExecuteReader();
        var rows = new List<GmAccountRow>();
        while (reader.Read())
            rows.Add(new(Text(reader, 0), Convert.ToInt32(reader.GetValue(1)) != 0, Convert.ToInt64(reader.GetValue(2)), Convert.ToInt32(reader.GetValue(3))));
        return [.. rows];
    }

    public GmCharacterRow[]? ListCharacters(string account)
    {
        using var db = database.Open();
        using var snapshot = AccountDatabase.ReadSnapshot(db);
        using var exists = db.CreateCommand();
        exists.Transaction = snapshot;
        exists.CommandText = "SELECT 1 FROM accounts WHERE account_id=@account";
        AccountDatabase.Bind(exists, "@account", database.AccountValue(account));
        if (exists.ExecuteScalar() is null)
            return null;
        using var cmd = db.CreateCommand();
        cmd.Transaction = snapshot;
        cmd.CommandText = "SELECT id,slot,name,job,grow_type,level,gold,revision FROM characters WHERE account=@account ORDER BY slot";
        AccountDatabase.Bind(cmd, "@account", database.AccountValue(account));
        using var reader = cmd.ExecuteReader();
        var rows = new List<GmCharacterRow>();
        while (reader.Read())
            rows.Add(new(Convert.ToInt32(reader.GetValue(0)), Convert.ToInt32(reader.GetValue(1)), Text(reader, 2),
                Convert.ToInt32(reader.GetValue(3)), Convert.ToInt32(reader.GetValue(4)), Convert.ToInt32(reader.GetValue(5)),
                Convert.ToInt64(reader.GetValue(6)), Convert.ToInt64(reader.GetValue(7))));
        return [.. rows];
    }

    static string Text(DbDataReader reader, int ordinal) => reader.GetValue(ordinal) is byte[] bytes
        ? new UTF8Encoding(false, true).GetString(bytes) : reader.GetString(ordinal);
}
