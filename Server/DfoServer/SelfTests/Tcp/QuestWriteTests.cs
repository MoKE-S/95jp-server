using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Quests;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class QuestWriteTests
{
    static void Delta()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE character_active_main_quests(character_id INTEGER,slot INTEGER,quest_id INTEGER,condition_state INTEGER,acceptance_id TEXT,
              PRIMARY KEY(character_id,slot), UNIQUE(character_id,acceptance_id));
            CREATE TABLE effects(kind TEXT, slot INTEGER);
            CREATE TRIGGER ins AFTER INSERT ON character_active_main_quests BEGIN INSERT INTO effects VALUES('I',NEW.slot); END;
            CREATE TRIGGER del AFTER DELETE ON character_active_main_quests BEGIN INSERT INTO effects VALUES('D',OLD.slot); END;
            CREATE TRIGGER upd AFTER UPDATE ON character_active_main_quests BEGIN INSERT INTO effects VALUES('U',NEW.slot); END;
            """;
        cmd.ExecuteNonQuery();
        static ActiveMainQuest Row(byte slot) => new(slot, (ushort)(100 + slot), 2) { AcceptanceId = Guid.NewGuid() };
        ActiveMainQuest[] before = [Row(0), Row(1), Row(2), Row(3)];
        using (var tx = db.BeginTransaction())
        {
            CharacterRepository.WriteActiveQuestChanges(db, tx, 1, [], [.. before]);
            tx.Commit();
        }
        cmd.CommandText = "DELETE FROM effects";
        cmd.ExecuteNonQuery();
        using (var tx = db.BeginTransaction())
        {
            cmd.Transaction = tx;
            CharacterRepository.WriteActiveQuestChanges(db, tx, 1, before,
                [before[0], before[1] with { ConditionState = 1 }, Row(2), Row(4)]);
            cmd.CommandText = "SELECT group_concat(op) FROM (SELECT kind||slot op FROM effects ORDER BY op)";
            That((string?)cmd.ExecuteScalar() == "D2,D3,I2,I4,U1", "保留0、进度1、同槽新身份2、移除3、新增4的实际行操作");
            tx.Rollback();
        }
        cmd.Transaction = null;
        cmd.CommandText = "SELECT COUNT(*) FROM effects";
        That(Convert.ToInt32(cmd.ExecuteScalar()) == 0, "差量整体回滚");
        using var failed = db.BeginTransaction();
        Reject<InvalidOperationException>(() => CharacterRepository.WriteActiveQuestChanges(db, failed, 1,
            [before[0], Row(1)], [before[0] with { ConditionState = 1 }]), "旧接取身份不能影响新任务");
        failed.Rollback();
        cmd.CommandText = "SELECT COUNT(*) FROM character_active_main_quests WHERE condition_state=2";
        That(Convert.ToInt32(cmd.ExecuteScalar()) == 4, "尾部冲突回滚前序 UPDATE");
    }

    internal static async Task RunAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        Delta();
        var path = Environment.GetEnvironmentVariable("DFO_WAVE_MARIADB_FIXTURE");
        if (path is null) return;
        using var config = JsonDocument.Parse(File.ReadAllText(path));
        var settings = new MySqlConnectionStringBuilder(config.RootElement.GetProperty("ConnectionString").GetString()!);
        if (config.RootElement.GetProperty("Purpose").GetString() != "isolated-r95-wave-storage" ||
            settings.Server != "127.0.0.1" || settings.Port != 33069 || !settings.Database.StartsWith("r95_wave_", StringComparison.Ordinal))
            throw new InvalidDataException("需要本地隔离 MariaDB 夹具");
        settings.Database = "r95_wave_" + Guid.NewGuid().ToString("N");
        bool created = false;
        try
        {
            SqlBatchStorageTests.CreateMaria(settings, ref created);
            var db = new MariaDbAccountDatabase(settings.ConnectionString, runtime: true);
            using var writer = db.AcquireRuntimeWriterLease();
            await ConcurrentQuests(options, root, resources, db);
        }
        finally
        {
            if (created)
            {
                string schema = settings.Database;
                settings.Database = "";
                using var admin = new MySqlConnection(settings.ConnectionString);
                admin.Open();
                using var drop = admin.CreateCommand();
                drop.CommandText = "DROP DATABASE " + schema;
                drop.ExecuteNonQuery();
            }
        }
    }

    // 首次原生换频与返回选角的场景包不同；相同角色的静态资产及任务段必须逐包一致。
    static void CheckReselection(TcpPeer peer, Character character, List<WirePacket> first)
    {
        static bool Stable(WirePacket p) => p.Kind == 0 && p.Opcode is 13 or 351 or 356 or 1449 or 950 or 53 or 427 or 1152;
        var expected = first.Where(Stable).ToArray();
        That(expected.Select(p => p.Opcode).SequenceEqual(new ushort[]
            { 13, 351, 356, 13, 13, 13, 1449, 13, 13, 13, 13, 950, 53, 427, 1152, 356 }), "首角静态资产与任务包序");
        long before = Game.DirectoryMetrics.Count("hot.ackToBarrier");
        peer.Send(7);
        while (peer.Read() is not { Kind: 1, Opcode: 7, Body: [1] }) { }
        while (peer.Read() is not { Kind: 0, Opcode: 2 }) { }
        peer.Send(4, BitConverter.GetBytes(character.Slot));
        peer.SendBarrier();
        int index = 0, selected = 0;
        while (true)
        {
            var packet = peer.Read();
            if (packet is { Kind: 1, Opcode: 1347, Body: [1] }) break;
            if (packet is { Kind: 1, Opcode: 4 })
            {
                That(packet.Body[0] == 1 && BitConverter.ToUInt16(packet.Body, 9) == character.Id, "重选 ACK 绑定同一角色");
                selected++;
            }
            if (!Stable(packet)) continue;
            That(selected == 1 && index < expected.Length && packet.Opcode == expected[index].Opcode &&
                packet.Body.SequenceEqual(expected[index].Body), $"重选静态包字节与顺序 {index}");
            index++;
        }
        That(selected == 1 && index == expected.Length, "重选无遗漏或重复");
        if (Game.DirectoryMetrics.Enabled)
        {
            // 对端读取可早于发送泵写后回调；下一次同步屏障保证前一次已确认。
            peer.Barrier();
            That(Game.DirectoryMetrics.Count("hot.ackToBarrier") == before + 1, "只计热选角紧接的第一个屏障");
            foreach (string key in new[] { "hot.inventory1", "hot.inventory2", "hot.cycle" })
                That(Game.DirectoryMetrics.Count(key) > 0 && Game.DirectoryMetrics.Count(key + ".sql") > 0,
                    "无变化校验记录耗时和真库执行数：" + key);
        }
    }

    static async Task ConcurrentQuests(ServerOptions options, string root, TcpTestResources r, MariaDbAccountDatabase db)
    {
        const int size = 16;
        var quest = QuestEligibilityTests.Quest(29960) with { SubType = 1, Difficulty = "G", Attributes = [], Rewards = [], Definition = new([]) { Job = "[all]" } };
        var catalog = TcpSyntheticQuestCatalog.WithHopeMissions(new QuestCatalog(new() { [29960] = quest, [29961] = quest with { Id = 29961 },
            [29962] = quest with { Id = 29962 }, [29963] = quest with { Id = 29963 } }), r.Quests);
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "quest-maria"), resources: r, questCatalog: catalog) { MariaFixture = db };
        var auth = new AuthenticationService(new AuthenticationRepository(db), 100000);
        var repository = new CharacterRepository(db, catalog);
        var owners = new AccountOwners();
        var peers = new List<TcpPeer>();
        var characters = new List<Character>();
        using var control = db.Open();
        using var cmd = control.CreateCommand();
        void Execute(string sql) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        long Count(string table) { cmd.CommandText = "SELECT COUNT(*) FROM " + table; return Convert.ToInt64(cmd.ExecuteScalar()); }
        long Deadlocks()
        {
            cmd.CommandText = "SHOW GLOBAL STATUS LIKE 'Innodb_deadlocks'";
            using var reader = cmd.ExecuteReader();
            reader.Read();
            return Convert.ToInt64(reader.GetValue(1));
        }
        for (int i = 0; i < size; i++)
        {
            string account = $"questbench{i:D2}";
            auth.Create(account, NativeLoginWire.Digest);
            using var owner = owners.Acquire(account, () => { });
            var role = CharacterCreation.Prepare($"QuestT{i:D2}", r.Characters.Get(0), r.Towns.Room, r.Towns.InitialReturn, r.Learning.Get);
            characters.Add(repository.Create(owner, role with { Level = 11, InitialLearning = SkillPointLedger.Synchronize(0, 0, 11,
                role.InitialLearning with { Experience = r.Growth.GetLevelStartExperience(11) }, r.Learning) }));
        }
        await fixture.StartAsync();
        try
        {
            for (int i = 0; i < size; i++)
            {
                var peer = TcpPeer.Open(fixture, $"questbench{i:D2}");
                peers.Add(peer);
                long sqlBefore = Game.DirectoryMetrics.Count("selection.sql");
                long rentsBefore = Game.DirectoryMetrics.Count("selection.lease");
                peer.Send(4, BitConverter.GetBytes(characters[i].Slot));
                peer.SendBarrier();
                int selected = 0;
                var entry = new List<WirePacket>();
                while (true)
                {
                    var packet = peer.Read();
                    if (packet is { Kind: 1, Opcode: 1347 }) break;
                    if (i == 0) entry.Add(packet);
                    if (packet is not { Kind: 1, Opcode: 4 }) continue;
                    selected++;
                    That(packet.Body[0] == 1 && BitConverter.ToUInt16(packet.Body, 9) == characters[i].Id, "选角 ACK 必须绑定真库角色");
                }
                That(selected == 1, "选角仅一次应答");
                if (i == 0 && Game.DirectoryMetrics.Enabled)
                {
                    long sql = Game.DirectoryMetrics.Count("selection.sql") - sqlBefore;
                    long rents = Game.DirectoryMetrics.Count("selection.lease") - rentsBefore;
                    // 该夹具首角没有并发选角；基线约 800 次执行。只约束固定夹具，不限制玩家数据。
                    That(sql is > 0 and < 700 && rents is > 0 and < 90, $"真库首角读取预算：{sql} SQL / {rents} 租用");
                    Console.WriteLine($"Selection cold: sql={sql} leases={rents}");
                }
                if (i == 0) CheckReselection(peer, characters[i], entry);
            }
            static void Request(TcpPeer peer, ushort op, ushort id, bool success = true)
            {
                peer.Send(op, op == 34 ? [34,0,(byte)id,(byte)(id>>8),255,255,1,0,255,255] : [(byte)op,0,(byte)id,(byte)(id>>8)]);
                peer.SendBarrier();
                int replies = 0;
                while (true)
                {
                    var packet = peer.Read();
                    if (packet is { Kind: 1, Opcode: 1347 }) break;
                    if (packet.Kind != 1 || packet.Opcode != op) continue;
                    replies++;
                    That(success ? packet.Body[0] == 1 : packet.Body.SequenceEqual(new byte[] { 0, op is 33 or 34 ? (byte)19 : (byte)18, 0 }), $"任务回包状态 {op} / {id}: {Convert.ToHexString(packet.Body.AsSpan(0, Math.Min(5,packet.Body.Length)))}");
                }
                That(replies == 1, "每次请求只收到一个 ACK");
            }
            long start = Deadlocks();
            foreach (var (op, id) in new (ushort,ushort)[] { (31,29960), (31,29961), (34,29960), (32,29961) })
                await Task.WhenAll(peers.Select(peer => Task.Run(() => Request(peer, op, id))));
            long delta = Deadlocks() - start;
            Console.WriteLine($"Maria quest: clients={size} ACK={size*4} deadlocks={delta}");
            That(delta == 0 && Count("character_quest_completion_receipts") == size, "并发交付各提交一次");
            long rows = Count("character_quest_lifecycle_receipts");
            // 仅在刚创建的隔离库引入非事务序列，证明回执之后的失败整笔回滚、重试次数有界。
            Execute("CREATE SEQUENCE quest_attempt START WITH 1 NOCACHE");
            Execute("CREATE TRIGGER quest_fault AFTER INSERT ON character_quest_lifecycle_receipts FOR EACH ROW BEGIN IF NEXT VALUE FOR quest_attempt <= 4 THEN SIGNAL SQLSTATE '40001' SET MYSQL_ERRNO=1213, MESSAGE_TEXT='quest retry'; END IF; END");
            Request(peers[0], 31, 29961, false);
            That(Count("character_quest_lifecycle_receipts") == rows && Count("character_active_main_quests WHERE quest_id=29961") == 0, "三次冲突后无接取残留");
            Request(peers[0], 31, 29961);
            That(Count("character_quest_lifecycle_receipts") == rows + 1 && Count("character_active_main_quests WHERE quest_id=29961") == 1, "再次请求一次冲突后只有一份接取及回执");
            Execute("DROP TRIGGER quest_fault");

            // 上面保留原请求重试；以下用另外的账号验证换任务，无需先重试失败的任务。
            void Exhaust(TcpPeer peer, ushort op, ushort id, int code)
            {
                string table = op == 34 ? "character_quest_completion_receipts" : "character_quest_lifecycle_receipts";
                long previous = Count(table);
                Execute($"CREATE TRIGGER quest_fault AFTER INSERT ON {table} FOR EACH ROW SIGNAL SQLSTATE '40001' SET MYSQL_ERRNO={code}, MESSAGE_TEXT='quest exhausted'");
                try { Request(peer, op, id, false); }
                finally { Execute("DROP TRIGGER quest_fault"); }
                That(Count(table) == previous, "忙锁耗尽不留下回执");
            }
            long Active(int index, ushort id) => Count($"character_active_main_quests WHERE character_id={characters[index].Id} AND quest_id={id}");
            Exhaust(peers[1], 31, 29962, 1213);
            That(Active(1, 29962) == 0, "接取回滚后没有活动任务");
            Request(peers[1], 31, 29961);
            That(Active(1, 29961) == 1, "回滚后直接接取另一任务");
            Exhaust(peers[1], 32, 29961, 1205);
            Request(peers[1], 31, 29963);
            That(Active(1, 29961) == 1 && Active(1, 29963) == 1, "放弃回滚保留原任务，允许接取其它任务");
            Exhaust(peers[1], 34, 29961, 1213);
            Request(peers[1], 34, 29963);
            That(Active(1, 29961) == 1 && Active(1, 29963) == 0 && Count("character_quest_completion_receipts") == size + 1,
                "交付回滚后直接交付另一任务，失败任务仍可继续");
        }
        finally { foreach (var peer in peers) peer.Dispose(); }
    }
}
