using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Characters;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    internal static void WriteLearning(DbConnection db, DbTransaction transaction, ushort id, CharacterLearningState learning)
    {
        learning.Validate();
        if (!learning.Initialized)
            return;
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        DirectoryBind(command, "@id", id);
        command.CommandText = "UPDATE characters SET selected_skill_tree=@tree WHERE id=@id";
        DirectoryBind(command, "@tree", learning.SelectedTree);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Missing skill tree owner");
        command.Parameters.RemoveAt("@tree");
        if (learning.BonusSp is int bonus)
        {
            command.CommandText = db is SqliteConnection
                ? "INSERT INTO character_skill_point_sources(character_id,bonus_sp) VALUES(@id,@bonus) ON CONFLICT(character_id) DO UPDATE SET bonus_sp=@bonus"
                : "INSERT INTO character_skill_point_sources(character_id,bonus_sp) VALUES(@id,@bonus) ON DUPLICATE KEY UPDATE bonus_sp=@bonus";
            DirectoryBind(command, "@bonus", bonus);
            command.ExecuteNonQuery();
            command.Parameters.RemoveAt("@bonus");
        }
        if (learning.BonusTp is int tpBonus)
        {
            command.CommandText = db is SqliteConnection
                ? "INSERT INTO character_tp_sources(character_id,bonus_tp) VALUES(@id,@bonus) ON CONFLICT(character_id) DO UPDATE SET bonus_tp=@bonus"
                : "INSERT INTO character_tp_sources(character_id,bonus_tp) VALUES(@id,@bonus) ON DUPLICATE KEY UPDATE bonus_tp=@bonus";
            DirectoryBind(command, "@bonus", tpBonus);
            command.ExecuteNonQuery();
            command.Parameters.RemoveAt("@bonus");
        }
        command.CommandText = "DELETE FROM character_skill_commands WHERE character_id=@id; DELETE FROM character_skill_combos WHERE character_id=@id";
        command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM character_skill_bindings WHERE character_id=@id";
        command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM character_skill_points WHERE character_id=@id";
        command.ExecuteNonQuery();
        foreach (var tree in learning.Trees.OrderBy(tree => tree.Context))
        {
            command.Parameters.Clear();
            DirectoryBind(command, "@id", id);
            DirectoryBind(command, "@context", tree.Context);
            DirectoryBind(command, "@sp", tree.Sp);
            DirectoryBind(command, "@tp", tree.Tp);
            command.CommandText = "INSERT INTO character_skill_points(character_id,context,sp,tp) VALUES(@id,@context,@sp,@tp)";
            command.ExecuteNonQuery();
            command.Parameters.RemoveAt("@sp");
            command.Parameters.RemoveAt("@tp");
            DirectoryBind(command, "@slot", 0);
            DirectoryBind(command, "@skill", 0);
            DirectoryBind(command, "@level", 0);
            command.CommandText = "INSERT INTO character_skill_bindings(character_id,context,slot,skill_id,level) VALUES(@id,@context,@slot,@skill,@level)";
            foreach (var skill in tree.Skills.OrderBy(skill => skill.Slot))
            {
                command.Parameters["@slot"].Value = skill.Slot;
                command.Parameters["@skill"].Value = skill.Id;
                command.Parameters["@level"].Value = skill.Level;
                command.ExecuteNonQuery();
            }
            foreach (var skill in tree.Skills.Where(skill => skill.Command.Length > 0))
            {
                command.Parameters.Clear();
                DirectoryBind(command, "@id", id);
                DirectoryBind(command, "@context", tree.Context);
                DirectoryBind(command, "@skill", skill.Id);
                DirectoryBind(command, "@keys", Convert.FromHexString(skill.Command));
                command.CommandText = "INSERT INTO character_skill_commands(character_id,context,skill_id,`keys`) VALUES(@id,@context,@skill,@keys)";
                command.ExecuteNonQuery();
            }
            foreach (var combo in tree.Combos)
            {
                byte[] children = new byte[combo.Children.Count * 2];
                for (int i = 0; i < combo.Children.Count; i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(children.AsSpan(i * 2), combo.Children[i]);
                command.Parameters.Clear();
                DirectoryBind(command, "@id", id);
                DirectoryBind(command, "@context", tree.Context);
                DirectoryBind(command, "@root", combo.Root);
                DirectoryBind(command, "@children", children);
                command.CommandText = "INSERT INTO character_skill_combos(character_id,context,root_id,children) VALUES(@id,@context,@root,@children)";
                command.ExecuteNonQuery();
            }
        }
    }

    internal static CharacterLearningState ReadLearning(DbConnection db, ushort id, DbTransaction? transaction)
    {
        if (db is MySqlConnection maria)
            return ReadMariaLearning(maria, transaction as MySqlTransaction, id);

        using var command = db.CreateCommand();
        command.Transaction = transaction;
        DirectoryBind(command, "@id", id);
        command.CommandText = "SELECT experience FROM characters WHERE id=@id";
        ulong experience = checked((ulong)(long)command.ExecuteScalar()!);
        command.CommandText = "SELECT selected_skill_tree FROM characters WHERE id=@id";
        int selectedTree = checked((int)(long)command.ExecuteScalar()!);
        command.CommandText = "SELECT bonus_sp FROM character_skill_point_sources WHERE character_id=@id";
        int? bonus = command.ExecuteScalar() is long value ? checked((int)value) : null;
        command.CommandText = "SELECT bonus_tp FROM character_tp_sources WHERE character_id=@id";
        int? tpBonus = command.ExecuteScalar() is long tpValue ? checked((int)tpValue) : null;
        long expires = ReadEffectiveExpertContractExpiry(db, id, transaction);
        command.CommandText = """
            SELECT p.context,p.sp,p.tp,b.slot,b.skill_id,b.level,c.`keys`
            FROM character_skill_points p LEFT JOIN character_skill_bindings b
            ON b.character_id=p.character_id AND b.context=p.context
            LEFT JOIN character_skill_commands c ON c.character_id=b.character_id AND c.context=b.context AND c.skill_id=b.skill_id
            WHERE p.character_id=@id ORDER BY p.context,b.slot
            """;
        var balances = new Dictionary<byte, (ushort Sp, ushort Tp, List<LearnedSkill> Skills)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            byte context = checked((byte)reader.GetInt32(0));
            ushort sp = checked((ushort)reader.GetInt32(1));
            ushort tp = checked((ushort)reader.GetInt32(2));
            if (!balances.TryGetValue(context, out var tree))
            {
                tree = (sp, tp, []);
                balances.Add(context, tree);
            }
            if (!reader.IsDBNull(3))
                tree.Skills.Add(new(checked((byte)reader.GetInt32(3)), checked((ushort)reader.GetInt32(4)), checked((byte)reader.GetInt32(5))) { Command = reader.IsDBNull(6) ? "" : Convert.ToHexString((byte[])reader[6]) });
        }
        reader.Close();
        var combos = new Dictionary<byte, List<SkillCombo>>();
        command.CommandText = "SELECT context,root_id,children FROM character_skill_combos WHERE character_id=@id ORDER BY context,root_id";
        using (var comboReader = command.ExecuteReader())
            while (comboReader.Read())
            {
                byte context = checked((byte)comboReader.GetInt32(0));
                byte[] bytes = (byte[])comboReader[2];
                var children = Enumerable.Range(0, bytes.Length / 2).Select(i => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2))).ToArray();
                if (!combos.TryGetValue(context, out var list)) combos[context] = list = [];
                list.Add(new(checked((ushort)comboReader.GetInt32(1)), Array.AsReadOnly(children)));
            }
        if (balances.Count == 0 && experience == 0 && !bonus.HasValue && !tpBonus.HasValue && expires == 0 && selectedTree == -1)
            return CharacterLearningState.Uninitialized;
        var state = new CharacterLearningState(experience, Array.AsReadOnly(balances.OrderBy(pair => pair.Key)
            .Select(pair => new CharacterSkillTree(pair.Key, pair.Value.Sp, pair.Value.Tp, pair.Value.Skills.AsReadOnly())
            {
                // 存储表按root_id主键保存；读档时恢复为根的快捷栏槽位顺序。
                Combos = combos.TryGetValue(pair.Key, out var list) ? Array.AsReadOnly(list
                    .OrderBy(combo => pair.Value.Skills.Where(skill => skill.Id == combo.Root).Select(skill => (int)skill.Slot)
                        .DefaultIfEmpty(int.MaxValue).First()).ToArray()) : Array.Empty<SkillCombo>()
            }).ToArray()))
        { BonusSp = bonus, BonusTp = tpBonus, ExpertContractExpiresAt = expires, SelectedTree = selectedTree };
        state.Validate();
        return state;
    }

    static CharacterLearningState ReadMariaLearning(MySqlConnection db, MySqlTransaction? transaction, ushort id)
    {
        using var batch = new MySqlBatch(db, transaction);
        AddMariaLearningCommands(batch, id);
        using var reader = batch.ExecuteReader();
        return ReadMariaLearningResults(reader);
    }

    static void AddMariaLearningCommands(MySqlBatch batch, ushort id)
    {
        batch.BatchCommands.Add(ReadCommand("SELECT experience FROM characters WHERE id=@id", id));
        batch.BatchCommands.Add(ReadCommand("SELECT selected_skill_tree FROM characters WHERE id=@id", id));
        batch.BatchCommands.Add(ReadCommand("SELECT bonus_sp FROM character_skill_point_sources WHERE character_id=@id", id));
        batch.BatchCommands.Add(ReadCommand("SELECT bonus_tp FROM character_tp_sources WHERE character_id=@id", id));
        batch.BatchCommands.Add(ReadCommand("""
            SELECT e.expires_at,w.premium_contracts FROM characters c
            LEFT JOIN account_expert_contracts e ON e.account=c.account
            LEFT JOIN account_wallets w ON w.account=c.account WHERE c.id=@id
            """, id));
        batch.BatchCommands.Add(ReadCommand("""
            SELECT p.context,p.sp,p.tp,b.slot,b.skill_id,b.level,c.`keys`
            FROM character_skill_points p LEFT JOIN character_skill_bindings b
            ON b.character_id=p.character_id AND b.context=p.context
            LEFT JOIN character_skill_commands c ON c.character_id=b.character_id AND c.context=b.context AND c.skill_id=b.skill_id
            WHERE p.character_id=@id ORDER BY p.context,b.slot
            """, id));
        batch.BatchCommands.Add(ReadCommand("SELECT context,root_id,children FROM character_skill_combos WHERE character_id=@id ORDER BY context,root_id", id));
    }

    static CharacterLearningState ReadMariaLearningResults(MySqlDataReader reader)
    {
        ulong experience = checked((ulong)ReadSingleLong(reader, "角色经验"));
        NextResult(reader);
        int selectedTree = checked((int)ReadSingleLong(reader, "技能树选择"));
        NextResult(reader);
        int? bonus = ReadOptionalInt(reader);
        NextResult(reader);
        int? tpBonus = ReadOptionalInt(reader);
        NextResult(reader);
        if (!reader.Read()) throw new InvalidDataException("达人契约角色不存在");
        long expires = ReadEffectiveExpertContractExpiry(reader);
        NextResult(reader);
        var balances = new Dictionary<byte, (ushort Sp, ushort Tp, List<LearnedSkill> Skills)>();
        while (reader.Read())
        {
            byte context = checked((byte)reader.GetInt32(0));
            ushort sp = checked((ushort)reader.GetInt32(1));
            ushort tp = checked((ushort)reader.GetInt32(2));
            if (!balances.TryGetValue(context, out var tree))
            {
                tree = (sp, tp, []);
                balances.Add(context, tree);
            }
            if (!reader.IsDBNull(3))
                tree.Skills.Add(new(checked((byte)reader.GetInt32(3)), checked((ushort)reader.GetInt32(4)), checked((byte)reader.GetInt32(5)))
                { Command = reader.IsDBNull(6) ? "" : Convert.ToHexString((byte[])reader[6]) });
        }
        NextResult(reader);
        var combos = new Dictionary<byte, List<SkillCombo>>();
        while (reader.Read())
        {
            byte context = checked((byte)reader.GetInt32(0));
            byte[] bytes = (byte[])reader[2];
            var children = Enumerable.Range(0, bytes.Length / 2).Select(i => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2))).ToArray();
            if (!combos.TryGetValue(context, out var list)) combos[context] = list = [];
            list.Add(new(checked((ushort)reader.GetInt32(1)), Array.AsReadOnly(children)));
        }

        if (balances.Count == 0 && experience == 0 && !bonus.HasValue && !tpBonus.HasValue && expires == 0 && selectedTree == -1)
            return CharacterLearningState.Uninitialized;
        var state = new CharacterLearningState(experience, Array.AsReadOnly(balances.OrderBy(pair => pair.Key)
            .Select(pair => new CharacterSkillTree(pair.Key, pair.Value.Sp, pair.Value.Tp, pair.Value.Skills.AsReadOnly())
            {
                Combos = combos.TryGetValue(pair.Key, out var list) ? Array.AsReadOnly(list
                    .OrderBy(combo => pair.Value.Skills.Where(skill => skill.Id == combo.Root).Select(skill => (int)skill.Slot)
                        .DefaultIfEmpty(int.MaxValue).First()).ToArray()) : Array.Empty<SkillCombo>()
            }).ToArray()))
        { BonusSp = bonus, BonusTp = tpBonus, ExpertContractExpiresAt = expires, SelectedTree = selectedTree };
        state.Validate();
        return state;
    }

    static MySqlBatchCommand ReadCommand(string sql, ushort id)
    {
        var command = new MySqlBatchCommand(sql);
        command.Parameters.Add(new MySqlParameter("@id", id));
        return command;
    }

    static long ReadSingleLong(MySqlDataReader reader, string field) =>
        reader.Read() && !reader.IsDBNull(0) ? reader.GetInt64(0) : throw new InvalidDataException($"{field}缺失");

    static int? ReadOptionalInt(MySqlDataReader reader) =>
        reader.Read() && !reader.IsDBNull(0) ? checked((int)reader.GetInt64(0)) : null;

    static void NextResult(MySqlDataReader reader)
    {
        if (!reader.NextResult()) throw new InvalidDataException("MariaDB成长读取结果集不完整");
    }

    internal static long ReadEffectiveExpertContractExpiry(DbConnection db, ushort id, DbTransaction? transaction)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        DirectoryBind(command, "@id", id);
        command.CommandText = """
            SELECT e.expires_at,w.premium_contracts FROM characters c
            LEFT JOIN account_expert_contracts e ON e.account=c.account
            LEFT JOIN account_wallets w ON w.account=c.account WHERE c.id=@id
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("达人契约角色不存在");
        return ReadEffectiveExpertContractExpiry(reader);
    }

    static long ReadEffectiveExpertContractExpiry(DbDataReader reader)
    {
        long legacy = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
        long purchased = 0;
        if (!reader.IsDBNull(1))
        {
            using var contracts = JsonDocument.Parse(DirectoryName(reader, 1));
            if (contracts.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("账号契约必须是JSON对象");
            // SQLite路径选择第一个同名键；统一解码转义键，避免引擎JSON路径差异改变权益。
            foreach (var property in contracts.RootElement.EnumerateObject())
            {
                if (!property.NameEquals("27")) continue;
                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt64(out purchased) || purchased <= 0)
                    throw new InvalidDataException("账号达人契约期限必须是正Int64整数");
                break;
            }
        }
        if (legacy < 0) throw new InvalidDataException("账号达人契约期限非法");
        // 两个来源均属于账号；学习状态只携带有效期限，不向角色表复制权益。
        return Math.Max(legacy, purchased);
    }
}
