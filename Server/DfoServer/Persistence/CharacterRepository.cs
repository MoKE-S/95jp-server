using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auction;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Towns;
using Microsoft.Data.Sqlite;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;

namespace DfoServer.Persistence;

// 领域存储合同的实现集中在本仓储（邮件、拍卖行挂牌）：它们都要与角色资产共用同一个写事务，
// 因此按合同声明的形状实现，而不是让每个模块各自持有第二个仓储实例（那会变成互相构造）。
// 资源目录由 Runtime 装配后注入：冒险团经验账本与角色成长需要同一份等级经验表与倍率。
internal sealed partial class CharacterRepository(AccountDatabase database, DfoServer.GameWorld.Quests.QuestCatalog? quests = null,
    DfoServer.GameWorld.Adventure.AdventureCatalog? adventureCatalog = null,
    DfoServer.GameWorld.Characters.CharacterGrowthCatalog? growthCatalog = null, int guildDungeonMileage = 0,
    Func<DfoServer.GameWorld.Items.CashShopPromotionCatalog>? promotions = null, TimeProvider? promotionClock = null,
    Func<IDisposable>? promotionCommitLease = null, DfoServer.GameWorld.Items.ItemCatalog? rewardItems = null,
    DfoServer.GameWorld.Items.EpicCollectionCatalog? epicCollection = null)
    : ICharacterRepository, DfoServer.Game.Mailbox.IMailboxStore, IAuctionListingStore, DfoServer.Game.Creatures.ICreatureTransportStore,
      DfoServer.Game.Inventory.Services.IEquipmentTransportStore,
      DfoServer.Game.CashShopPromotions.ICashShopPromotionStore, DfoServer.Game.BattlePass.IBattlePassStore
{
    internal CharacterRepository(string path, DfoServer.GameWorld.Quests.QuestCatalog? quests = null,
        DfoServer.GameWorld.Adventure.AdventureCatalog? adventureCatalog = null,
        DfoServer.GameWorld.Characters.CharacterGrowthCatalog? growthCatalog = null, int guildDungeonMileage = 0,
        Func<DfoServer.GameWorld.Items.CashShopPromotionCatalog>? promotions = null, TimeProvider? promotionClock = null,
        Func<IDisposable>? promotionCommitLease = null, DfoServer.GameWorld.Items.ItemCatalog? rewardItems = null,
        DfoServer.GameWorld.Items.EpicCollectionCatalog? epicCollection = null)
        : this(new SqliteAccountDatabase(path), quests, adventureCatalog, growthCatalog, guildDungeonMileage,
            promotions, promotionClock, promotionCommitLease, rewardItems, epicCollection) { }
    // 写闸门排队期间期限仍在走。注入时钟只能把观察时刻推晚，调用方记下的旧时刻不能延长截止。
    long ObservedUnixSeconds(long captured = 0) => Math.Max(captured, Math.Max(
        DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        (promotionClock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds()));
    public DfoServer.GameWorld.Adventure.AdventureCatalog? AdventureCatalog => adventureCatalog;
    public FatigueBatteryCatalog? FatigueBatteryCatalog => growthCatalog?.FatigueBattery;
    public DfoServer.Game.Raids.RaidLimitSettings RaidLimits { get; } = new();
    public Character[] List(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var transaction = AccountDatabase.ReadSnapshot(db);
        var rows = ListDirectory(db, transaction, owner.Account);
        if (rows.Length == 0)
            return [];
        var shared = ReadAccountInventory(db, owner.Account, transaction);
        var accountQuests = ReadAccountQuests(db, rows[0].Id, transaction);
        return rows.Select(character => ReadProgress(db, character, transaction, shared, accountQuests)).ToArray();
    });
    public bool NameExists(string name)
    {
        using var db = database.Open();
        return DirectoryNameExists(db, null, name);
    }
    public Character Create(AccountOwners.Lease owner, NewCharacter character) => owner.Execute(() =>
    {
        character.Validate();
        if (!character.Inventory.DailyBoosterUses.IsEmpty)
            throw new InvalidDataException("新角色不能携带历史每日礼盒次数");
        if (!character.Inventory.Skins.Same(SkinStorageState.Empty))
            throw new InvalidDataException("新角色不能携带历史武器外观所有权");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.Create");
        using var transaction = write.Transaction;
        var created = CreateInTransaction(db, transaction, owner, character);
        var itemRead = ReadInventoryItemRevision(db, transaction, owner.Account, created.Id);
        transaction.Commit();
        RememberInventoryItems(created.Inventory, itemRead);
        return created;
    });
    public Character Save(AccountOwners.Lease owner, Character expected, Location position, Location? returnPoint, InventoryPlan? inventory = null) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.Save");
        using var transaction = write.Transaction;
        var result = SaveInTransaction(db, transaction, owner, expected, position, returnPoint, inventory);
        transaction.Commit();
        return result;
    });

    internal Character SaveInTransaction(DbConnection db, DbTransaction transaction, AccountOwners.Lease owner,
        Character expected, Location position, Location? returnPoint, InventoryPlan? inventory)
    {
        if (inventory is not null) expected = CommitInventoryInTransaction(db, transaction, owner, expected, inventory);
        if (position.Town == 101)
        {
            var relationship = ReadMarriage(db, transaction, expected.Id);
            if (position.Area != 0 || relationship is not { State: 4 } || relationship.Id != expected.Marriage?.Id)
                throw new InvalidOperationException("婚房位置保存需要当前有效婚姻");
            expected = expected with { Marriage = relationship };
        }
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE characters SET revision=revision+1,town=@town,area=@area,x=@x,y=@y,direction=@direction,
              return_town=@rtown,return_area=@rarea,return_x=@rx,return_y=@ry,return_direction=@rdirection
            WHERE id=@id AND account=@account AND revision=@revision;
            """;
        DirectoryBind(command, "@id", expected.Id);
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@revision", expected.Revision);
        Bind(command, "", position);
        Bind(command, "r", returnPoint);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Character revision or owner changed");
        return expected with
        {
            Revision = expected.Revision + 1,
            Position = position,
            Return = returnPoint
        };
    }
    static void Bind(SqliteCommand command, string prefix, Location? position)
    {
        void Add(string key, object? value) => command.Parameters.AddWithValue("$" + prefix + key, value ?? DBNull.Value);
        Add("town", position?.Town);
        Add("area", position?.Area);
        Add("x", position?.X);
        Add("y", position?.Y);
        Add("direction", position?.Direction);
    }

    static Character Read(System.Data.Common.DbDataReader reader) => new(
        Id: checked((ushort)reader.GetInt32(0)),
        Slot: checked((ushort)reader.GetInt32(2)),
        Name: DirectoryName(reader, 3),
        Revision: reader.GetInt64(4),
        Position: new(
            (byte)reader.GetInt32(5),
            (byte)reader.GetInt32(6),
            (ushort)reader.GetInt32(7),
            (ushort)reader.GetInt32(8),
            (byte)reader.GetInt32(9)),
        Return: reader.IsDBNull(10) ? null : new(
            (byte)reader.GetInt32(10),
            (byte)reader.GetInt32(11),
            (ushort)reader.GetInt32(12),
            (ushort)reader.GetInt32(13),
            (byte)reader.GetInt32(14)))
    {
        Job = checked((byte)reader.GetInt32(15)),
        GrowType = checked((byte)reader.GetInt32(16)),
        Level = checked((byte)reader.GetInt32(17)),
        AcceptedStoryLevel = checked((uint)reader.GetInt32(18)),
        QuestCycleDay = reader.GetInt32(reader.GetOrdinal("quest_cycle_day")),
        EquipmentSlotFlags = checked((byte)reader.GetInt32(reader.GetOrdinal("equipment_slot_flags"))),
        Emotion = checked((ushort)reader.GetInt32(reader.GetOrdinal("emotion"))),
        CloneTitleItemId = checked((uint)reader.GetInt64(reader.GetOrdinal("clone_title_item_id"))),
        BlacklistCount = reader.GetInt32(reader.GetOrdinal("blacklist_count"))
    };
    internal static Character ReadProgress(DbConnection db, Character character, DbTransaction? transaction = null, AccountInventory? shared = null,
        (int[] Completed, System.Collections.Immutable.ImmutableDictionary<int,int> Daily, System.Collections.Immutable.ImmutableDictionary<int,byte> Answers)? accountQuests = null,
        InventorySnapshot? reuseInventory = null, InventorySnapshot? loadedInventory = null)
    {
        character = ReadQuestProgress(db, character, transaction, accountQuests);
        using var query = db.CreateCommand();
        query.Transaction = transaction;
        DirectoryBind(query, "@id", character.Id);
        query.CommandText = """
            SELECT COALESCE(g.game_options,a.game_options) FROM characters c
            LEFT JOIN character_game_settings g ON g.character_id=c.id AND g.account=c.account
            LEFT JOIN account_client_settings a ON a.account=c.account
            WHERE c.id=@id
            """;
        byte flags = DfoServer.Game.Settings.ClientSettingsRules.VisibilityFlags(
            query.ExecuteScalar() is byte[] options ? [.. options] : default);
        var expBonus = ReadExpBonus(db, character.Id, transaction);
        var expertJob = ReadExpertJob(db, character.Id, transaction);
        var expertMeta = ReadExpertMeta(db, character.Id, transaction);
        return character with
        {
            VisibilityFlags = flags,
            Skills = ReadCharacterSkills(db, character.Id, transaction),
            Guild = ReadGuildMembership(db, character.Id, transaction),
            Marriage = ReadMarriage(db, transaction, character.Id),
            ActiveMainQuests = ReadActiveMainQuests(db, character.Id, transaction),
            Learning = ReadLearning(db, character.Id, transaction),
            PermanentStats = ReadPermanentStats(db, character.Id, transaction),
            Inventory = loadedInventory ?? ReadInventory(db, character.Id, transaction, shared, reuseInventory),
            SkillSwitchInventory = ReadSkillSwitchInventory(db, character.Id, transaction),
            DungeonState = ReadDungeonState(db, character.Id, transaction),
            Tutorial = ReadTutorial(db, character.Id, transaction),
            Fatigue = ReadFatigue(db, character.Id, transaction),
            TeleportCooldowns = ReadTeleportCooldowns(db, character.Id, transaction),
            ExpBonusUntil = expBonus.Until,
            ExpBonusPermille = expBonus.Permille,
            ExpertJobType = expertJob.Type,
            ExpertJobExperience = expertJob.Experience,
            ExpertJobRecipes = expertJob.Recipes,
            ExpertGiveUpState = expertMeta.GiveUpState,
            ExpertMachineGrade = expertMeta.Grade,
            ExpertMachineEndurance = expertMeta.Endurance,
            TitleProgress = ReadTitleProgress(db, character.Id, transaction),
            TitleSections = ReadTitleSections(db, character.Id, transaction),
            CollectBox = ReadCollectBox(db, character.Id, transaction),
            EpicProduction = ReadEpicProduction(db, character.Id, transaction),
            EpicWishes = ReadEpicWish(db, character.Id, transaction),
            PvpTrainingSkills = ReadPvpTrainingSkills(db,character.Id,transaction),
            PvpPrivate = ReadPvpPrivate(db,character.Id,transaction)
        };
    }


}
