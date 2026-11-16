using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class AccountWalletStorageTests
{
    internal static void Run(Func<DbConnection> open, AccountDatabase accounts, DbConnection? administrator)
    {
        string account="w"+Guid.NewGuid().ToString("N")[..7];
        new AuthenticationService(new AuthenticationRepository(accounts),100000).Create(account,"wallet-password");
        var owners=new AccountOwners();using var owner=owners.Acquire(account,()=>{});
        owner.Execute(()=>{Contract();return true;});
        using (var provider = open())
            if (provider is MySqlConnection) ConcurrentAccounts(open, accounts);

        void Contract()
        {
            ushort id;InventorySnapshot committed;
            using(var db=open())using(var write=accounts.BeginWrite(db,"WalletStorage.Initial"))
            {
                var wallet=CharacterRepository.ReadAccountWallet(db,account,write.Transaction);
                TestCheck.That(wallet.Same(AccountWallet.Empty),"missing wallet read does not create balance or infer material entitlement");
                id=CharacterRepository.InsertDirectory(db,write.Transaction,account,0,new(account+"A",new Location(1,0,0,0),null){Inventory=InventorySnapshot.Empty with{Gold=100}});
                var before=InventorySnapshot.Empty with{Gold=100,AccountWallet=wallet};
                var material=new AccountMaterialBalance(10,700,12,ImmutableSortedDictionary<ushort,int>.Empty.Add(id,5));
                var after=before with{ReviveCoins=2,WinPoints=3,GoldCarryLimit=400000,
                    AccountWallet=wallet.Set(CurrencyKind.Cera,100).Set(CurrencyKind.RentalPoint,20).Set(CurrencyKind.Mileage,30).SetMaterial(500001,material)};
                committed=CharacterRepository.WriteWallet(db,write.Transaction,owner,id,new(before,after,"r10.initial"),after);
                using var other=open();using var read=Read(other);
                TestCheck.That(CharacterRepository.ReadAccountWallet(other,account,read).Revision==0,"wallet participants do not commit their caller transaction");
                write.Transaction.Commit();
            }
            using(var db=open())using(var read=Read(db))
            {
                var actual=CharacterRepository.ReadAccountWallet(db,account,read);
                TestCheck.That(actual.Same(committed.AccountWallet)&&actual.Revision==1&&actual.Material(500001).EarnedBy(id,700)==5,"wallet, virtual balances and account raid quotas round-trip together");
                TestCheck.That(CharacterRepository.ReadAccountWallet(db,account+" ",read).Same(AccountWallet.Empty),"wallet account comparison remains binary and padding-sensitive");
                TestCheck.That(Count(db,read,"currency_audit_log",account,accounts)>=5&&Count(db,read,"account_material_audit",account,accounts)==1,"currency and material changes share durable audit evidence");
            }
            using(var db=open())
            {
                using(var write=accounts.BeginWrite(db,"WalletStorage.Zero"))
                {
                    var returned=CharacterRepository.WriteWallet(db,write.Transaction,owner,id,new(committed,committed,"r10.zero"),committed);
                    TestCheck.That(ReferenceEquals(returned,committed)&&Count(db,write.Transaction,"account_material_audit",account,accounts)==1,"legal no-op does not advance revision or append audit");
                    write.Transaction.Commit();
                }
                using(var write=accounts.BeginWrite(db,"WalletStorage.Stale"))
                {
                    var stale=committed with{AccountWallet=committed.AccountWallet with{Revision=0}};
                    bool rejected=false;try{CharacterRepository.WriteWallet(db,write.Transaction,owner,id,new(stale,stale with{AccountWallet=stale.AccountWallet.Set(CurrencyKind.Cera,101)},"r10.stale"),stale with{AccountWallet=stale.AccountWallet.Set(CurrencyKind.Cera,101)});}catch(InvalidOperationException){rejected=true;}
                    TestCheck.That(rejected,"old wallet revision rejects only the current transaction");write.Transaction.Rollback();
                }
                using(var write=accounts.BeginWrite(db,"WalletStorage.AuditFailure"))
                {
                    var after=committed with{ReviveCoins=7,AccountWallet=committed.AccountWallet.Set(CurrencyKind.Cera,9).SetMaterial(500001,new(1))};
                    Reject(()=>CharacterRepository.WriteWallet(db,write.Transaction,owner,id,new(committed,after,null!),after),1048,"late material audit failure follows wallet and material writes");
                    write.Transaction.Rollback();
                }
                using(var read=Read(db))
                    TestCheck.That(CharacterRepository.ReadAccountWallet(db,account,read).Same(committed.AccountWallet)&&Count(db,read,"account_material_audit",account,accounts)==1,"late failure restores revision, balances, quotas and audit rows");
            }

            // 隔离触发器屏障：若元数据更新仍删除/插入余额，真实引擎直接拒绝。
            using(var fallback=open())
            {
                var ddl=administrator??fallback;string prefix="wallet_probe_"+Guid.NewGuid().ToString("N")[..12];
                try
                {
                    foreach(string action in new[]{"INSERT","DELETE"})
                    {
                        string alias=action=="INSERT"?"NEW":"OLD",name=prefix+action.ToLowerInvariant();
                        string sql=ddl is SqliteConnection
                            ? "CREATE TRIGGER "+name+" BEFORE "+action+" ON account_currency_balances WHEN "+alias+".account='"+account+"' BEGIN SELECT RAISE(ABORT,'unexpected balance rewrite'); END"
                            : "CREATE TRIGGER "+name+" BEFORE "+action+" ON account_currency_balances FOR EACH ROW BEGIN IF "+alias+".account=0x"+Convert.ToHexString(Encoding.UTF8.GetBytes(account))+" THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='unexpected balance rewrite'; END IF; END";
                        Plain(ddl,sql);
                    }
                    using var db=open();using var write=accounts.BeginWrite(db,"WalletStorage.MetadataOnly");
                    var after=committed with{AccountWallet=committed.AccountWallet.SetSeriaLuck(1).SetContractExpiry(27,900)};
                    committed=CharacterRepository.WriteWallet(db,write.Transaction,owner,id,new(committed,after,"r10.metadata"),after);write.Transaction.Commit();
                    TestCheck.That(committed.AccountWallet.Revision==2&&committed.AccountWallet.Get(CurrencyKind.Cera)==100,"metadata-only CAS succeeds behind insert/delete balance barriers");
                    Console.WriteLine(JsonSerializer.Serialize(new{WalletMetadataOptimization="balance insert/delete blocked by real triggers; metadata CAS committed",Balances=committed.AccountWallet.Balances.Count,OldBalanceStatements=1+committed.AccountWallet.Balances.Count,NewBalanceStatements=0}));
                }
                finally{foreach(string action in new[]{"insert","delete"})Plain(ddl,"DROP TRIGGER IF EXISTS "+prefix+action);}
            }
            using(var db=open())using(var read=Read(db))ObservePlans(db,read,account,accounts);
            using(var db=open())using(var snapshot=Read(db))
            {
                long before=CharacterRepository.ReadAccountWallet(db,account,snapshot).Revision;
                using(var writer=open())using(var write=accounts.BeginWrite(writer,"WalletStorage.Recover"))
                {
                    var after=committed with{AccountWallet=committed.AccountWallet.Set(CurrencyKind.Cera,101).SetMaterial(500001,AccountMaterialBalance.Empty)};
                    committed=CharacterRepository.WriteWallet(writer,write.Transaction,owner,id,new(committed,after,"r10.recover"),after);write.Transaction.Commit();
                }
                TestCheck.That(CharacterRepository.ReadAccountWallet(db,account,snapshot).Revision==before,"wallet multi-query read keeps one snapshot across concurrent commit");
            }
            using(var db=open())using(var read=Read(db))
            {
                var actual=CharacterRepository.ReadAccountWallet(db,account,read);
                TestCheck.That(actual.Same(committed.AccountWallet)&&actual.Revision==3&&actual.Get(CurrencyKind.Cera)==101&&!actual.Materials.ContainsKey(500001),"fresh normal input recovers, material deletion audits and committed state reopens");
                using var c=db.CreateCommand();c.Transaction=read;
                c.CommandText="SELECT generation,character_id,action_name FROM account_material_audit WHERE account=@account ORDER BY audit_id DESC LIMIT 1";AccountDatabase.Bind(c,"@account",accounts.AccountValue(account));
                using var rows=c.ExecuteReader();rows.Read();TestCheck.That(rows.GetInt64(0)==owner.Generation&&rows.GetInt32(1)==id&&rows.GetString(2)=="r10.recover","asset audit retains exact owner generation, actor and action");
            }
        }
    }
    static void ConcurrentAccounts(Func<DbConnection> open, AccountDatabase accounts)
    {
        string prefix="parallel"+Guid.NewGuid().ToString("N")[..7];
        string names="P"+Guid.NewGuid().ToString("N")[..7];
        var service=new AuthenticationService(new AuthenticationRepository(accounts),100000);
        service.Create(prefix+"a","parallel-password");service.Create(prefix+"b","parallel-password");
        var owners=new AccountOwners();using var first=owners.Acquire(prefix+"a",()=>{});using var second=owners.Acquire(prefix+"b",()=>{});
        using var aWritten=new ManualResetEventSlim();using var bFinished=new ManualResetEventSlim();
        bool bCommittedWhileAOpen=false;
        void Write(AccountOwners.Lease lease,DbConnection db,DbTransaction tx,string name)
        {
            ushort id=CharacterRepository.InsertDirectory(db,tx,lease.Account,0,new(name,new Location(1,0,0,0),null));
            var before=InventorySnapshot.Empty with{AccountWallet=CharacterRepository.ReadAccountWallet(db,lease.Account,tx)};
            var after=before with{AccountWallet=before.AccountWallet.Set(CurrencyKind.Cera,1).SetMaterial(900001,new(1))};
            CharacterRepository.WriteWallet(db,tx,lease,id,new(before,after,"r10.parallel"),after);
        }
        var a=Task.Run(()=>first.Execute(()=>
        {
            using var db=open();using var write=accounts.BeginWrite(db,"WalletParallel.A");
            Write(first,db,write.Transaction,names+"A");aWritten.Set();
            if(!bFinished.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("unrelated account did not finish while first transaction remained open");
            write.Transaction.Commit();return true;
        }));
        var b=Task.Run(()=>
        {
            try
            {
                if(!aWritten.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("first account did not reach held transaction");
                second.Execute(()=>{using var db=open();using var write=accounts.BeginWrite(db,"WalletParallel.B");Write(second,db,write.Transaction,names+"B");write.Transaction.Commit();return true;});
                bCommittedWhileAOpen=true;
            }
            finally{bFinished.Set();}
        });
        Task.WhenAll(a,b).GetAwaiter().GetResult();
        TestCheck.That(bCommittedWhileAOpen,"different account commits to shared wallet/material/audit tables while first account transaction is open");
        Console.WriteLine(JsonSerializer.Serialize(new{ConcurrentWalletAccounts=2,SecondCommittedBeforeFirstReleased=true,SameTables=true,WholeDungeonConcurrencyVerified=false}));
    }
    static void ObservePlans(DbConnection db,DbTransaction tx,string account,AccountDatabase accounts)
    {
        foreach(var query in new[]{
            (Name:"wallet_point",Sql:"SELECT revision FROM account_wallets WHERE account=@account"),
            (Name:"currency_prefix_order",Sql:"SELECT currency_kind,balance FROM account_currency_balances WHERE account=@account ORDER BY currency_kind"),
            (Name:"material_prefix_order",Sql:"SELECT item_id,balance FROM account_material_balances WHERE account=@account ORDER BY item_id")})
        {
            using var command=db.CreateCommand();command.Transaction=tx;command.CommandText=(db is SqliteConnection?"EXPLAIN QUERY PLAN ":"EXPLAIN FORMAT=JSON ")+query.Sql;AccountDatabase.Bind(command,"@account",accounts.AccountValue(account));
            using var reader=command.ExecuteReader();var details=new List<string>();while(reader.Read())details.Add(reader.GetString(db is SqliteConnection?3:0));
            TestCheck.That(details.Count>0,"wallet query plan is captured from the actual provider");
            Console.WriteLine(JsonSerializer.Serialize(new{WalletSqlPlan=query.Name,Provider=db is SqliteConnection?"SQLite":"MariaDB",Plan=details,ProductionLoadMeasured=false,WireRoundTripsMeasured=false}));
        }
    }
    static long Count(DbConnection db,DbTransaction tx,string table,string account,AccountDatabase accounts){using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="SELECT count(*) FROM "+table+" WHERE account=@account";AccountDatabase.Bind(c,"@account",accounts.AccountValue(account));return Convert.ToInt64(c.ExecuteScalar());}
    static DbTransaction Read(DbConnection db)=>db is SqliteConnection s?s.BeginRead():db.BeginTransaction(IsolationLevel.RepeatableRead);
    static void Plain(DbConnection db,string sql){using var c=db.CreateCommand();c.CommandText=sql;c.ExecuteNonQuery();}
    static void Reject(Action a,int code,string message){bool rejected=false;try{a();}catch(DbException e)when(e is SqliteException{SqliteErrorCode:19}||e is MySqlException m&&m.Number==code){rejected=true;}TestCheck.That(rejected,message);}
}
