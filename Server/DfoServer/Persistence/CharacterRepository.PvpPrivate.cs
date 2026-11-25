using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static PvpPrivateCharacterState? ReadPvpPrivate(DbConnection db,ushort id,DbTransaction? transaction)
    {
        using var command=db.CreateCommand();command.Transaction=transaction;
        command.CommandText="SELECT recreate_days FROM account_pvp_private_characters WHERE character_id=@id";
        DirectoryBind(command, "@id",id);
        return command.ExecuteScalar() is long days ? new(checked((int)days)) : null;
    }

    public bool CanCreatePvpPrivate(AccountOwners.Lease owner,byte job,byte grow,PvpPrivateCharacterCreation creation)=>owner.Execute(()=>
    {
        creation.Validate();
        if(job>15 || grow>5) return false;
        using var db=database.Open();

        var result = CanCreatePvpPrivateInTransaction(db, null, owner, job, grow, creation);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool CanCreatePvpPrivateInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner, byte job, byte grow, PvpPrivateCharacterCreation creation)
    {
        creation.Validate();
        if(job>15 || grow>5) return false;
        try {CheckPvpPrivateCreation(db,tx,owner.Account,job,grow,creation);return true;}
        catch(InvalidOperationException) {return false;}
    }

    static void CheckPvpPrivateCreation(DbConnection db,DbTransaction transaction,string account,NewCharacter character)
    {
        if(character.PvpPrivateCreation is {} creation) CheckPvpPrivateCreation(db,transaction,account,character.Job,(byte)(character.GrowType&15),creation);
    }
    static void CheckPvpPrivateCreation(DbConnection db,DbTransaction? transaction,string account,byte job,byte grow,PvpPrivateCharacterCreation creation)
    {
        using var command=db.CreateCommand();command.Transaction=transaction;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@level",creation.AccountLevelRequirement);
        command.CommandText="""
            SELECT EXISTS(SELECT 1 FROM characters c WHERE c.account=@account AND c.level>=@level
              AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id))
            """;
        if(Convert.ToInt64(command.ExecuteScalar()) != 1) throw new InvalidOperationException("账号没有满足等级的普通角色");
        DirectoryBind(command, "@job",job);
        DirectoryBind(command, "@grow",grow);
        command.CommandText="SELECT character_id,blocked_until FROM account_pvp_private_characters WHERE account=@account AND job=@job AND grow_type=@grow";
        using var reader=command.ExecuteReader();
        if(reader.Read() && (!reader.IsDBNull(0) || reader.GetInt64(1)>creation.CreatedAtUnix))
            throw new InvalidOperationException("同转职专用角色已存在或尚在删除冷却");
    }

    static void WritePvpPrivateCreation(DbConnection db,DbTransaction transaction,string account,ushort id,NewCharacter character)
    {
        if(character.PvpPrivateCreation is not {} creation) return;
        using var command=db.CreateCommand();command.Transaction=transaction;
        command.CommandText=(db is SqliteConnection ? """
            INSERT INTO account_pvp_private_characters(account,job,grow_type,character_id,blocked_until,recreate_days)
            VALUES(@account,@job,@grow,@id,0,@days)
            ON CONFLICT(account,job,grow_type) DO UPDATE SET character_id=excluded.character_id,
                blocked_until=0,recreate_days=excluded.recreate_days
            WHERE account_pvp_private_characters.character_id IS NULL AND account_pvp_private_characters.blocked_until<=@now
            """ : "UPDATE account_pvp_private_characters SET character_id=@id, blocked_until=0,recreate_days=@days WHERE account=@account AND job=@job AND grow_type=@grow AND (account_pvp_private_characters.character_id IS NULL AND account_pvp_private_characters.blocked_until<=@now); INSERT INTO account_pvp_private_characters(account,job,grow_type,character_id,blocked_until,recreate_days) SELECT @account,@job,@grow,@id,0,@days WHERE NOT EXISTS(SELECT 1 FROM account_pvp_private_characters WHERE account=@account AND job=@job AND grow_type=@grow)");
        DirectoryBind(command, "@account", DirectoryText(db, account));DirectoryBind(command, "@job",character.Job);
        DirectoryBind(command, "@grow",character.GrowType&15);DirectoryBind(command, "@id",id);
        DirectoryBind(command, "@days",creation.RecreateDays);DirectoryBind(command, "@now",creation.CreatedAtUnix);
        if(command.ExecuteNonQuery()!=1) throw new InvalidOperationException("专用角色创建资格已经变化");
    }

    public Character ConvertPvpPrivateToNormal(AccountOwners.Lease owner, Character expected,
        DfoServer.Game.Inventory.Models.InventoryPlan? stripInventory = null, long? utcSeconds = null) => owner.Execute(() =>
    {
        if (!expected.IsPvpPrivate)
            throw new InvalidOperationException("非决斗专用角色不可转换");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ConvertPvpPrivateToNormal");
        using var tx = write.Transaction;

        var result = ConvertPvpPrivateToNormalInTransaction(db, tx, out bool commit, owner, expected, stripInventory, utcSeconds);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character ConvertPvpPrivateToNormalInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected,
        DfoServer.Game.Inventory.Models.InventoryPlan? stripInventory = null, long? utcSeconds = null)
    {
        commit = false;
        if (!expected.IsPvpPrivate)
            throw new InvalidOperationException("非决斗专用角色不可转换");
        if (stripInventory is not null && (!ReferenceEquals(stripInventory.Before, expected.Inventory) ||
            stripInventory.Reason != "pvp_private_convert_strip" || stripInventory.ChangedCurrencies.Length != 0 ||
            !stripInventory.OverflowItems.IsEmpty ||
            stripInventory.After with { Items = expected.Inventory.Items } != expected.Inventory ||
            !stripInventory.After.Items.All(expected.Inventory.Items.Contains)))
            throw new InvalidDataException("决斗专用角色转普通清理规划无效");
        long now = utcSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        GuildBind(cmd, "@account", owner.Account);
        GuildBind(cmd, "@id", expected.Id);
        GuildBind(cmd, "@rev", expected.Revision);
        GuildBind(cmd, "@now", now);
        cmd.CommandText = "UPDATE account_pvp_private_characters SET blocked_until=@now+recreate_days*86400,character_id=NULL WHERE account=@account AND character_id=@id";
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("决斗专用角色身份不存在或已转换");
        cmd.Parameters.RemoveAt("@now");
        Character converted;
        if (stripInventory is { Changed: true })
        {
            converted = CommitInventoryInTransaction(db, tx, owner, expected, stripInventory) with { PvpPrivate = null };
        }
        else
        {
            cmd.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@rev";
            if (cmd.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("角色版本不匹配");
            converted = expected with { PvpPrivate = null, Revision = checked(expected.Revision + 1) };
        }
        commit = true;
        return converted;
    }
}
