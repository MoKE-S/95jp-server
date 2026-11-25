using DfoServer.Persistence;
using MySqlConnector;

namespace StorageMigration;

internal static class MariaGameUpgrade
{
    internal static void Run(string config)
    {
        var settings = JsonFiles.Read<ConnectionFile>(config);
        string schema = new MySqlConnectionStringBuilder(settings.ConnectionString).Database;
        if (string.IsNullOrWhiteSpace(schema)) throw new InvalidDataException("Explicit MariaDB game schema required");
        using var db = MariaStage.Open(config);
        db.ChangeDatabase(schema);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT GET_LOCK(@name,0)";
        command.Parameters.AddWithValue("@name", AccountSchemaDefinition.RuntimeWriterLockName(schema));
        if (Convert.ToInt32(command.ExecuteScalar()) != 1)
            throw new InvalidDataException("MariaDB runtime writer is active; stop it before upgrade");
        command.Parameters.Clear();

        // 旧实例的命名锁连接可能已断开，但其在途事务仍持有共享行锁。
        using (var transaction = db.BeginTransaction())
        using (var fence = db.CreateCommand())
        {
            fence.Transaction = transaction;
            fence.CommandText = "SELECT id FROM __r95_runtime_writer WHERE id=1 FOR UPDATE NOWAIT";
            if (Convert.ToInt32(fence.ExecuteScalar()) != 1)
                throw new InvalidDataException("MariaDB runtime writer fence row is missing");
            transaction.Commit();
        }

        int physical;
        string mapping;
        command.CommandText = "SELECT physical_revision,business_version,scope,phase,mapping_sha256 FROM __r95_account_schema WHERE id=1";
        using (var row = command.ExecuteReader())
        {
            if (!row.Read() || row.GetInt32(1) != GameSchema219.BusinessVersion ||
                row.GetString(2) != RemainingGameSchema.Scope || row.GetString(3) != "progress_verified")
                throw new InvalidDataException("Verified MariaDB 219 game schema required");
            physical = row.GetInt32(0);
            mapping = row.GetString(4);
        }
        bool old = physical == GameSchema219.PreviousPhysicalRevision && mapping == GameSchema219.PreviousMappingSha256;
        bool upgrade = physical == GameSchema219.LegacyPhysicalRevision && mapping == GameSchema219.LegacyMappingSha256;
        if (!old && !upgrade && (physical != GameSchema219.PhysicalRevision || mapping != GameSchema219.MappingSha256))
            throw new InvalidDataException("Unrecognized MariaDB game mapping");

        if (upgrade)
        {
            command.CommandText = $"SELECT EXISTS(SELECT 1 FROM {GameSchema219.ActiveQuests} WHERE NOT ({GameSchema219.AcceptanceLength}))";
            if (Convert.ToInt32(command.ExecuteScalar()) != 0)
                throw new InvalidDataException("Active quest acceptance must be exactly 32 bytes; schema left untouched");
            // 单条原子 DDL。若完成 DDL 后连接中断，旧标记仍可再次执行同一 ALTER。
            command.CommandText = "SET SESSION lock_wait_timeout=10";
            command.ExecuteNonQuery();
            command.CommandTimeout = 0;
            command.CommandText = $"ALTER TABLE {GameSchema219.ActiveQuests} " +
                $"DROP INDEX {GameSchema219.AcceptanceIndex}, DROP COLUMN __r95_acceptance, " +
                $"DROP CONSTRAINT IF EXISTS {GameSchema219.AcceptanceLengthConstraint}, " +
                $"ADD COLUMN {GameSchema219.AcceptanceKey}, ADD {GameSchema219.AcceptanceUnique}, ADD {GameSchema219.AcceptanceCheck}";
            command.ExecuteNonQuery();
            command.CommandTimeout = 30;
        }

        command.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM information_schema.COLUMNS
                WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='character_active_main_quests'
                  AND COLUMN_NAME='__r95_acceptance' AND COLUMN_TYPE='varbinary(32)' AND EXTRA='STORED GENERATED'),
              (SELECT COUNT(*) FROM information_schema.STATISTICS
                WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='character_active_main_quests'
                  AND INDEX_NAME='character_active_quest_acceptance' AND NON_UNIQUE=0 AND INDEX_TYPE='BTREE' AND SUB_PART IS NULL
                  AND ((SEQ_IN_INDEX=1 AND COLUMN_NAME='character_id') OR (SEQ_IN_INDEX=2 AND COLUMN_NAME='__r95_acceptance'))),
              (SELECT COUNT(*) FROM information_schema.CHECK_CONSTRAINTS
                WHERE CONSTRAINT_SCHEMA=DATABASE() AND TABLE_NAME='character_active_main_quests'
                  AND CONSTRAINT_NAME='ck_r95_active_quest_acceptance_length'
                  AND REPLACE(REPLACE(LOWER(CHECK_CLAUSE),' ',''),CHAR(96),'')='octet_length(acceptance_id)=32')
            """;
        using (var row = command.ExecuteReader())
            if (!row.Read() || row.GetInt32(0) != 1 || row.GetInt32(1) != 2 || row.GetInt32(2) != 1)
                throw new InvalidDataException("Active quest acceptance index or length constraint differs from the 219 mapping");

        command.CommandText = MailRewardSchema.MariaDdl;
        command.ExecuteNonQuery();
        MailRewardSchema.ValidateMaria(db);
        if (upgrade || old)
        {
            command.CommandText = """
                UPDATE __r95_account_schema SET physical_revision=@current,mapping_sha256=@mapping
                WHERE id=1 AND physical_revision=@legacy AND mapping_sha256=@previous
                  AND business_version=219 AND scope=@scope AND phase='progress_verified'
                """;
            command.Parameters.AddWithValue("@current", GameSchema219.PhysicalRevision);
            command.Parameters.AddWithValue("@mapping", GameSchema219.MappingSha256);
            command.Parameters.AddWithValue("@legacy", physical);
            command.Parameters.AddWithValue("@previous", mapping);
            command.Parameters.AddWithValue("@scope", RemainingGameSchema.Scope);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidDataException("MariaDB game metadata changed during upgrade");
        }
        Program.Print(new { State = "game_schema_verified", Schema = schema, BusinessVersion = GameSchema219.BusinessVersion,
            GameSchema219.PhysicalRevision, GameSchema219.MappingSha256, Upgraded = upgrade || old });
    }
}
