using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ICharacterProficiencyEditor
{
    public Character SetProficiency(AccountOwners.Lease owner, Character expected, uint level)
    {
        if (level > ProficiencyCatalog.MaximumLevel)
            throw new InvalidDataException("荣誉等级范围0–289");
        return owner.Execute(() =>
        {
            // 存量缺失副本状态是未知，不能为编辑熟练度补造attempt/object key。
            var before = expected.DungeonState ?? throw new InvalidOperationException("角色副本状态缺失，需先核对存档后再编辑荣誉等级");
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.SetProficiency");
            using var tx = write.Transaction;
            var current = Require(db, tx, owner.Account, expected.Name);
            if (current.Id != expected.Id || current.Revision != expected.Revision || current.DungeonState != before)
                throw new InvalidOperationException("荣誉等级的角色身份或版本已变化，请刷新后重试");
            if (before.ProficiencyLevel == level && before.ProficiencyExperience == 0)
                return current;

            WriteProficiency(db, tx, owner.Account, current.Id,
                new(before.ProficiencyLevel, before.ProficiencyExperience), new(level, 0));
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=$id AND account=$account AND revision=$revision";
            command.Parameters.AddWithValue("$id", expected.Id);
            command.Parameters.AddWithValue("$account", owner.Account);
            command.Parameters.AddWithValue("$revision", expected.Revision);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("荣誉等级的角色版本已变化，请刷新后重试");
            var committed = Require(db, tx, owner.Account, expected.Name);
            tx.Commit();
            return committed;
        });
    }
}
