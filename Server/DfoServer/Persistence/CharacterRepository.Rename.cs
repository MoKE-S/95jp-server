using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ICharacterRenamer
{
    // GM 改名同事务保存曾用名并更新拍卖行冗余卖家名；邮件等历史快照保持原样。
    // 同一事务内校验 revision，被占用的名字以 InvalidDataException 返回，不改任何数据。
    public Character Rename(AccountOwners.Lease owner, Character expected, string newName) => owner.Execute(() =>
    {
        if (!CharacterName.IsValid(newName)) throw new InvalidDataException("新角色名无效");
        using (var db = database.Open())
        using (var write = database.BeginWrite(db, "CharacterRepository.Rename"))
        using (var tx = write.Transaction)
        {
            RenameInTransaction(db, tx, owner, expected, newName);
            tx.Commit();
        }
        return LoadCharacter(owner, expected.Slot);
    });

    internal Character RenameInTransaction(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, Character expected, string newName)
    {
        if (!CharacterName.IsValid(newName)) throw new InvalidDataException("新角色名无效");
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@id", expected.Id); GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@old", expected.Name); GuildBind(command, "@new", newName); GuildBind(command, "@revision", expected.Revision);
        command.CommandText = db is SqliteConnection
            ? "UPDATE characters SET name=@new,revision=revision+1 WHERE id=@id AND account=@account AND name=@old AND revision=@revision"
            : "UPDATE characters SET name=@new,revision=revision+1 WHERE id=@id AND account=@account AND __r95_name_key=" + CharacterDirectorySchema.NameKey("@old") + " AND revision=@revision";
        int changed;
        try { changed = command.ExecuteNonQuery(); }
        catch (DbException error) when (GuildConstraint(error)) { throw new InvalidDataException("角色名已被占用"); }
        if (changed != 1) throw new InvalidOperationException("角色 revision 或名称已变化，请重试");
        command.CommandText = "UPDATE auction_listings SET seller_name=@new WHERE seller_character_id=@id";
        command.ExecuteNonQuery();
        RecordFormerName(db, tx, owner, expected, newName);
        return Require(db, tx, owner.Account, newName);
    }
}
