using System.Data;
using DfoServer.Persistence;
using MySqlConnector;

namespace StorageMigration;

internal static class CharacterDirectoryMigration
{
    internal static string MappingSha256 => CanonicalRows.HashText(string.Join("\n", CharacterDirectorySchema.CreateTable,
        CharacterDirectorySchema.InsertGuard, CharacterDirectorySchema.UpdateGuard, CharacterDirectorySchema.CreateMetadata));

    internal static void Import(string directory, Package package, string config, string receipt)
    {
        if (File.Exists(receipt) || Directory.Exists(receipt)) throw new IOException("New character directory receipt required");
        var table = package.Tables.Single(t => t.Name == "characters");
        if (package.UserVersion != CharacterDirectorySchema.BusinessVersion ||
            CanonicalRows.HashText(table.Sql.Replace("\r\n", "\n", StringComparison.Ordinal)) != CharacterDirectorySchema.SourceSha256 ||
            table.ForeignKeys.Length != 0 || !table.Columns.Select(c => c.Name).SequenceEqual(CharacterDirectorySchema.SourceColumns.Split(',')) ||
            table.Columns.Any(c => c.Hidden != 0 || c.Declaration != (c.Name is "account" or "name" or "devil_usage" or "npc_favor" or "daily_booster_usage" or
                "weapon_skin_state" or "avatar_preset_state" or "knight_shield_deck" ? "TEXT" : "INTEGER")) ||
            package.Objects.Any(o => o.Type == "trigger" && o.Table == "characters"))
            throw new InvalidDataException("Character directory source mapping needs review");
        string[] expectedKeys = ["id:BINARY,account:BINARY", "name:NOCASE", "account:BINARY,slot:BINARY"];
        if (table.Indexes.Length != 3 || table.Indexes.Any(i => !i.Unique || i.Partial || i.Columns.Any(c => c.Descending)) ||
            !table.Indexes.Select(i => string.Join(",", i.Columns.Where(c => c.Key).Select(c => c.Name + ":" + c.Collation))).Order().SequenceEqual(expectedKeys.Order()))
            throw new InvalidDataException("Character directory source identity keys differ");
        long maxId = 0, sequence = 0;
        PackageFiles.ReadRows(directory, package.Tables.Single(t => t.Name == "sqlite_sequence"), (_, cells) =>
        {
            if (cells[0].Kind == Kind.Text && Cell.Utf8.GetString(cells[0].Bytes!) == "characters")
            {
                if (cells[1].Kind != Kind.Integer || cells[1].Integer < 0) throw new InvalidDataException("Character sequence differs");
                sequence = cells[1].Integer;
            }
        });
        PackageFiles.ReadRows(directory, table, (rowid, cells) =>
        {
            for (int i = 0; i < cells.Length; i++)
            {
                bool text = i is 1 or 3 or >= 34 and <= 39;
                if (cells[i].Kind != (text ? Kind.Text : Kind.Integer) && !(i is >= 10 and <= 14 && cells[i].Kind == Kind.Null))
                    throw new InvalidDataException("Character source storage class needs mapping");
            }
            if (cells[0].Integer != rowid || rowid is < 1 or > 65535) throw new InvalidDataException("Character rowid identity differs");
            maxId = Math.Max(maxId, rowid);
        });
        long nextId = checked(Math.Max(sequence, maxId) + 1);
        using var db = MariaStage.Open(config);
        string schema = "r95_directory_" + package.RunId;
        Execute(db, null, "CREATE DATABASE " + MariaStage.Quote(schema));
        db.ChangeDatabase(schema);
        Execute(db, null, CharacterDirectorySchema.CreateMetadata);
        Execute(db, null, CharacterDirectorySchema.CreateTable);
        using (var metadata = db.CreateCommand())
        {
            metadata.CommandText = "INSERT INTO __r95_character_directory VALUES(1,@physical,@business,@scope,'copying',@source,@mapping,@sequence)";
            metadata.Parameters.AddWithValue("@physical", CharacterDirectorySchema.PhysicalRevision);
            metadata.Parameters.AddWithValue("@business", package.UserVersion);
            metadata.Parameters.AddWithValue("@scope", CharacterDirectorySchema.Scope);
            metadata.Parameters.AddWithValue("@source", package.SourceSha256);
            metadata.Parameters.AddWithValue("@mapping", MappingSha256);
            metadata.Parameters.AddWithValue("@sequence", sequence);
            metadata.ExecuteNonQuery();
        }
        // 导入不触发在线新增检查；数据完成后安装全部目标约束，再核回读与ready阶段。
        using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
        {
            using var insert = db.CreateCommand(); insert.Transaction = tx;
            insert.CommandText = "INSERT INTO characters(" + string.Join(",", table.Columns.Select(c => MariaStage.Quote(c.Name))) +
                ") VALUES(" + string.Join(",", table.Columns.Select((_, i) => "@p" + i)) + ")";
            for (int i = 0; i < table.Columns.Length; i++)
                insert.Parameters.Add("@p" + i, i is 1 or 3 ? MySqlDbType.LongBlob : i is >= 34 and <= 39 ? MySqlDbType.LongText : MySqlDbType.Int64);
            PackageFiles.ReadRows(directory, table, (_, cells) =>
            {
                for (int i = 0; i < cells.Length; i++) insert.Parameters[i].Value = i is 1 or 3 ? cells[i].Bytes! : cells[i].DatabaseValue;
                if (insert.ExecuteNonQuery() != 1) throw new InvalidDataException("Character insert count differs");
            });
            tx.Commit();
        }
        Execute(db, null, CharacterDirectorySchema.InsertGuard);
        Execute(db, null, CharacterDirectorySchema.UpdateGuard);
        // 不只看MAX(id)：删除过的历史ID也不得重新分配。
        Execute(db, null, "ALTER TABLE characters AUTO_INCREMENT=" + nextId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string hash;
        using (var tx = db.BeginTransaction(IsolationLevel.RepeatableRead))
        {
            hash = CanonicalRows.HashRows(table.Columns.Length, table.Rows, writer =>
            {
                using var query = db.CreateCommand(); query.Transaction = tx;
                query.CommandText = "SELECT " + string.Join(",", table.Columns.Select(c => MariaStage.Quote(c.Name))) + " FROM characters ORDER BY id";
                using var row = query.ExecuteReader(); long count = 0;
                while (row.Read())
                {
                    writer.Write(row.GetInt64(0));
                    for (int i = 0; i < table.Columns.Length; i++)
                    {
                        var cell = row.IsDBNull(i) ? new Cell(Kind.Null) : i is 1 or 3 ? new Cell(Kind.Text, Bytes: (byte[])row[i]) :
                            i is >= 34 and <= 39 ? new Cell(Kind.Text, Bytes: Cell.Utf8.GetBytes(row.GetString(i))) : new Cell(Kind.Integer, row.GetInt64(i));
                        CanonicalRows.WriteCell(writer, cell);
                    }
                    count++;
                }
                if (count != table.Rows) throw new InvalidDataException("Character readback count differs");
            });
            if (hash != table.DataSha256) throw new InvalidDataException("Character values/rowids differ");
            tx.Commit();
        }
        using var highWater = db.CreateCommand();
        highWater.CommandText = "SELECT AUTO_INCREMENT FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='characters'";
        if (Convert.ToInt64(highWater.ExecuteScalar()) != nextId) throw new InvalidDataException("Character historical high water differs");
        Execute(db, null, "UPDATE __r95_character_directory SET phase='directory_verified' WHERE id=1 AND phase='copying'");
        JsonFiles.Create(receipt, new { State = "directory_verified", Schema = schema, Scope = CharacterDirectorySchema.Scope,
            PhysicalRevision = CharacterDirectorySchema.PhysicalRevision, package.SourceSha256, MappingSha256,
            Rows = table.Rows, Columns = table.Columns.Length, DataSha256 = hash, SourceSequence = sequence, NextId = nextId,
            AllGameRepositoriesCompatible = false, FullCharacterCreationCompatible = false });
        Program.Print(new { State = "directory_verified", Rows = table.Rows, Columns = table.Columns.Length, Scope = CharacterDirectorySchema.Scope });
    }

    static void Execute(MySqlConnection db, MySqlTransaction? tx, string sql)
    {
        using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; command.ExecuteNonQuery();
    }
}
