using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 调用方按原Create入口先验证NewCharacter；本参与者只写传入事务，提交后才可记录物品证明。
    internal Character CreateInTransaction(DbConnection db, DbTransaction transaction, AccountOwners.Lease owner, NewCharacter character)
    {
        CheckPvpPrivateCreation(db,transaction,owner.Account,character);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT slot FROM characters WHERE account=@account ORDER BY slot";
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        var occupied = new bool[ReadAccountWallet(db, owner.Account, transaction).CharacterSlotCapacity];
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                occupied[reader.GetInt32(0)] = true;
        // 删除不改变其他角色的槽位；连续建角必须复用真正的空槽。
        int slot = Array.FindIndex(occupied, value => !value);
        if (slot < 0)
            throw new InvalidDataException("Character slots full");
        ushort id = InsertDirectory(db, transaction, owner.Account, slot, character);
        var activeQuests = character.ActiveMainQuests.Select(quest => quest with
        {
            AcceptanceId = quest.AcceptanceId == Guid.Empty ? Guid.NewGuid() : quest.AcceptanceId
        }).ToArray();
        InsertInitialProgress(db, transaction, id, character.CompletedQuests, character.Skills, activeQuests);

        WriteLearning(db, transaction, id, character.InitialLearning);
        CreateDungeonState(db, transaction, owner.Account, id, character.DungeonState);
        CreateTutorial(db, transaction, owner.Account, id, character.Tutorial);
        if (character.DungeonState is not null) CreateFatigue(db, transaction, owner.Account, id);
        // 新角色的初始经验不进冒险团；里程从当前有效位置起算，之后只累计本角色真实获得的经验。
        if (adventureCatalog is not null && growthCatalog is not null)
        {
            command.Parameters.Clear();
            DirectoryBind(command, "@id", id);
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            DirectoryBind(command, "@position", checked((long)EffectivePosition(character.Level, character.InitialLearning.Experience)));
            command.CommandText = db is SqliteConnection
                ? "INSERT INTO character_adventure_credits(character_id,account,baseline_experience,position_experience) VALUES(@id,@account,@position,@position) ON CONFLICT(character_id) DO NOTHING"
                : "INSERT INTO character_adventure_credits(character_id,account,baseline_experience,position_experience) SELECT @id,@account,@position,@position WHERE NOT EXISTS(SELECT 1 FROM character_adventure_credits WHERE character_id=@id)";
            command.ExecuteNonQuery();
        }
        var learning = ReadLearning(db, id, transaction);
        var fatigue = ReadFatigue(db, id, transaction);
        // 新角色尚无实体；读取同账号已有仓库后合入角色初始物品，不能重写共享资产。
        var before = ReadInventory(db, id, transaction) with { Gold = 0 };
        var initial = character.Inventory with { AccountWallet = before.AccountWallet, AccountCargo = before.AccountCargo,
            AccountSkins = before.AccountSkins,
            ShopPurchases = before.ShopPurchases, EpicPieces = before.EpicPieces, Items = character.Inventory.Items.AddRange(before.Items) };
        var plan = new InventoryPlan(before, initial, "character_starter");
        var inventory = WriteInventory(db, transaction, owner, id, plan, initial);
        WriteItemMakingSkills(db, transaction, id, owner.Account, plan);
        WriteKnightShieldDeck(db, transaction, owner.Account, id, inventory.ShieldDeck);
        WritePrivilegeService(db, transaction, owner.Account, id, inventory.PrivilegeService);
        inventory = WriteWallet(db, transaction, owner, id, plan, inventory);
        inventory = WriteCargo(db, transaction, owner, id, plan, inventory);
        WritePvpPrivateCreation(db,transaction,owner.Account,id,character);
        var accountQuests = ReadAccountQuests(db, id, transaction);
        return new Character(id, checked((ushort)slot), character.Name, 0, character.Position, character.Return)
        {
            PvpPrivate = character.PvpPrivateCreation is {} privateCreation ? new(privateCreation.RecreateDays) : null,
            Job = character.Job,
            GrowType = character.GrowType,
            Level = character.Level,
            EquipmentSlotFlags = character.EquipmentSlotFlags,
            AcceptedStoryLevel = character.AcceptedStoryLevel,
            CompletedQuests = [.. character.CompletedQuests],
            AccountCompletedQuests = accountQuests.Completed,
            AccountQuestAnswers = accountQuests.Answers,
            AccountQuestDailyClaims = accountQuests.Daily,
            Skills = [.. character.Skills],
            ActiveMainQuests = activeQuests,
            Learning = learning,
            Inventory = inventory,
            DungeonState = character.DungeonState,
            Fatigue = fatigue
        };
    }
}
