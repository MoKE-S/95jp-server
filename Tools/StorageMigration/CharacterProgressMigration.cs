using System.Data;
using DfoServer.Persistence;
using MySqlConnector;

namespace StorageMigration;

internal static class CharacterProgressMigration
{
    static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes)[] Sources =
    [
        ("accounts", AccountSchemaDefinition.SqliteAccountsSha256, "account_id,salt,password_hash,iterations,disabled,revision", 0, 1),
        ("characters", CharacterDirectorySchema.SourceSha256, CharacterDirectorySchema.SourceColumns, 0, 3),
        ("character_completed_quests", "b313c0b72f76a7a14042209dc0533cd869e5f8f19a2cc005ea69f90a6c4677a1", "character_id,quest_id,daily_period,answer", 1, 1),
        ("account_completed_quests", "36c31473b66ce0b9f4b0b36b86ecae840c217666ba267f0e9351f4899577420e", "account,quest_id,character_id,acceptance_id,daily_period,answer", 3, 1),
        ("character_skills", "ab2ac8efef8fc37574e82efa8265fe141372df49c26f8bdc8e0fba0eb25775d7", "character_id,skill_id,level", 1, 1),
        ("character_active_main_quests", "8a80181bdb7914a7ea6bc89631df1969fbd9e0720251e4b07259431a430035a1", "character_id,slot,quest_id,condition_state,acceptance_id", 1, 2)
    ];
    static bool BinaryText(string column) => column is "account" or "account_id" or "name" or "recipient_account" or "first_account" or "second_account" or
        "sender_account" or "source_account" or "target_account" or "owner_account";
    internal static void Import(string directory, Package package, string config, string receipt, bool includeState = false, bool includeLearning = false, bool includeWallet = false, bool includeRead = false, bool includeWrite = false, bool includeGrowth = false, bool includeTransfer = false, bool includeGuild = false, bool includeAll = false)
    {
        if (File.Exists(receipt) || Directory.Exists(receipt)) throw new IOException("New progress receipt required");
        bool latest = includeAll && package.UserVersion == GameSchema219.BusinessVersion;
        if (package.UserVersion is not (214 or 215) && !latest) throw new InvalidDataException("Progress source business version differs");
        (string Name, string Sha, string Columns, int ForeignKeys, int Indexes)[] sources = package.UserVersion == 214 ? Sources : [.. Sources,
            (Strongway2019EventSchema.Table, CanonicalRows.HashText(Strongway2019EventSchema.Definition.Trim().TrimEnd(';').Replace("\r\n", "\n", StringComparison.Ordinal)),
             "account,spec_id,period,character_id,claimed_at,mail_id", 0, 1)];
        if (includeAll) includeGuild = true;
        if (includeGuild) includeTransfer = true;
        if (includeTransfer) includeGrowth = true;
        if (includeGrowth) includeWrite = true;
        if (includeWrite) includeRead = true;
        if (includeRead) includeWallet = true;
        if (includeWallet) includeLearning = true;
        if (includeLearning) includeState = true;
        if (includeState)
        {
            if (package.UserVersion != 215 && !latest) throw new InvalidDataException("Character state profile requires reviewed source 215 or a reviewed full game profile");
            sources = [.. sources, .. CharacterStateSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        }
        if (includeLearning) sources = [.. sources, .. CharacterLearningSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (includeWallet) sources = [.. sources, .. AccountWalletSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (includeRead) sources = [.. sources, .. CharacterReadSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (includeWrite) sources = [.. sources, .. CharacterWriteSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (includeGrowth) sources = [.. sources, .. CharacterGrowthSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (includeTransfer) sources = [.. sources, .. CharacterTransferSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (includeGuild) sources = [.. sources, .. GuildStorageSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (includeAll) sources = [.. sources, .. RemainingGameSchema.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
        if (latest)
        {
            sources = [.. sources, .. GameSchema219.Sources.Select(s => (s.Name, s.Sha, s.Columns, s.ForeignKeys, s.Indexes))];
            if (!package.Tables.Select(t => t.Name).ToHashSet(StringComparer.Ordinal)
                .SetEquals(sources.Select(s => s.Name).Append("sqlite_sequence")) ||
                package.Objects.Any(o => o.Sql is not null && (o.Type is "index" or "trigger") && GameSchema219.Sources.Any(s => s.Name == o.Table)))
                throw new InvalidDataException("Game 219 source inventory or auxiliary objects differ");
        }
        var auditMax = new Dictionary<string,long>(StringComparer.Ordinal) { ["account_material_audit"]=0, ["currency_audit_log"]=0 };
        var readAliases = includeRead ? CharacterReadSchema.Sources.Where(s => s.Alias.Length != 0).ToDictionary(s => s.Name, s => s.Alias, StringComparer.Ordinal) : new Dictionary<string,string>(StringComparer.Ordinal);
        if (includeWrite) foreach (var source in CharacterWriteSchema.Sources.Where(s => s.Alias.Length != 0)) readAliases.Add(source.Name, source.Alias);
        if (includeGrowth) foreach (var source in CharacterGrowthSchema.Sources.Where(s => s.Alias.Length != 0)) readAliases.Add(source.Name, source.Alias);
        if (includeTransfer) foreach (var source in CharacterTransferSchema.Sources.Where(s => s.Alias.Length != 0)) readAliases.Add(source.Name, source.Alias);
        if (includeGuild) foreach (var source in GuildStorageSchema.Sources.Where(s => s.Alias.Length != 0)) readAliases.Add(source.Name, source.Alias);
        if (includeAll) foreach (var source in RemainingGameSchema.Sources.Where(s => s.Alias.Length != 0)) readAliases.Add(source.Name, source.Alias);
        foreach (string table in readAliases.Keys) auditMax.Add(table, 0);
        var auditSequence = new Dictionary<string,long>(auditMax,StringComparer.Ordinal);
        var stateNames = CharacterStateSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        if (includeLearning) stateNames.UnionWith(["character_skill_point_sources", "character_tp_sources"]);
        string mapping = latest ? GameSchema219.MappingSha256 : includeAll ? RemainingGameSchema.MappingSha256 : includeGuild ? GuildStorageSchema.MappingSha256 : includeTransfer ? CharacterTransferSchema.MappingSha256 : includeGrowth ? CharacterGrowthSchema.MappingSha256 : includeWrite ? CharacterWriteSchema.MappingSha256 : includeRead ? CharacterReadSchema.MappingSha256 : includeWallet ? AccountWalletSchema.MappingSha256 : includeLearning ? CharacterLearningSchema.MappingSha256 : includeState ? CharacterStateSchema.MappingSha256 : CharacterProgressSchema.MappingFor(package.UserVersion);
        int physical = latest ? GameSchema219.PhysicalRevision : includeAll ? RemainingGameSchema.PhysicalRevision : includeGuild ? GuildStorageSchema.PhysicalRevision : includeTransfer ? CharacterTransferSchema.PhysicalRevision : includeGrowth ? CharacterGrowthSchema.PhysicalRevision : includeWrite ? CharacterWriteSchema.PhysicalRevision : includeRead ? CharacterReadSchema.PhysicalRevision : includeWallet ? AccountWalletSchema.PhysicalRevision : includeLearning ? CharacterLearningSchema.PhysicalRevision : includeState ? CharacterStateSchema.PhysicalRevision : CharacterProgressSchema.RevisionFor(package.UserVersion);
        string scope = includeAll ? RemainingGameSchema.Scope : includeGuild ? GuildStorageSchema.Scope : includeTransfer ? CharacterTransferSchema.Scope : includeGrowth ? CharacterGrowthSchema.Scope : includeWrite ? CharacterWriteSchema.Scope : includeRead ? CharacterReadSchema.Scope : includeWallet ? AccountWalletSchema.Scope : includeLearning ? CharacterLearningSchema.Scope : includeState ? CharacterStateSchema.Scope : CharacterProgressSchema.Scope;
        var readNames = CharacterReadSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        if (includeRead)
        {
            var objects = package.Objects.Where(o => readNames.Contains(o.Table) && o.Type is "index" or "trigger" && o.Sql is not null)
                .OrderBy(o => o.Type, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal);
            string identity = string.Join("\n", objects.Select(o => o.Type + "\0" + o.Name + "\0" + o.Sql!.Replace("\r\n", "\n", StringComparison.Ordinal)));
            if (CanonicalRows.HashText(identity) != CharacterReadSchema.SourceObjectsSha256)
                throw new InvalidDataException("Character read source indexes/triggers need review");
        }
        if (includeWrite)
        {
            var writeNames = CharacterWriteSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var objects = package.Objects.Where(o => writeNames.Contains(o.Table) && o.Type is "index" or "trigger" && o.Sql is not null)
                .OrderBy(o => o.Type, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal);
            string identity = string.Join("\n", objects.Select(o => o.Type + "\0" + o.Name + "\0" + o.Sql!.Replace("\r\n", "\n", StringComparison.Ordinal)));
            if (CanonicalRows.HashText(identity) != CharacterWriteSchema.SourceObjectsSha256)
                throw new InvalidDataException("Character write source indexes/triggers need review");
            readNames.UnionWith(writeNames);
        }
        var growthNames = CharacterGrowthSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var allNames = RemainingGameSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var guildNames = GuildStorageSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        if (includeGrowth)
        {
            var objects = package.Objects.Where(o => growthNames.Contains(o.Table) && o.Type is "index" or "trigger" && o.Sql is not null)
                .OrderBy(o => o.Type, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal);
            string identity = string.Join("\n", objects.Select(o => o.Type + "\0" + o.Name + "\0" + o.Sql!.Replace("\r\n", "\n", StringComparison.Ordinal)));
            if (CanonicalRows.HashText(identity) != CharacterGrowthSchema.SourceObjectsSha256)
                throw new InvalidDataException("Growth source indexes/triggers need review");
            readNames.UnionWith(growthNames);
        }
        if (includeTransfer)
        {
            var names = CharacterTransferSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var objects = package.Objects.Where(o => names.Contains(o.Table) && o.Type is "index" or "trigger" && o.Sql is not null)
                .OrderBy(o => o.Type, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal);
            string identity = string.Join("\n", objects.Select(o => o.Type + "\0" + o.Name + "\0" + o.Sql!.Replace("\r\n", "\n", StringComparison.Ordinal)));
            if (CanonicalRows.HashText(identity) != CharacterTransferSchema.SourceObjectsSha256) throw new InvalidDataException("Transfer source indexes/triggers need review");
            readNames.UnionWith(names);
        }
        if (includeGuild)
        {
            var names = GuildStorageSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var objects = package.Objects.Where(o => names.Contains(o.Table) && o.Type is "index" or "trigger" && o.Sql is not null)
                .OrderBy(o => o.Type, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal);
            string identity = string.Join("\n", objects.Select(o => o.Type + "\0" + o.Name + "\0" + o.Sql!.Replace("\r\n", "\n", StringComparison.Ordinal)));
            if (CanonicalRows.HashText(identity) != GuildStorageSchema.SourceObjectsSha256) throw new InvalidDataException("Guild source indexes/triggers need review");
            readNames.UnionWith(names);
        }
        if (includeAll)
        {
            var names = RemainingGameSchema.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var objects = package.Objects.Where(o => names.Contains(o.Table) && o.Type is "index" or "trigger" && o.Sql is not null)
                .OrderBy(o => o.Type, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal);
            string identity = string.Join("\n", objects.Select(o => o.Type + "\0" + o.Name + "\0" + o.Sql!.Replace("\r\n", "\n", StringComparison.Ordinal)));
            if (CanonicalRows.HashText(identity) != RemainingGameSchema.SourceObjectsSha256) throw new InvalidDataException("Remaining game source indexes/triggers need review");
            readNames.UnionWith(names);
        }
        var tables = sources.Select(source => package.Tables.Single(t => t.Name == source.Name)).ToArray();
        long maxId = 0, sequence = 0;
        for (int n = 0; n < tables.Length; n++)
        {
            var table = tables[n]; var expected = sources[n];
            if (CanonicalRows.HashText(table.Sql.Replace("\r\n", "\n", StringComparison.Ordinal).Replace(" IF NOT EXISTS", "", StringComparison.Ordinal)) != expected.Sha ||
                !table.Columns.Select(c => c.Name).SequenceEqual(expected.Columns.Split(',')) ||
                table.Columns.Any(c => c.Hidden != 0 && !(includeRead && readNames.Contains(table.Name) && c.Hidden == 3 && c.Name is "owner_character_id" or "account")) ||
                table.ForeignKeys.Length != expected.ForeignKeys || table.Indexes.Length != expected.Indexes ||
                !(includeRead && readNames.Contains(table.Name)) && (table.Indexes.Any(i => !i.Unique) || package.Objects.Any(o => o.Type == "trigger" && o.Table == table.Name)))
                throw new InvalidDataException("Progress source mapping needs review: " + table.Name);
            PackageFiles.ReadRows(directory, table, (rowid, cells) =>
            {
                for (int c = 0; c < cells.Length; c++)
                {
                    var column = table.Columns[c]; var cell = cells[c];
                    Kind kind = column.Declaration switch { "TEXT" => Kind.Text, "INTEGER" => Kind.Integer, "BLOB" => Kind.Blob, _ => throw new InvalidDataException("Progress source declaration differs") };
                    if (cell.Kind != kind && !(cell.Kind == Kind.Null && !column.NotNull)) throw new InvalidDataException("Progress source storage class differs");
                    if (latest && table.Name == GameSchema219.ActiveQuests && column.Name == "acceptance_id" &&
                        cell.Bytes?.Length != 32)
                        throw new InvalidDataException("Active quest acceptance must be exactly 32 bytes; source retained");
                    if (column.Name is "source_account" or "target_account" or "owner_account" or "sender_account" or "account" or "account_id" or "recipient_account" or "first_account" or "second_account" && cell.Kind == Kind.Text && cell.Bytes!.Length > CharacterProgressSchema.MaxAccountBytes)
                        throw new InvalidDataException("Progress source account exceeds reviewed 192-byte key; source retained");
                    // 两个BIGINT历史索引前缀占16字节，其余3056字节容纳764个utf8mb4字符。
                    if (includeRead && column.Name == "marriage_id" && cell.Kind == Kind.Text && Cell.Utf8.GetString(cell.Bytes!).Length > 764)
                        throw new InvalidDataException("Marriage key exceeds reviewed index capacity; source retained");
                    if (includeGrowth && growthNames.Contains(table.Name) && column.Name is "event_id" or "instance_id" or "operation_id" or "acceptance_id" or "source_acceptance_id" or "trigger_acceptance_id" or "clear_acceptance_id" or "growth_event_id" or "scene_operation_id" or "run_id" &&
                        cell.Kind == Kind.Text && Cell.Utf8.GetString(cell.Bytes!).EnumerateRunes().Count() > 256)
                        throw new InvalidDataException("Growth identity key exceeds reviewed index capacity; source retained");
                    if (includeGuild && guildNames.Contains(table.Name) && column.Name is "request_id" or "craft_id" && cell.Kind == Kind.Text && Cell.Utf8.GetString(cell.Bytes!).EnumerateRunes().Count() > 64)
                        throw new InvalidDataException("Guild receipt identity exceeds reviewed 64-codepoint key; source retained");
                    if (includeAll && allNames.Contains(table.Name) && column.Name is "request_id" or "craft_id" or "team_id" or "match_id" or "receipt" or "clearance_receipt" or "order_id" or "battle_id" && cell.Kind == Kind.Text && Cell.Utf8.GetString(cell.Bytes!).EnumerateRunes().Count() > 64)
                        throw new InvalidDataException("Game snapshot identity exceeds reviewed 64-codepoint key; source retained");
                    int capacity = column.Name == "season_key" ? 512 : column.Name is "campaign" or "period" or "realm" or "promotion_group" ? 128 : 0;
                    if (includeWrite && capacity != 0 && cell.Kind == Kind.Text && Cell.Utf8.GetString(cell.Bytes!).EnumerateRunes().Count() > capacity)
                        throw new InvalidDataException("Write profile text key exceeds reviewed index capacity; source retained");
                }
                if (includeWallet && auditMax.ContainsKey(table.Name))
                {
                    int ordinal = readAliases.TryGetValue(table.Name, out string? readAlias) ? Array.FindIndex(table.Columns, c => c.Name == readAlias) : 0;
                    if (cells[ordinal].Kind != Kind.Integer || cells[ordinal].Integer != rowid) throw new InvalidDataException("Audit rowid alias differs");
                    auditMax[table.Name] = Math.Max(auditMax[table.Name],rowid);
                }
                if (table.Name == "characters")
                {
                    if (rowid is < 1 or > 65535 || cells[0].Integer != rowid) throw new InvalidDataException("Progress character identity differs");
                    maxId = Math.Max(maxId, rowid);
                }
            });
        }
        var activeIndex = package.Objects.Single(o => o.Name == "character_active_quest_acceptance");
        // 显式部分索引不能被同名普通索引冒充；源SQL的CR/LF历史形式单独规范化。
        string indexSql = (activeIndex.Sql ?? "").Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        string normalized = string.Join(" ", indexSql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized != "CREATE UNIQUE INDEX character_active_quest_acceptance ON character_active_main_quests(character_id,acceptance_id) WHERE acceptance_id<>'00000000000000000000000000000000'" ||
            !tables[5].Indexes.Single(i => i.Name == "character_active_quest_acceptance").Partial)
            throw new InvalidDataException("Progress source acceptance partial index differs");
        PackageFiles.ReadRows(directory, package.Tables.Single(t => t.Name == "sqlite_sequence"), (_, cells) =>
        {
            if (includeWallet && cells[0].Kind == Kind.Text && auditSequence.ContainsKey(Cell.Utf8.GetString(cells[0].Bytes!)))
            {
                if (cells[1].Kind != Kind.Integer || cells[1].Integer < 0) throw new InvalidDataException("Audit source sequence differs");
                string name = Cell.Utf8.GetString(cells[0].Bytes!); auditSequence[name] = Math.Max(auditSequence[name], cells[1].Integer);
            }
            if (cells[0].Kind == Kind.Text && Cell.Utf8.GetString(cells[0].Bytes!) == "characters")
            {
                if (cells[1].Kind != Kind.Integer || cells[1].Integer < 0) throw new InvalidDataException("Progress source sequence differs");
                sequence = Math.Max(sequence, cells[1].Integer);
            }
        });
        using var db = MariaStage.Open(config); string schema = "r95_progress_" + package.RunId;
        Execute(db, null, "CREATE DATABASE " + MariaStage.Quote(schema)); db.ChangeDatabase(schema);
        Execute(db, null, AccountSchemaDefinition.CreateMetadata);
        foreach (string ddl in latest ? GameSchema219.Tables : includeAll ? RemainingGameSchema.Tables : includeGuild ? GuildStorageSchema.Tables : includeTransfer ? CharacterTransferSchema.Tables : includeGrowth ? CharacterGrowthSchema.Tables : includeWrite ? CharacterWriteSchema.Tables : includeRead ? CharacterReadSchema.Tables : includeWallet ? AccountWalletSchema.Tables : includeLearning ? CharacterLearningSchema.Tables : includeState ? CharacterStateSchema.Tables : CharacterProgressSchema.TablesFor(package.UserVersion))
        {
            try { Execute(db, null, ddl); }
            catch (MySqlException error) { throw new InvalidDataException("Reviewed schema entry failed, provider " + error.Number + ": " + ddl.Split('(')[0].Trim(), error); }
        }
        using (var meta = db.CreateCommand())
        {
            meta.CommandText = "INSERT INTO __r95_account_schema VALUES(1,@physical,@business,@scope,'copying',@source,@mapping)";
            meta.Parameters.AddWithValue("@physical", physical); meta.Parameters.AddWithValue("@business", package.UserVersion);
            meta.Parameters.AddWithValue("@scope", scope); meta.Parameters.AddWithValue("@source", package.SourceSha256);
            meta.Parameters.AddWithValue("@mapping", mapping); meta.ExecuteNonQuery();
        }
        var results = new List<TableResult>();
        using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
        {
            foreach (var table in tables)
            {
                bool auditAlias = includeWallet && auditMax.ContainsKey(table.Name);
                bool alias = auditAlias || table.Name is "characters" or GameSchema219.DazzlementProgress || includeState && stateNames.Contains(table.Name);
                string rowidColumn = readAliases.GetValueOrDefault(table.Name) ?? (auditAlias ? "audit_id" : table.Name == "characters" ? "id" : alias ? "character_id" : "__r95_rowid");
                using var insert = db.CreateCommand(); insert.Transaction = tx;
                string[] columns = table.Columns.Select(c => c.Name).ToArray();
                int[] writable = Enumerable.Range(0, columns.Length).Where(i => table.Columns[i].Hidden == 0).ToArray();
                insert.CommandText = "INSERT INTO " + MariaStage.Quote(table.Name) + "(" + (alias ? "" : "__r95_rowid,") +
                    string.Join(",", writable.Select(i => MariaStage.Quote(columns[i]))) + ") VALUES(" + (alias ? "" : "@rowid,") +
                    string.Join(",", writable.Select(i => "@p" + i)) + ")";
                if (!alias) insert.Parameters.Add("@rowid", MySqlDbType.Int64);
                foreach (int i in writable)
                    insert.Parameters.Add("@p" + i, table.Columns[i].Declaration == "INTEGER" ? MySqlDbType.Int64 :
                        table.Columns[i].Declaration == "BLOB" || BinaryText(columns[i]) ? MySqlDbType.LongBlob : MySqlDbType.LongText);
                PackageFiles.ReadRows(directory, table, (rowid, cells) =>
                {
                    if (!alias) insert.Parameters["@rowid"].Value = rowid;
                    foreach (int i in writable) insert.Parameters["@p" + i].Value = cells[i].Kind == Kind.Text && BinaryText(columns[i]) ? cells[i].Bytes! : cells[i].DatabaseValue;
                    if (insert.ExecuteNonQuery() != 1) throw new InvalidDataException("Progress insert count differs");
                });
                string hash = CanonicalRows.HashRows(columns.Length, table.Rows, writer =>
                {
                    using var query = db.CreateCommand(); query.Transaction = tx;
                    query.CommandText = "SELECT " + (alias ? "" : "__r95_rowid,") + string.Join(",", columns.Select(MariaStage.Quote)) +
                        " FROM " + MariaStage.Quote(table.Name) + " ORDER BY " + rowidColumn;
                    using var row = query.ExecuteReader(); long count = 0;
                    while (row.Read())
                    {
                        writer.Write(row.GetInt64(alias ? Array.IndexOf(columns, rowidColumn) : 0));
                        for (int i = 0; i < columns.Length; i++)
                        {
                            int ordinal = alias ? i : i + 1;
                            Cell cell = row.IsDBNull(ordinal) ? new(Kind.Null) : table.Columns[i].Declaration switch
                            {
                                "INTEGER" => new(Kind.Integer, row.GetInt64(ordinal)),
                                "BLOB" => new(Kind.Blob, Bytes: (byte[])row[ordinal]),
                                _ => new(Kind.Text, Bytes: BinaryText(columns[i]) ? (byte[])row[ordinal] : Cell.Utf8.GetBytes(row.GetString(ordinal)))
                            };
                            CanonicalRows.WriteCell(writer, cell);
                        }
                        count++;
                    }
                    if (count != table.Rows) throw new InvalidDataException("Progress row count differs");
                });
                if (hash != table.DataSha256) throw new InvalidDataException("Progress values/rowids differ: " + table.Name);
                results.Add(new(table.Name, table.Rows, hash, 0));
            }
            tx.Commit();
        }
        Execute(db, null, CharacterDirectorySchema.InsertGuard); Execute(db, null, CharacterDirectorySchema.UpdateGuard);
        if (includeRead) foreach (string trigger in CharacterReadSchema.Triggers) Execute(db, null, trigger);
        if (includeWrite) foreach (string trigger in CharacterWriteSchema.Triggers) Execute(db, null, trigger);
        if (includeGrowth) foreach (string trigger in CharacterGrowthSchema.Triggers) Execute(db, null, trigger);
        if (includeTransfer) foreach (string trigger in CharacterTransferSchema.Triggers) Execute(db, null, trigger);
        if (includeGuild) foreach (string trigger in GuildStorageSchema.Triggers) Execute(db, null, trigger);
        if (includeAll) foreach (string trigger in RemainingGameSchema.Triggers) Execute(db, null, trigger);
        long next = checked(Math.Max(sequence, maxId) + 1);
        Execute(db, null, "ALTER TABLE characters AUTO_INCREMENT=" + next.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var high = db.CreateCommand(); high.CommandText = "SELECT AUTO_INCREMENT FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='characters'";
        if (Convert.ToInt64(high.ExecuteScalar()) != next) throw new InvalidDataException("Progress sequence differs");
        var auditNext = new Dictionary<string,long>();
        if (includeWallet)
            foreach (string table in auditMax.Keys)
            {
                long value = checked(Math.Max(auditMax[table],auditSequence[table])+1);
                Execute(db,null,"ALTER TABLE "+MariaStage.Quote(table)+" AUTO_INCREMENT="+value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var verify = db.CreateCommand();
                verify.CommandText = "SELECT AUTO_INCREMENT FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table";
                verify.Parameters.AddWithValue("@table",table);
                if (Convert.ToInt64(verify.ExecuteScalar()) != value) throw new InvalidDataException("Audit high water differs");
                auditNext.Add(table,value);
            }
        if (includeAll)
        {
            Execute(db, null, AccountSchemaDefinition.CreateRuntimeFence);
            Execute(db, null, "INSERT INTO __r95_runtime_writer(id) VALUES(1)");
        }
        Execute(db, null, "UPDATE __r95_account_schema SET phase='progress_verified' WHERE id=1 AND phase='copying'");
        JsonFiles.Create(receipt, new { State = "progress_verified", Schema = schema, Scope = scope, PhysicalRevision = physical, BusinessVersion = package.UserVersion,
            package.SourceSha256, MappingSha256 = mapping, Tables = results, SourceSequence = sequence, NextId = next,
            AuditNextIds = auditNext, MaxAccountBytes = CharacterProgressSchema.MaxAccountBytes, FullGameCompatible = false });
        Program.Print(new { State = "progress_verified", Tables = results.Count, Rows = results.Sum(t => t.Rows), Scope = scope });
    }
    static void Execute(MySqlConnection db, MySqlTransaction? tx, string sql)
    { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; command.ExecuteNonQuery(); }
}
