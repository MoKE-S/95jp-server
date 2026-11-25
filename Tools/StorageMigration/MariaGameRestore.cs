using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DfoServer.Persistence;
using MySqlConnector;

namespace StorageMigration;

internal static class MariaGameRestore
{
    internal static void Run(string template, string expectedManifestSha, string config, string output)
    {
        string manifest=Path.Combine(Path.GetFullPath(template),"manifest.json");
        string target=Path.GetFullPath(output);
        if (File.Exists(target)||Directory.Exists(target)) throw new IOException("New restore directory required");
        using var held=new FileStream(manifest,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (Convert.ToHexStringLower(SHA256.HashData(held))!=expectedManifestSha) throw new InvalidDataException("Template manifest SHA mismatch");
        var package=PackageFiles.Load(template);
        bool latest = package.UserVersion == GameSchema219.BusinessVersion;
        if ((!latest && package.UserVersion!=215) || package.Tables.Length!=(latest ? GameSchema219.BusinessTableCount+1 : 265) ||
            !package.Tables.Any(t=>t.Name=="sqlite_sequence"))
            throw new InvalidDataException("Original SQLite 215 or 219 import package required");
        string mapping = latest ? GameSchema219.MappingSha256 : RemainingGameSchema.MappingSha256;
        var settings=JsonFiles.Read<ConnectionFile>(config);
        string schema=new MySqlConnectionStringBuilder(settings.ConnectionString).Database;
        if (!Regex.IsMatch(schema,@"^r95_progress_[a-f0-9]{32}$",RegexOptions.CultureInvariant) ||
            schema!="r95_progress_"+package.RunId)
            throw new InvalidDataException("Isolated schema and original import RunId must match");
        using var db=MariaStage.Open(config);db.ChangeDatabase(schema);
        // 与 Serve 使用同一 schema 命名锁；关闭此连接释放。调用方仍须停止绕过此锁的外部工具。
        string writerName=AccountSchemaDefinition.RuntimeWriterLockName(schema);
        using(var guard=Command(db,null,"SELECT GET_LOCK(@lock,0)"))
        {
            guard.Parameters.AddWithValue("@lock",writerName);
            if(Convert.ToInt32(guard.ExecuteScalar())!=1)throw new InvalidDataException("MariaDB runtime writer is active; stop it before restore");
        }
        using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead,isReadOnly:true);
        using(var meta=Command(db,tx,"SELECT physical_revision,business_version,scope,phase,source_sha256,mapping_sha256 FROM __r95_account_schema WHERE id=1"))
        using(var row=meta.ExecuteReader())
        {
            if(!row.Read() || row.GetInt32(1)!=package.UserVersion ||
                row.GetString(2)!=RemainingGameSchema.Scope || row.GetString(3)!="progress_verified" ||
                row.GetString(4)!=package.SourceSha256)
                throw new InvalidDataException("MariaDB source identity or mapping does not match the original import");
            int physical = row.GetInt32(0);
            if (latest && physical == GameSchema219.LegacyPhysicalRevision)
                mapping = GameSchema219.LegacyMappingSha256;
            else if (latest && physical == GameSchema219.PreviousPhysicalRevision)
                mapping = GameSchema219.PreviousMappingSha256;
            else if (physical != (latest ? GameSchema219.PhysicalRevision : RemainingGameSchema.PhysicalRevision))
                throw new InvalidDataException("MariaDB physical revision is not supported for restore");
            if (row.GetString(5) != mapping)
                throw new InvalidDataException("MariaDB source identity or mapping does not match the original import");
        }
        var tables=ReadTableHeaders(db,tx,schema);
        if (tables.ContainsKey(MailRewardSchema.Table))
        {
            using var rewards = Command(db, tx, "SELECT COUNT(*) FROM __r95_mail_rewards");
            if (Convert.ToInt64(rewards.ExecuteScalar()) != 0)
                throw new InvalidDataException("Mail reward receipts require MariaDB preservation; cannot reverse into legacy SQLite");
            tables.Remove(MailRewardSchema.Table);
        }
        var business=package.Tables.Where(t=>t.Name!="sqlite_sequence").ToArray();
        if(!tables.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(business.Select(t=>t.Name).Concat(["__r95_account_schema","__r95_runtime_writer"])))
            throw new InvalidDataException("Source table inventory differs from the reviewed profile");
        var sequence=package.Tables.Single(t=>t.Name=="sqlite_sequence");
        var high=new Dictionary<string,(long RowId,long Value)>(StringComparer.Ordinal);
        PackageFiles.ReadRows(template,sequence,(row,cells)=>
        {
            if(cells[0].Kind!=Kind.Text || cells[1].Kind!=Kind.Integer || cells[1].Integer<0)
                throw new InvalidDataException("Invalid original SQLite sequence");
            high.Add(Cell.Utf8.GetString(cells[0].Bytes!),(row,cells[1].Integer));
        });
        long sequenceRow=high.Count==0?0:high.Values.Max(r=>r.RowId);
        Directory.CreateDirectory(target);
        JsonFiles.Create(Path.Combine(target,"intent.json"),new {State="isolated_reverse_in_progress",Schema=schema,TemplateManifestSha256=expectedManifestSha});
        string data=Path.Combine(target,"snapshot");Directory.CreateDirectory(data);
        var exported=new List<Table>();
        foreach(var table in business)
        {
            string rowId=tables[table.Name].HasTransportId?"__r95_rowid":table.Columns.Single(c=>c.PrimaryKey==1&&c.Declaration=="INTEGER").Name;
            using var count=Command(db,tx,"SELECT count(*) FROM "+Q(table.Name));
            long rows=Convert.ToInt64(count.ExecuteScalar());
            long maximum=0;
            exported.Add(WriteTable(data,table,rows,write=>
            {
                using var read=Command(db,tx,"SELECT "+Q(rowId)+","+string.Join(',',table.Columns.Select(c=>Q(c.Name)))+
                    " FROM "+Q(table.Name)+" ORDER BY "+Q(rowId));
                using var result=read.ExecuteReader();
                while(result.Read())
                {
                    long identity=result.GetInt64(0);maximum=Math.Max(maximum,identity);
                    write(identity,table.Columns.Select((column,i)=>ReadCell(result,i+1,column)).ToArray());
                }
            }));
            if(table.Sql.Contains("AUTOINCREMENT",StringComparison.OrdinalIgnoreCase))
            {
                if(tables[table.Name].HasTransportId || tables[table.Name].Next is not long next || next<=0)
                    throw new InvalidDataException("SQLite AUTOINCREMENT lacks a MariaDB identity mapping: "+table.Name);
                long value=Math.Max(maximum,next-1);
                if(high.TryGetValue(table.Name,out var old))high[table.Name]=(old.RowId,Math.Max(old.Value,value));
                else if(value>0)high.Add(table.Name,(checked(++sequenceRow),value));
            }
        }
        exported.Add(WriteTable(data,sequence,high.Count,write=>
        {
            foreach(var row in high.OrderBy(entry=>entry.Value.RowId))
                write(row.Value.RowId,[new(Kind.Text,Bytes:Cell.Utf8.GetBytes(row.Key)),new(Kind.Integer,row.Value.Value)]);
        }));
        tx.Commit();
        var snapshot=package with {RunId=Guid.NewGuid().ToString("N"),Tables=[..exported],
            SourceSha256=CanonicalRows.HashText(string.Join('\n',exported.Select(t=>t.Name+":"+t.DataSha256)))};
        JsonFiles.Create(Path.Combine(data,"manifest.json"),snapshot);
        var verified=PackageFiles.Load(data);
        string restored=Path.Combine(target,"sqlite");
        PackageFiles.Restore(data,verified,restored,(table,read)=>PackageFiles.ReadRows(data,table,read));
        string sqlite=Path.Combine(restored,"game.db");
        using(var reopened=SqliteSnapshot.Open(sqlite,readOnly:true))SqliteSnapshot.Check(reopened,null);
        JsonFiles.Create(Path.Combine(target,"reverse-receipt.json"),new {State="isolated_reverse_verified",Schema=schema,TemplateManifestSha256=expectedManifestSha,
            package.SchemaSha256,MappingSha256=mapping,SourceSnapshotSha256=verified.SourceSha256,
            SqliteSha256=CanonicalRows.HashFile(sqlite),Tables=business.Length,Rows=exported.Where(t=>t.Name!="sqlite_sequence").Sum(t=>t.Rows),
            SequenceHighWater=high.ToDictionary(x=>x.Key,x=>x.Value.Value), FormalCutover=false});
        Program.Print(new {State="isolated_reverse_verified",Tables=business.Length,Rows=exported.Where(t=>t.Name!="sqlite_sequence").Sum(t=>t.Rows)});
    }

    static Dictionary<string,(long? Next,bool HasTransportId)> ReadTableHeaders(MySqlConnection db,MySqlTransaction tx,string schema)
    {
        var transportIds=new HashSet<string>(StringComparer.Ordinal);
        using var cmd=Command(db,tx,"SELECT TABLE_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=@schema AND COLUMN_NAME='__r95_rowid'");
        cmd.Parameters.AddWithValue("@schema",schema);
        using(var columns=cmd.ExecuteReader())while(columns.Read())transportIds.Add(columns.GetString(0));
        cmd.CommandText="SELECT TABLE_NAME,AUTO_INCREMENT,TABLE_TYPE,ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=@schema";
        using var result=cmd.ExecuteReader();var tables=new Dictionary<string,(long?,bool)>(StringComparer.Ordinal);
        while(result.Read())
        {
            string name=result.GetString(0);
            if(result.GetString(2)!="BASE TABLE" || result.IsDBNull(3) || result.GetString(3)!="InnoDB")
                throw new InvalidDataException("Source contains an unreviewed table engine or view: "+name);
            tables.Add(name,(result.IsDBNull(1)?null:result.GetInt64(1),transportIds.Contains(name)));
        }
        return tables;
    }

    static Table WriteTable(string dir,Table table,long count,Action<Action<long,Cell[]>> rows)
    {
        string path=Path.Combine(dir,table.DataFile);
        var profiles=table.Columns.Select(c=>new ColumnProfile(c.Name,new(),0,null,null)).ToArray();
        long tally=0;long? previous=null;
        using(var writer=new BinaryWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)))
        {
            CanonicalRows.Header(writer,table.Columns.Length,count);
            rows((row,cells)=>
            {
                if(previous is long prior&&row<=prior)throw new InvalidDataException("MariaDB row identity differs: "+table.Name);
                previous=row;tally++;writer.Write(row);
                for(int i=0;i<cells.Length;i++)
                {
                    var cell=cells[i]; CanonicalRows.WriteCell(writer,cell);var profile=profiles[i];
                    string kind=cell.Kind.ToString();profile.StorageClasses[kind]=profile.StorageClasses.GetValueOrDefault(kind)+1;
                    profiles[i]=profile with {MaxBytes=Math.Max(profile.MaxBytes,cell.Bytes?.LongLength??0),
                        MinInteger=cell.Kind==Kind.Integer?Math.Min(profile.MinInteger??cell.Integer,cell.Integer):profile.MinInteger,
                        MaxInteger=cell.Kind==Kind.Integer?Math.Max(profile.MaxInteger??cell.Integer,cell.Integer):profile.MaxInteger};
                }
            });
        }
        if(tally!=count)throw new InvalidDataException("MariaDB row count differs: "+table.Name);
        return table with {Rows=count,DataSha256=CanonicalRows.HashFile(path),Profiles=profiles};
    }

    static Cell ReadCell(MySqlDataReader row,int i,Column column)
    {
        if(row.IsDBNull(i))return new(Kind.Null);
        return column.Declaration switch
        {
            "INTEGER"=>new(Kind.Integer,row.GetInt64(i)),
            "BLOB"=>new(Kind.Blob,Bytes:(byte[])row.GetValue(i)),
            _=>new(Kind.Text,Bytes:row.GetValue(i) is byte[] binary?binary:Cell.Utf8.GetBytes(row.GetString(i)))
        };
    }
    static string Q(string name)=>MariaStage.Quote(name);
    static MySqlCommand Command(MySqlConnection db,MySqlTransaction? tx,string text)
    {var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText=text;return cmd;}
}
