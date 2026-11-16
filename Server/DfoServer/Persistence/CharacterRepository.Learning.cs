using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public Character CommitSkillLayout(AccountOwners.Lease owner, Character expected, CharacterLearningState learning)
    {
        learning.Validate();
        if (!expected.Learning.Initialized || !learning.Initialized || learning.Experience != expected.Learning.Experience || learning.SelectedTree != expected.Learning.SelectedTree ||
            learning.BonusSp != expected.Learning.BonusSp || learning.BonusTp != expected.Learning.BonusTp || learning.ExpertContractExpiresAt != expected.Learning.ExpertContractExpiresAt ||
            learning.Trees.Any(tree =>
            {
                var before = expected.Learning.Trees.Single(value => value.Context == tree.Context);
                return tree.Sp != before.Sp || tree.Tp != before.Tp || !tree.SameCombos(before) || !tree.Skills.OrderBy(skill => skill.Id)
                    .Select(skill => (skill.Id, skill.Level, skill.Command)).SequenceEqual(before.Skills.OrderBy(skill => skill.Id)
                        .Select(skill => (skill.Id, skill.Level, skill.Command)));
            }))
            throw new InvalidDataException("换槽只能改变绑定位置，不能修改经验、点数或技能等级");
        // 复用既有owner/CAS与完整技能事务，避免另建槽位存档或独立写事务。
        return CommitLearning(owner, expected, learning);
    }

    public Character CommitLearning(AccountOwners.Lease owner, Character expected, CharacterLearningState learning, int? totalSp = null, int? totalTp = null) => owner.Execute(() =>
    {
        learning.Validate();
        if (!learning.Initialized || learning.Experience != expected.Learning.Experience ||
            learning.SelectedTree != expected.Learning.SelectedTree &&
            (expected.Learning.SelectedTree < 0 || learning.SelectedTree < 0 || !SameLearningSkills(learning with { SelectedTree = expected.Learning.SelectedTree }, expected.Learning)))
            throw new InvalidDataException("学习事务必须包含两树且不能修改经验");
        if (totalSp is < 0 or > 65535 || totalSp.HasValue && (!learning.BonusSp.HasValue || learning.Trees.Any(tree => tree.Sp > totalSp.Value)))
            throw new InvalidDataException("技能余额超出规划的总来源");
        if (totalTp is < 0 or > 65535 || totalTp.HasValue && (!learning.BonusTp.HasValue || learning.Trees.Any(tree => tree.Tp > totalTp.Value)))
            throw new InvalidDataException("TP余额超出规划来源");
        if (!expected.Learning.Initialized && learning.Trees.Any(tree => tree.Tp != 0 ||
            tree.Sp != 0 && !(expected.Level == 1 && totalSp.HasValue)))
            throw new InvalidDataException("初始化技能树不能补发点数");
        if (expected.Learning.Initialized && (expected.Learning.BonusSp.HasValue && learning.BonusSp != expected.Learning.BonusSp ||
            expected.Learning.BonusTp.HasValue && learning.BonusTp != expected.Learning.BonusTp ||
            learning.ExpertContractExpiresAt != expected.Learning.ExpertContractExpiresAt || learning.Trees.Any(tree =>
                !totalSp.HasValue && tree.Sp > expected.Learning.Trees.Single(old => old.Context == tree.Context).Sp ||
                (!totalTp.HasValue && tree.Tp != expected.Learning.Trees.Single(old => old.Context == tree.Context).Tp))))
            throw new InvalidDataException("普通技能事务不能修改额外来源或TP；未知来源不允许退点");
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.CommitLearning");
        using var transaction = write.Transaction;
        Character current;
        try
        {
            current = Require(db, transaction, owner.Account, expected.Name);
        }
        catch (InvalidDataException)
        {
            throw new InvalidOperationException("Character revision or owner changed");
        }
        // GM不递增revision，故同时比较学习前提，禁止旧计划覆盖已提交工具进度。
        if (current.Id != expected.Id || current.Revision != expected.Revision || current.Job != expected.Job ||
            current.GrowType != expected.GrowType || current.Level != expected.Level ||
            !current.Skills.OrderBy(skill => skill.Id).SequenceEqual(expected.Skills.OrderBy(skill => skill.Id)) ||
            !SameLearning(current.Learning, expected.Learning))
            throw new InvalidOperationException("Character learning snapshot changed");
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=$id AND account=$account AND revision=$revision";
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$revision", expected.Revision);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Character revision or owner changed");
        WriteLearning(db, transaction, expected.Id, learning);
        // 当前方案镜像供装备资格及工具读取；费用与全部绑定同事务写入。
        CharacterSkill[] skills = WriteCanonicalSkills(db, transaction, expected.Id, learning);
        CharacterLearningState committed = ReadLearning(db, expected.Id, transaction);
        var skillSwitch = ReadSkillSwitchInventory(db, expected.Id, transaction);
        if (expected.Learning.Initialized)
            RecordReturningEvent(db, transaction, owner.Account, expected.Level, "skill setting");
        transaction.Commit();
        return expected with
        {
            Revision = expected.Revision + 1,
            Skills = skills,
            Learning = committed,
            SkillSwitchInventory = skillSwitch
        };
    });

    private static CharacterSkill[] WriteCanonicalSkills(SqliteConnection db, SqliteTransaction transaction, ushort id, CharacterLearningState learning)
    {
        CharacterSkill[] skills = learning.Trees.Single(tree => tree.Context == learning.ActiveContext).Skills
            .Select(skill => new CharacterSkill(skill.Id, skill.Level)).OrderBy(skill => skill.Id).ToArray();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", id);
        command.CommandText = "DELETE FROM character_skills WHERE character_id=$id";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO character_skills(character_id,skill_id,level) VALUES($id,$skill,$level)";
        command.Parameters.AddWithValue("$skill", 0);
        command.Parameters.AddWithValue("$level", 0);
        foreach (var skill in skills)
        {
            command.Parameters["$skill"].Value = skill.Id;
            command.Parameters["$level"].Value = skill.Level;
            command.ExecuteNonQuery();
        }
        return skills;
    }

    private static bool SameLearning(CharacterLearningState current, CharacterLearningState expected) =>
        current.Experience == expected.Experience && SameLearningSkills(current, expected);

    // 经验存于characters；只有学习内容变化才需要写两树及主树投影。
    private static bool SameLearningSkills(CharacterLearningState current, CharacterLearningState expected) =>
        current.SelectedTree == expected.SelectedTree && current.BonusSp == expected.BonusSp && current.BonusTp == expected.BonusTp &&
        current.ExpertContractExpiresAt == expected.ExpertContractExpiresAt && current.Trees.Count == expected.Trees.Count &&
        current.Trees.OrderBy(tree => tree.Context).Zip(expected.Trees.OrderBy(tree => tree.Context)).All(pair =>
            pair.First.SameCombos(pair.Second) && pair.First.Context == pair.Second.Context && pair.First.Sp == pair.Second.Sp && pair.First.Tp == pair.Second.Tp &&
            pair.First.Skills.OrderBy(skill => skill.Slot).SequenceEqual(pair.Second.Skills.OrderBy(skill => skill.Slot)));


}
