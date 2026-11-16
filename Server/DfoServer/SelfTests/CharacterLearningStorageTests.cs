using System.Data;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class CharacterLearningStorageTests
{
    internal static void Run(Func<DbConnection> open, AccountDatabase accounts)
    {
        string account = "l" + Guid.NewGuid().ToString("N")[..7];
        new AuthenticationService(new AuthenticationRepository(accounts), 100000).Create(account, "learning-password");
        ushort id, second;
        using (var db = open())
        using (var write = accounts.BeginWrite(db, "LearningStorage.Characters"))
        {
            id = CharacterRepository.InsertDirectory(db, write.Transaction, account, 0, Role("A"));
            second = CharacterRepository.InsertDirectory(db, write.Transaction, account, 1, Role("B"));
            TestCheck.That(ReferenceEquals(CharacterRepository.ReadLearning(db, id, write.Transaction), CharacterLearningState.Uninitialized), "missing trees and contracts remain explicitly uninitialized");
            Execute(db, write.Transaction, "INSERT INTO account_expert_contracts(account,expires_at) VALUES(@account,300)", accounts.AccountValue(account));
            Execute(db, write.Transaction, "INSERT INTO account_wallets(account,premium_contracts) VALUES(@account,'{}')", accounts.AccountValue(account));
            write.Transaction.Commit();
        }
        foreach (var sample in new[] {
            (Json:"{}", Expected:300L), (Json:"{\"27\":400}", Expected:400L),
            (Json:"{\"27\":9223372036854775807}", Expected:long.MaxValue),
            (Json:"{\"27\":100,\"27\":400}", Expected:300L), (Json:"{\"\\u0032\\u0037\":500}", Expected:500L) })
        {
            using var db = open(); using var write = accounts.BeginWrite(db, "LearningStorage.Contract");
            SetContracts(db, write.Transaction, accounts.AccountValue(account), sample.Json);
            using (var native = db.CreateCommand())
            {
                native.Transaction = write.Transaction;
                native.CommandText = db is SqliteConnection ? "SELECT json_extract(@json,'$.\"27\"'),json_type(@json,'$.\"27\"')" :
                    "SELECT JSON_EXTRACT(@json,'$.\"27\"'),JSON_TYPE(JSON_EXTRACT(@json,'$.\"27\"'))";
                AccountDatabase.Bind(native, "@json", sample.Json);
                using var row = native.ExecuteReader(); row.Read();
                Console.WriteLine(JsonSerializer.Serialize(new { NativeContractJson = sample.Json,
                    Value = row.IsDBNull(0) ? null : Convert.ToString(row.GetValue(0), System.Globalization.CultureInfo.InvariantCulture),
                    Kind = row.IsDBNull(1) ? null : row.GetString(1) }));
            }

            TestCheck.That(CharacterRepository.ReadEffectiveExpertContractExpiry(db, id, write.Transaction) == sample.Expected &&
                CharacterRepository.ReadEffectiveExpertContractExpiry(db, second, write.Transaction) == sample.Expected, "contract merge preserves integer range, first duplicate key and same-account sharing: " + sample.Json);
            write.Transaction.Rollback();
        }
        foreach (string json in new[] { "{\"27\":null}", "{\"27\":\"400\"}", "{\"27\":1.0}", "{\"27\":1e3}", "{\"27\":0}", "{\"27\":-1}", "{\"27\":9223372036854775808}" })
        {
            using var db = open(); using var write = accounts.BeginWrite(db, "LearningStorage.InvalidContract");
            SetContracts(db, write.Transaction, accounts.AccountValue(account), json);
            bool rejected = false;
            try { CharacterRepository.ReadEffectiveExpertContractExpiry(db, id, write.Transaction); } catch (InvalidDataException) { rejected = true; }
            TestCheck.That(rejected, "contract invalid type, null, nonpositive or out-of-range refuses current read");
            write.Transaction.Rollback();
        }
        var state = new CharacterLearningState(0, [
            new(0, 65535, 65535, [new(3,100,1) { Command="0102FF" },new(1,101,255) { Command="FF00" }])
                { Combos=[new(100, new ushort[]{101}),new(101,new ushort[]{100})] },
            new(1,0,0,[])]) { SelectedTree=1, BonusSp=65535, BonusTp=65535 };
        using (var db = open())
        using (var write = accounts.BeginWrite(db, "LearningStorage.Save"))
        {
            CharacterRepository.WriteLearning(db, write.Transaction, id, state);
            CharacterRepository.WriteLearning(db, write.Transaction, id, state);
            Check(CharacterRepository.ReadLearning(db, id, write.Transaction));
            using var observer = open(); using var read = Read(observer);
            TestCheck.That(!CharacterRepository.ReadLearning(observer, id, read).Initialized, "tree writer never commits its outer transaction");
            write.Transaction.Commit();
        }
        using (var db = open())
        using (var read = Read(db)) Check(CharacterRepository.ReadLearning(db, id, read));

        using (var db = open())
        {
            // 40000是合法技能ID，但超出原SQL连招root上界；在清旧树之后制造真实晚失败。
            var invalid = state with { SelectedTree=0, BonusSp=1, Trees=[new(0,1,2,[new(0,40000,1)]) { Combos=[new(40000,new ushort[]{40000})] },new(1,0,0,[])] };
            using (var write = accounts.BeginWrite(db, "LearningStorage.LateFailure"))
            {
                Reject(() => CharacterRepository.WriteLearning(db, write.Transaction, id, invalid), 4025, "late combo root check rejects after old rows were replaced");
                write.Transaction.Rollback();
            }
            using (var read = Read(db)) Check(CharacterRepository.ReadLearning(db, id, read));
            foreach (string sql in new[] {
                "INSERT INTO character_skill_bindings(character_id,context,slot,skill_id,level) VALUES(@id,0,3,102,1)",
                "INSERT INTO character_skill_points(character_id,context,sp,tp) VALUES(@id,0,1,1)" })
            {
                using var write = accounts.BeginWrite(db, "LearningStorage.Unique");
                Reject(() => Execute(db, write.Transaction, sql, null, id), 1062, "binding slot and tree context keep their distinct unique keys"); write.Transaction.Rollback();
            }
            using (var write = accounts.BeginWrite(db, "LearningStorage.Orphan"))
            {
                Reject(() => Execute(db, write.Transaction, "INSERT INTO character_skill_bindings(character_id,context,slot,skill_id,level) VALUES(@id,1,0,1,1)", null, second), 1452, "binding cannot bypass its exact parent context");
                write.Transaction.Rollback();
            }
            using (var write = accounts.BeginWrite(db, "LearningStorage.NullableKey"))
            {
                Execute(db, write.Transaction, "INSERT INTO account_wallets(account) VALUES(NULL),(NULL)", null);
                Execute(db, write.Transaction, "INSERT INTO account_expert_contracts(account,expires_at) VALUES(NULL,1),(NULL,2)", null);
                using var count = db.CreateCommand(); count.Transaction = write.Transaction;
                count.CommandText = "SELECT count(*) FROM account_expert_contracts WHERE account IS NULL";
                TestCheck.That(Convert.ToInt64(count.ExecuteScalar()) >= 2, "nullable legacy account keys retain multiple NULL rows");
                write.Transaction.Rollback();
            }
        }
        using (var db = open())
        using (var snapshot = Read(db))
        {
            var before = CharacterRepository.ReadLearning(db, id, snapshot);
            using (var writer = open())
            using (var write = accounts.BeginWrite(writer, "LearningStorage.Concurrent"))
            { SetContracts(writer, write.Transaction, accounts.AccountValue(account), "{\"27\":900}"); CharacterRepository.WriteLearning(writer, write.Transaction, id, state with { SelectedTree=0, BonusSp=2 }); write.Transaction.Commit(); }
            var still = CharacterRepository.ReadLearning(db, id, snapshot);
            TestCheck.That(before.SelectedTree==still.SelectedTree && before.BonusSp==still.BonusSp && still.ExpertContractExpiresAt==300, "learning and contract reads retain one snapshot while another writer commits");
        }
        using (var db = open())
        using (var read = Read(db))
        {
            var actual = CharacterRepository.ReadLearning(db, id, read);
            TestCheck.That(actual.SelectedTree==0 && actual.BonusSp==2 && actual.ExpertContractExpiresAt==900 && actual.Trees[0].Skills.Any(s=>s.Command=="0102FF"), "normal new input recovers, reopens and retains full command bytes");
        }
        NewCharacter Role(string suffix) => new(account+suffix,new Location(1,0,0,0),null);
        static void Check(CharacterLearningState actual)
        {
            TestCheck.That(actual.Initialized && actual.SelectedTree==1 && actual.BonusSp==65535 && actual.BonusTp==65535 && actual.ExpertContractExpiresAt==300,
                "dual tree, selected context and nullable bonus sources round-trip");
            TestCheck.That(actual.Trees[0].Skills.Select(s=>s.Id).SequenceEqual(new ushort[]{101,100}) && actual.Trees[0].Skills[1].Command=="0102FF" &&
                actual.Trees[0].Combos.Select(c=>c.Root).SequenceEqual(new ushort[]{101,100}) && actual.Trees[1].Skills.Count==0,
                "slot order, empty context, command and combo bytes are reconstructed exactly");
        }
    }
    static DbTransaction Read(DbConnection db) => db is SqliteConnection s ? s.BeginRead() : db.BeginTransaction(IsolationLevel.RepeatableRead);
    static void Execute(DbConnection db, DbTransaction tx, string sql, object? account, ushort id=0)
    { using var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;AccountDatabase.Bind(c,"@account",account??DBNull.Value);AccountDatabase.Bind(c,"@id",id);c.ExecuteNonQuery(); }
    static void SetContracts(DbConnection db, DbTransaction tx, object account, string json)
    { using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="UPDATE account_wallets SET premium_contracts=@json WHERE account=@account";AccountDatabase.Bind(c,"@json",json);AccountDatabase.Bind(c,"@account",account);c.ExecuteNonQuery(); }
    static void Reject(Action action,int code,string message)
    { bool rejected=false;try{action();}catch(DbException e)when(e is SqliteException{SqliteErrorCode:19}||e is MySqlException m&&m.Number==code){rejected=true;}TestCheck.That(rejected,message); }
}
