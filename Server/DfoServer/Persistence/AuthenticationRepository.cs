using DfoServer.Game.Auth;
using System.Collections.Immutable;
using System.Data.Common;

namespace DfoServer.Persistence;

public sealed class AuthenticationRepository : IAccountCredentialStore
{
    internal const string RetiredAccountsSchema = "CREATE TABLE retired_accounts(account_id TEXT NOT NULL PRIMARY KEY REFERENCES accounts(account_id))";
    readonly AccountDatabase database;
    readonly Action<int, int, int>? onCredentialRetry;
    bool SupportsRetirement => database is not MariaDbAccountDatabase maria || maria.IsFullGameSchema;
    string RetirementPredicate => SupportsRetirement
        ? " AND NOT EXISTS (SELECT 1 FROM retired_accounts WHERE account_id=@account)" : "";

    public AuthenticationRepository(string path) : this(new SqliteAccountDatabase(path)) { }
    internal AuthenticationRepository(AccountDatabase database, Action<int, int, int>? onCredentialRetry = null)
    {
        this.database = database;
        this.onCredentialRetry = onCredentialRetry;
    }

    public AccountCredential? Find(string accountId)
    {
        using var db = database.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT salt,password_hash,iterations,disabled,revision FROM accounts WHERE account_id=@account";
        AccountDatabase.Bind(cmd, "@account", database.AccountValue(accountId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new(new(((byte[])reader[0]).ToImmutableArray(), ((byte[])reader[1]).ToImmutableArray(), reader.GetInt32(2)),
            reader.GetInt32(3) != 0, reader.GetInt64(4));
    }

    public bool TryCreate(string accountId, PasswordCredential password)
    {
        using var db = database.Open();
        // 单语句写也要走写闸门：自动提交同样会占住 writer，绕过闸门就仍有撞锁的可能。
        using var write = database.BeginWrite(db, "AuthenticationRepository.TryCreate");
        using var cmd = db.CreateCommand();
        cmd.Transaction = write.Transaction;
        // 只忽略账号唯一键冲突，其他约束或 I/O 故障不能伪装成已有账号。
        cmd.CommandText = database.UsesUpdateReturning
            ? "INSERT INTO accounts(account_id,salt,password_hash,iterations) VALUES(@account,@salt,@hash,@iterations) ON CONFLICT(account_id) DO NOTHING"
            : "INSERT INTO accounts(account_id,salt,password_hash,iterations) VALUES(@account,@salt,@hash,@iterations)";
        AccountDatabase.Bind(cmd, "@account", database.AccountValue(accountId));
        AccountDatabase.Bind(cmd, "@salt", password.Salt.ToArray());
        AccountDatabase.Bind(cmd, "@hash", password.Hash.ToArray());
        AccountDatabase.Bind(cmd, "@iterations", password.Iterations);
        try
        {
            bool created = cmd.ExecuteNonQuery() == 1;
            write.Transaction.Commit();
            return created;
        }
        catch (DbException error) when (database.IsAccountCreateConflict(error))
        {
            write.Transaction.Rollback();
            return false;
        }
    }

    public bool SetDisabled(string accountId, bool disabled)
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "AuthenticationRepository.SetDisabled");
        using var cmd = db.CreateCommand();
        cmd.Transaction = write.Transaction;
        cmd.CommandText = "UPDATE accounts SET disabled=@disabled,revision=revision+1 WHERE account_id=@account" + RetirementPredicate;
        AccountDatabase.Bind(cmd, "@disabled", disabled ? 1 : 0);
        AccountDatabase.Bind(cmd, "@account", database.AccountValue(accountId));
        bool changed = cmd.ExecuteNonQuery() == 1;
        write.Transaction.Commit();
        return changed;
    }

    public bool ChangePassword(string accountId, PasswordCredential password)
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "AuthenticationRepository.ChangePassword");
        using var tx = write.Transaction;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE accounts SET salt=@salt,password_hash=@hash,iterations=@iterations,revision=revision+1 WHERE account_id=@account" + RetirementPredicate;
        AccountDatabase.Bind(cmd, "@salt", password.Salt.ToArray());
        AccountDatabase.Bind(cmd, "@hash", password.Hash.ToArray());
        AccountDatabase.Bind(cmd, "@iterations", password.Iterations);
        AccountDatabase.Bind(cmd, "@account", database.AccountValue(accountId));
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }

    public AccountCredentialState? TryUpdate(string accountId, long expectedRevision, PasswordCredential? password, bool? disabled)
    {
        if (expectedRevision < 0 || expectedRevision == long.MaxValue || (password is null) == (disabled is null))
            throw new ArgumentException("Expected revision and exactly one account change are required");
        const string action = "AuthenticationRepository.TryUpdate";
        // CAS 的账号、期望版本和新值均已固定。整个主体只读写本事务，不发布内存状态。
        if (database is MariaDbAccountDatabase maria)
            return maria.RunReplayableWrite(action, Apply, onCredentialRetry);
        using var db = database.Open();
        using var write = database.BeginWrite(db, action);
        var result = Apply(db, write.Transaction);
        write.Transaction.Commit();
        return result;

        AccountCredentialState? Apply(DbConnection connection, DbTransaction tx) =>
            ApplyCredentialUpdate(connection, tx, accountId, expectedRevision, password, disabled);
    }

    AccountCredentialState? ApplyCredentialUpdate(DbConnection db, DbTransaction tx, string accountId,
        long expectedRevision, PasswordCredential? password, bool? disabled)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = (password is not null
            ? "UPDATE accounts SET salt=@salt,password_hash=@hash,iterations=@iterations,revision=revision+1 WHERE account_id=@account AND revision=@revision"
            : "UPDATE accounts SET disabled=@disabled,revision=revision+1 WHERE account_id=@account AND revision=@revision") + RetirementPredicate;
        if (database.UsesUpdateReturning) cmd.CommandText += " RETURNING disabled,revision";
        AccountDatabase.Bind(cmd, "@account", database.AccountValue(accountId));
        AccountDatabase.Bind(cmd, "@revision", expectedRevision);
        if (password is not null)
        {
            AccountDatabase.Bind(cmd, "@salt", password.Salt.ToArray());
            AccountDatabase.Bind(cmd, "@hash", password.Hash.ToArray());
            AccountDatabase.Bind(cmd, "@iterations", password.Iterations);
        }
        else
            AccountDatabase.Bind(cmd, "@disabled", disabled == true ? 1 : 0);
        if (!database.UsesUpdateReturning)
        {
            if (cmd.ExecuteNonQuery() == 0) return null;
            // UPDATE保留此行写锁，同连接/同事务读出实际状态；不是SELECT后另开写事务。
            cmd.CommandText = "SELECT disabled,revision FROM accounts WHERE account_id=@account";
        }
        using var row = cmd.ExecuteReader();
        return row.Read() ? new(row.GetInt32(0) != 0, row.GetInt64(1)) : null;
    }

    internal bool TryRetire(string accountId, long expectedRevision)
    {
        if (!SupportsRetirement || expectedRevision is < 0 or long.MaxValue) return false;
        using var db = database.Open();
        using var write = database.BeginWrite(db, "AuthenticationRepository.TryRetire");
        using var cmd = db.CreateCommand();
        cmd.Transaction = write.Transaction;
        cmd.CommandText = """
            UPDATE accounts SET disabled=1,revision=revision+1
            WHERE account_id=@account AND revision=@revision
              AND NOT EXISTS (SELECT 1 FROM retired_accounts WHERE account_id=@account)
              AND NOT EXISTS (SELECT 1 FROM characters WHERE account=@account)
            """;
        AccountDatabase.Bind(cmd, "@account", database.AccountValue(accountId));
        AccountDatabase.Bind(cmd, "@revision", expectedRevision);
        if (cmd.ExecuteNonQuery() != 1) return false;
        cmd.Parameters.RemoveAt("@revision");
        cmd.CommandText = "INSERT INTO retired_accounts(account_id) VALUES(@account)";
        cmd.ExecuteNonQuery();
        write.Transaction.Commit();
        return true;
    }
}
