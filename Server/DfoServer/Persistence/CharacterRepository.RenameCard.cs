using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ICharacterRenameCardStore
{
    public Character? ActivateRenameCard(AccountOwners.Lease owner, Character expected, InventoryPlan inventory) => owner.Execute(() =>
    {
        if (inventory.Reason != "character_rename_card" || !ReferenceEquals(inventory.Before, expected.Inventory) ||
            inventory.ChangedSlots is not [var slot] || slot.List != InventoryListType.Main ||
            expected.Inventory.Find(slot) is not { Uid: > 0, Core: { Kind: ItemKind.Consumable, Count: > 0, EquipmentLockId: 0 } } source ||
            inventory.After.Find(slot) != (source.Core.Count == 1 ? null : source with { Core = source.Core with { Value = source.Core.Value - 1 } }) ||
            inventory.ChangedCurrencies.Length != 0 || !inventory.OverflowItems.IsEmpty)
            throw new InvalidDataException("角色更名卡必须仅消费指定Main源一件");
        var expectedItems = source.Core.Count == 1 ? expected.Inventory.Items.Remove(source) :
            expected.Inventory.Items.Replace(source, source with { Core = source.Core with { Value = source.Core.Value - 1 } });
        // 冷却和日次数由资源消费计划携带，其余资产不得跟随更名资格改变。
        if (!inventory.After.Items.SequenceEqual(expectedItems) || inventory.CharacterPrecondition is null ||
            inventory.After with { Items = expected.Inventory.Items, ConsumableStates = expected.Inventory.ConsumableStates,
                DailyBoosterUses = expected.Inventory.DailyBoosterUses } != expected.Inventory ||
            inventory.ExpBonus is not null || inventory.EquipmentSlotFlagsAfter is not null || inventory.UnlockSkillTree ||
            inventory.GuildHongbaoPurchase is not null || !inventory.AccountRefillClaims.IsEmpty ||
            !inventory.DailyItemMails.IsEmpty || !inventory.ResetItemIds.IsEmpty)
            throw new InvalidDataException("更名资格不能携带额外资产变化");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ActivateRenameCard");
        using var tx = write.Transaction;

        var result = ActivateRenameCardInTransaction(db, tx, out bool commit, owner, expected, inventory);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character? ActivateRenameCardInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, InventoryPlan inventory)
    {
        commit = false;
        if (inventory.Reason != "character_rename_card" || !ReferenceEquals(inventory.Before, expected.Inventory) ||
            inventory.ChangedSlots is not [var slot] || slot.List != InventoryListType.Main ||
            expected.Inventory.Find(slot) is not { Uid: > 0, Core: { Kind: ItemKind.Consumable, Count: > 0, EquipmentLockId: 0 } } source ||
            inventory.After.Find(slot) != (source.Core.Count == 1 ? null : source with { Core = source.Core with { Value = source.Core.Value - 1 } }) ||
            inventory.ChangedCurrencies.Length != 0 || !inventory.OverflowItems.IsEmpty)
            throw new InvalidDataException("角色更名卡必须仅消费指定Main源一件");
        var expectedItems = source.Core.Count == 1 ? expected.Inventory.Items.Remove(source) :
            expected.Inventory.Items.Replace(source, source with { Core = source.Core with { Value = source.Core.Value - 1 } });
        // 冷却和日次数由资源消费计划携带，其余资产不得跟随更名资格改变。
        if (!inventory.After.Items.SequenceEqual(expectedItems) || inventory.CharacterPrecondition is null ||
            inventory.After with { Items = expected.Inventory.Items, ConsumableStates = expected.Inventory.ConsumableStates,
                DailyBoosterUses = expected.Inventory.DailyBoosterUses } != expected.Inventory ||
            inventory.ExpBonus is not null || inventory.EquipmentSlotFlagsAfter is not null || inventory.UnlockSkillTree ||
            inventory.GuildHongbaoPurchase is not null || !inventory.AccountRefillClaims.IsEmpty ||
            !inventory.DailyItemMails.IsEmpty || !inventory.ResetItemIds.IsEmpty)
            throw new InvalidDataException("更名资格不能携带额外资产变化");
        if (!CharacterRenameCard.AllowsMarriage(ReadMarriage(db, tx, expected.Id))) return null;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@uid", source.Uid);
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM character_rename_pending WHERE character_id=@id)";
        if (Convert.ToInt64(command.ExecuteScalar()) == 1) return null;
        var committed = CommitInventoryInTransaction(db, tx, owner, expected, inventory);
        command.CommandText = "INSERT INTO character_rename_pending(character_id,account,source_uid) VALUES(@id,@account,@uid)";
        command.ExecuteNonQuery();
        commit = true;
        return committed;
    }

    public CharacterRenameFailure CompleteRenameCard(AccountOwners.Lease owner, Character expected, string newName) => owner.Execute(() =>
    {
        if (!CharacterName.IsValid(newName)) return CharacterRenameFailure.InvalidName;
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CompleteRenameCard");
        using var tx = write.Transaction;

        var result = CompleteRenameCardInTransaction(db, tx, out bool commit, owner, expected, newName);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal CharacterRenameFailure CompleteRenameCardInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, string newName)
    {
        commit = false;
        if (!CharacterName.IsValid(newName)) return CharacterRenameFailure.InvalidName;
        if (!CharacterRenameCard.AllowsMarriage(ReadMarriage(db, tx, expected.Id))) return CharacterRenameFailure.Unavailable;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@old", expected.Name);
        GuildBind(command, "@new", newName);
        GuildBind(command, "@revision", expected.Revision);
        command.CommandText = db is SqliteConnection ? "SELECT EXISTS(SELECT 1 FROM characters WHERE name=@new)" : "SELECT EXISTS(SELECT 1 FROM characters WHERE __r95_name_key=" + CharacterDirectorySchema.NameKey("@new") + ")";
        if (Convert.ToInt64(command.ExecuteScalar()) == 1) return CharacterRenameFailure.Duplicate;
        command.CommandText = db is SqliteConnection ? """
            UPDATE characters SET name=@new,revision=revision+1
            WHERE id=@id AND account=@account AND name=@old AND revision=@revision
              AND EXISTS(SELECT 1 FROM character_rename_pending p WHERE p.character_id=@id AND p.account=@account)
            """ : "UPDATE characters SET name=@new,revision=revision+1 WHERE id=@id AND account=@account AND __r95_name_key=" + CharacterDirectorySchema.NameKey("@old") + " AND revision=@revision AND EXISTS(SELECT 1 FROM character_rename_pending p WHERE p.character_id=@id AND p.account=@account)";
        try
        {
            if (command.ExecuteNonQuery() != 1) return CharacterRenameFailure.Unavailable;
        }
        catch (DbException error) when (error is SqliteException { SqliteExtendedErrorCode: 2067 } || error is MySqlConnector.MySqlException { Number: 1062 })
        {
            return CharacterRenameFailure.Duplicate;
        }
        command.CommandText = "UPDATE auction_listings SET seller_name=@new WHERE seller_character_id=@id";
        command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM character_rename_pending WHERE character_id=@id AND account=@account";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("角色更名资格已变化");
        RecordFormerName(db, tx, owner, expected, newName);
        commit = true;
        return CharacterRenameFailure.None;
    }
}
