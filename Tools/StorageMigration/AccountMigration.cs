using System.Data;
using DfoServer.Persistence;
using MySqlConnector;

namespace StorageMigration;

internal static class AccountMigration
{
    internal static string MappingSha256 => CanonicalRows.HashText(AccountSchemaDefinition.CreateAccounts + "\n" + AccountSchemaDefinition.CreateMetadata);
    internal static string Schema(Package package) => "r95_accounts_" + package.RunId;

    internal static void Import(string directory, Package package, string config, string receipt)
    {
        if (File.Exists(receipt) || Directory.Exists(receipt)) throw new IOException("New account receipt required");
        var table = package.Tables.Single(t => t.Name == "accounts");
        string[] names = ["account_id", "salt", "password_hash", "iterations", "disabled", "revision"];
        if (CanonicalRows.HashText(table.Sql.Replace("\r\n", "\n", StringComparison.Ordinal)) != AccountSchemaDefinition.SqliteAccountsSha256 ||
            package.UserVersion != AccountSchemaDefinition.BusinessVersion || !table.Columns.Select(c => c.Name).SequenceEqual(names) ||
            table.Columns.Any(c => c.Hidden != 0) || table.ForeignKeys.Length != 0 ||
            package.Objects.Any(o => o.Type == "trigger" && o.Table == "accounts"))
            throw new InvalidDataException("Account source mapping needs review");
        // PK的源BINARY/NULL语义必须明确，不能按账号名猜测目标排序规则。
        if (table.Indexes.Length != 1 || !table.Indexes[0].Unique || table.Indexes[0].Origin != "pk" ||
            table.Indexes[0].Columns.Count(c => c.Key) != 1 || table.Indexes[0].Columns.Single(c => c.Key).Collation != "BINARY")
            throw new InvalidDataException("Account source identity constraint differs");
        PackageFiles.ReadRows(directory, table, (_, cells) =>
        {
            if (cells[0].Kind is not (Kind.Text or Kind.Null) || cells[1].Kind != Kind.Blob || cells[2].Kind != Kind.Blob ||
                cells.Skip(3).Any(c => c.Kind != Kind.Integer))
                throw new InvalidDataException("Account source storage classes need mapping");
        });
        using var db = MariaStage.Open(config);
        using (var create = db.CreateCommand())
        {
            create.CommandText = "CREATE DATABASE " + MariaStage.Quote(Schema(package));
            create.ExecuteNonQuery(); // 已有目标拒绝；DDL失败不自动删除或重放。
        }
        db.ChangeDatabase(Schema(package));
        Execute(db, null, AccountSchemaDefinition.CreateMetadata);
        Execute(db, null, AccountSchemaDefinition.CreateAccounts);
        using (var metadata = db.CreateCommand())
        {
            metadata.CommandText = "INSERT INTO __r95_account_schema VALUES(1,@physical,@business,@scope,'copying',@source,@mapping)";
            metadata.Parameters.AddWithValue("@physical", AccountSchemaDefinition.PhysicalRevision);
            metadata.Parameters.AddWithValue("@business", package.UserVersion);
            metadata.Parameters.AddWithValue("@scope", AccountSchemaDefinition.Scope);
            metadata.Parameters.AddWithValue("@source", package.SourceSha256);
            metadata.Parameters.AddWithValue("@mapping", MappingSha256);
            metadata.ExecuteNonQuery();
        }
        using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
        {
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO accounts(__r95_rowid,account_id,salt,password_hash,iterations,disabled,revision) VALUES(@rowid,@id,@salt,@hash,@iterations,@disabled,@revision)";
            insert.Parameters.Add("@rowid", MySqlDbType.Int64);
            insert.Parameters.Add("@id", MySqlDbType.LongBlob);
            insert.Parameters.Add("@salt", MySqlDbType.LongBlob);
            insert.Parameters.Add("@hash", MySqlDbType.LongBlob);
            insert.Parameters.Add("@iterations", MySqlDbType.Int64);
            insert.Parameters.Add("@disabled", MySqlDbType.Int64);
            insert.Parameters.Add("@revision", MySqlDbType.Int64);
            PackageFiles.ReadRows(directory, table, (rowid, cells) =>
            {
                insert.Parameters[0].Value = rowid;
                insert.Parameters[1].Value = cells[0].Kind == Kind.Null ? DBNull.Value : cells[0].Bytes!;
                for (int i = 1; i < cells.Length; i++) insert.Parameters[i + 1].Value = cells[i].DatabaseValue;
                if (insert.ExecuteNonQuery() != 1) throw new InvalidDataException("Account insert count mismatch");
            });
            string hash = CanonicalRows.HashRows(table.Columns.Length, table.Rows, writer =>
            {
                using var query = db.CreateCommand(); query.Transaction = tx;
                query.CommandText = "SELECT __r95_rowid,account_id,salt,password_hash,iterations,disabled,revision FROM accounts ORDER BY __r95_rowid";
                using var r = query.ExecuteReader();
                long count = 0;
                while (r.Read())
                {
                    writer.Write(r.GetInt64(0));
                    CanonicalRows.WriteCell(writer, r.IsDBNull(1) ? new(Kind.Null) : new(Kind.Text, Bytes: (byte[])r[1]));
                    CanonicalRows.WriteCell(writer, new(Kind.Blob, Bytes: (byte[])r[2]));
                    CanonicalRows.WriteCell(writer, new(Kind.Blob, Bytes: (byte[])r[3]));
                    for (int i = 4; i <= 6; i++) CanonicalRows.WriteCell(writer, new(Kind.Integer, r.GetInt64(i)));
                    count++;
                }
                if (count != table.Rows) throw new InvalidDataException("Account readback count differs");
            });
            if (hash != table.DataSha256) throw new InvalidDataException("Account values/rowids differ");
            Execute(db, tx, "UPDATE __r95_account_schema SET phase='account_verified' WHERE id=1 AND phase='copying'");
            tx.Commit();
        }
        using var structure = db.CreateCommand(); structure.CommandText = "SHOW CREATE TABLE accounts";
        string actualDdl;
        using (var r = structure.ExecuteReader()) { r.Read(); actualDdl = r.GetString(1); }
        JsonFiles.Create(receipt, new { State = "account_verified", Schema = Schema(package), Scope = AccountSchemaDefinition.Scope,
            PhysicalRevision = AccountSchemaDefinition.PhysicalRevision, package.SourceSha256, MappingSha256,
            Rows = table.Rows, table.DataSha256, ActualDdl = actualDdl, AllGameRepositoriesCompatible = false });
        Program.Print(new { State = "account_verified", Rows = table.Rows, Scope = AccountSchemaDefinition.Scope });
    }

    static void Execute(MySqlConnection db, MySqlTransaction? tx, string sql)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
}
