using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Guild;
using DfoServer.Game.Adventure;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Characters;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    Character ReadDungeonGrowthCharacter(DbConnection db, DbTransaction tx, string account,
        Character expected, QuestDropPlan? drops)
    {
        // 命中掉落声明但未中奖/已满上限也依赖库存；寻物任务会在击杀末尾按实时持有量刷新。
        // 保守回退原完整读取，不让空奖励或同revision的工具修改绕过资产前提。
        if (drops is { ReadsInventory: true } || drops?.Inventory.Changed == true ||
            drops is not null && quests is not null && expected.ActiveMainQuests.Any(active =>
                quests.TryGet(active.QuestId, out var quest) && quest.Condition is "[seeking]" or "[seek n meet npc]"))
            return Require(db, tx, account, expected.Name, expected.Inventory);

        using var query = db.CreateCommand();
        query.Transaction = tx;
        DirectoryBind(query, "@account", DirectoryText(db, account));
        DirectoryBind(query, "@name", DirectoryText(db, expected.Name));
        query.CommandText = db is SqliteConnection ? """
            SELECT c.*,COALESCE(w.revision,0) AS wallet_revision,COALESCE(a.revision,0) AS cargo_revision,
              COALESCE(e.revision,0) AS epic_revision,COALESCE(a.inventory_items_revision,0) AS account_items_revision
            FROM characters c LEFT JOIN account_wallets w ON w.account=c.account
            LEFT JOIN account_cargo a ON a.account=c.account LEFT JOIN account_epic_books e ON e.account=c.account
            WHERE c.account=@account AND c.name=@name
            """ : """
            SELECT c.*,COALESCE(w.revision,0) AS wallet_revision,COALESCE(a.revision,0) AS cargo_revision,
              COALESCE(e.revision,0) AS epic_revision,COALESCE(a.inventory_items_revision,0) AS account_items_revision
            FROM characters c LEFT JOIN account_wallets w ON w.account=c.account
            LEFT JOIN account_cargo a ON a.account=c.account LEFT JOIN account_epic_books e ON e.account=c.account
            WHERE c.account=@account AND c.__r95_name_key=
            """ + CharacterDirectorySchema.NameKey("@name");
        Character stored;
        bool reload;
        using (var reader = query.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidDataException("角色不存在");
            stored = Read(reader);
            long Value(string name) => reader.GetInt64(reader.GetOrdinal(name));
            var inventory = expected.Inventory;
            // 正常角色资产写入推进角色revision，共享资产另有账号版本。任一不符都读实际状态再复验。
            reload = stored.Id != expected.Id || stored.Revision != expected.Revision ||
                !CanReuseInventoryItems(inventory, new(InventoryDatabaseIdentity(db), account, expected.Id,
                    Value("inventory_items_revision"), Value("account_items_revision"))) ||
                Value("wallet_revision") != inventory.AccountWallet.Revision ||
                Value("cargo_revision") != inventory.AccountCargo.Revision || Value("epic_revision") != inventory.EpicPieces.Revision ||
                Value("gold") != inventory.Gold || Value("revive_coins") != inventory.ReviveCoins ||
                Value("win_points") != inventory.WinPoints || Value("gold_carry_limit") != inventory.GoldCarryLimit ||
                Value("auction_gold_limit") != inventory.AuctionGoldLimit || Value("inventory_expansion") != inventory.Expansion ||
                Value("avatar_expansion") != inventory.AvatarExpansion || Value("cargo_capacity") != inventory.CargoCapacity ||
                Value("stamina_until") != inventory.StaminaUntil || stored.EquipmentSlotFlags != expected.EquipmentSlotFlags;
        }
        if (reload) return Require(db, tx, account, expected.Name, expected.Inventory);

        // 标记和实际读取证明一致时沿用原物品；GM进度不保证推进revision，相关前提仍逐项实读。
        var current = expected with
        {
            Slot = stored.Slot, Name = stored.Name, Position = stored.Position, Return = stored.Return,
            Job = stored.Job, GrowType = stored.GrowType, Level = stored.Level,
            AcceptedStoryLevel = stored.AcceptedStoryLevel, QuestCycleDay = stored.QuestCycleDay,
            Emotion = stored.Emotion, CloneTitleItemId = stored.CloneTitleItemId, BlacklistCount = stored.BlacklistCount,
            Learning = ReadLearning(db, expected.Id, tx), Skills = ReadCharacterSkills(db, expected.Id, tx),
            ActiveMainQuests = ReadActiveMainQuests(db, expected.Id, tx), DungeonState = ReadDungeonState(db, expected.Id, tx),
            // 公会可由其他成员改变，不能用本角色revision证明其未变；此处保留单成员查询。
            Guild = ReadGuildMembership(db, expected.Id, tx)
        };
        return ReadQuestProgress(db, current, tx);
    }

    sealed record MariaGrowthPreflight(Character? Character, bool Duplicate, uint Gained,
        uint ProficiencyGained, ExperienceBonuses? Bonuses, MariaGrowthBatchState? BatchState);

    static bool RequiresFullDungeonGrowthRead(Character expected, QuestDropPlan? drops,
        DfoServer.GameWorld.Quests.QuestCatalog? quests) => drops is { ReadsInventory: true } || drops?.Inventory.Changed == true ||
        drops is not null && quests is not null && expected.ActiveMainQuests.Any(active =>
            quests.TryGet(active.QuestId, out var quest) && quest.Condition is "[seeking]" or "[seek n meet npc]");

    MariaGrowthPreflight ReadMariaGrowthPreflight(MySqlConnection db, MySqlTransaction tx,
        AccountOwners.Lease owner, Character expected, PreparedDungeonDeath prepared,
        DungeonExperienceReward reward, QuestDropPlan? drops, long guildObservedAt)
    {
        var death = prepared.Death;
        var identity = death.Identity;
        using var batch = new MySqlBatch(db, tx);
        batch.BatchCommands.Add(new MySqlBatchCommand("""
            SELECT account,instance_id,quest_id,task_attempt,epoch,map_id,monster_key,combat_sequence,amount,
              rule_id,resource_source,monster_id,monster_level,before_experience,after_experience,proficiency_gain
            FROM character_dungeon_growth_receipts WHERE character_id=@id AND event_id=@event
            """)
        {
            Parameters = { new("@id", expected.Id), new("@event", death.EventId.ToString("N")) }
        });
        batch.BatchCommands.Add(GrowthReadCommand("""
            SELECT c.*,COALESCE(w.revision,0) AS wallet_revision,COALESCE(a.revision,0) AS cargo_revision,
              COALESCE(e.revision,0) AS epic_revision,COALESCE(a.inventory_items_revision,0) AS account_items_revision
            FROM characters c LEFT JOIN account_wallets w ON w.account=c.account
            LEFT JOIN account_cargo a ON a.account=c.account LEFT JOIN account_epic_books e ON e.account=c.account
            WHERE c.account=@account AND c.__r95_name_key=
            """ + CharacterDirectorySchema.NameKey("@name"),
            ("@account", DirectoryText(db, owner.Account)), ("@name", DirectoryText(db, expected.Name))));
        AddMariaLearningCommands(batch, expected.Id);
        batch.BatchCommands.Add(GrowthReadCommand("SELECT skill_id,level FROM character_skills WHERE character_id=@id ORDER BY skill_id", ("@id", expected.Id)));
        batch.BatchCommands.Add(GrowthReadCommand("SELECT slot,quest_id,condition_state,acceptance_id FROM character_active_main_quests WHERE character_id=@id ORDER BY slot", ("@id", expected.Id)));
        batch.BatchCommands.Add(GrowthReadCommand("""
            SELECT s.account,s.next_object_key,s.last_attempt,s.capsule_experience,s.proficiency_level,
              s.proficiency_experience,c.account,s.practice_day,s.practice_used FROM character_dungeon_state s
            JOIN characters c ON c.id=s.character_id WHERE s.character_id=@id
            """, ("@id", expected.Id)));
        batch.BatchCommands.Add(GrowthReadCommand("""
            SELECT g.guild_id,g.name,g.level,
                (SELECT count(*) FROM guild_members members WHERE members.guild_id=g.guild_id),
                c.name,g.notice,g.experience,g.created_at_unix,g.tier,g.guild_crystal,g.master_character_id,m.grade
            FROM guild_members m JOIN guilds g ON g.guild_id=m.guild_id
            JOIN characters c ON c.id=g.master_character_id WHERE m.character_id=@id
            """, ("@id", expected.Id)));
        batch.BatchCommands.Add(GrowthReadCommand("""
            SELECT mark,aura_mark,aura_frame FROM guild_appearance
            WHERE guild_id=(SELECT guild_id FROM guild_members WHERE character_id=@id)
            """, ("@id", expected.Id)));
        batch.BatchCommands.Add(GrowthReadCommand("SELECT quest_id,daily_period,answer FROM character_completed_quests WHERE character_id=@id ORDER BY quest_id", ("@id", expected.Id)));
        batch.BatchCommands.Add(GrowthReadCommand("SELECT q.quest_id,q.daily_period,q.answer FROM account_completed_quests q JOIN characters c ON c.account=q.account WHERE c.id=@id ORDER BY q.quest_id", ("@id", expected.Id)));
        batch.BatchCommands.Add(GrowthReadCommand("""
            SELECT 1 FROM guild_members m JOIN characters c ON c.id=m.character_id
            JOIN guild_benefits b ON b.guild_id=m.guild_id AND b.type=1
            WHERE m.character_id=@id AND c.account=@account AND m.guild_id=@guild AND m.joined_at_unix=@joined
              AND b.value>=@percent AND b.expires_unix>@now
            """, ("@id", expected.Id), ("@account", DirectoryText(db, owner.Account)),
            ("@guild", reward.Bonuses?.GuildEntitlement?.GuildId ?? 0),
            ("@joined", reward.Bonuses?.GuildEntitlement?.JoinedAtUnix ?? 0),
            ("@percent", reward.Bonuses?.GuildEntitlement?.Percent ?? 0), ("@now", guildObservedAt)));

        bool readAdventure = AdventureCreditEnabled;
        var battlePassPolicy = battlePassMissionPolicy;
        AddMariaGrowthAccountReads(batch, db, owner, expected, readAdventure, battlePassPolicy);

        using var reader = batch.ExecuteReader();
        bool duplicate = reader.Read();
        uint gained = 0, proficiencyGained = 0;
        if (duplicate)
        {
            if (DirectoryName(reader, 0) != owner.Account || DirectoryName(reader, 1) != identity.InstanceId.ToString("N") ||
                reader.GetInt64(2) != identity.QuestId || reader.GetInt64(3) != identity.TaskAttempt || reader.GetInt64(4) != identity.Epoch ||
                reader.GetInt64(5) != prepared.Result.Snapshot.CurrentMap.Id || reader.GetInt64(6) != death.MonsterKey ||
                reader.GetInt64(7) != death.CombatSequence || reader.GetInt64(8) != checked((long)reward.Amount) ||
                DirectoryName(reader, 9) != reward.RuleId || DirectoryName(reader, 10) != reward.ResourceSource ||
                reader.GetInt64(11) != reward.MonsterId || reader.GetInt64(12) != reward.MonsterLevel)
                throw new InvalidDataException("同一成长事件ID的来源或奖励被修改");
            gained = checked((uint)(reader.GetInt64(14) - reader.GetInt64(13)));
            proficiencyGained = checked((uint)reader.GetInt64(15));
            reader.Close();
            return new(null, true, gained, proficiencyGained, reward.Bonuses, null);
        }
        NextGrowthResult(reader);
        if (!reader.Read()) throw new InvalidDataException("角色不存在");
        var stored = Read(reader);
        long Value(string name) => reader.GetInt64(reader.GetOrdinal(name));
        var inventory = expected.Inventory;
        bool reload = stored.Id != expected.Id || stored.Revision != expected.Revision ||
            !CanReuseInventoryItems(inventory, new(InventoryDatabaseIdentity(db), owner.Account, expected.Id,
                Value("inventory_items_revision"), Value("account_items_revision"))) ||
            Value("wallet_revision") != inventory.AccountWallet.Revision || Value("cargo_revision") != inventory.AccountCargo.Revision ||
            Value("epic_revision") != inventory.EpicPieces.Revision || Value("gold") != inventory.Gold ||
            Value("revive_coins") != inventory.ReviveCoins || Value("win_points") != inventory.WinPoints ||
            Value("gold_carry_limit") != inventory.GoldCarryLimit || Value("auction_gold_limit") != inventory.AuctionGoldLimit ||
            Value("inventory_expansion") != inventory.Expansion || Value("avatar_expansion") != inventory.AvatarExpansion ||
            Value("cargo_capacity") != inventory.CargoCapacity || Value("stamina_until") != inventory.StaminaUntil ||
            stored.EquipmentSlotFlags != expected.EquipmentSlotFlags;
        if (reload)
        {
            reader.Close();
            return new(Require(db, tx, owner.Account, expected.Name, expected.Inventory), false, 0, 0,
                RevalidateGuildExperience(db, tx, owner.Account, expected.Id, reward.Bonuses, guildObservedAt), null);
        }

        NextGrowthResult(reader);
        var learning = ReadMariaLearningResults(reader);
        NextGrowthResult(reader);
        var skills = ReadGrowthSkills(reader);
        NextGrowthResult(reader);
        var active = ReadGrowthActiveQuests(reader);
        NextGrowthResult(reader);
        var dungeon = ReadGrowthDungeonState(reader);
        NextGrowthResult(reader);
        var guild = ReadGrowthGuild(reader, expected.Id);
        NextGrowthResult(reader);
        var appearance = reader.Read() ? new GuildAppearance(checked((uint)reader.GetInt64(0)),
            checked((uint)reader.GetInt64(1)), checked((uint)reader.GetInt64(2))) : new GuildAppearance();
        if (guild is not null) guild = guild with { Appearance = appearance };
        NextGrowthResult(reader);
        var completed = ReadGrowthAccountQuestRows(reader);
        NextGrowthResult(reader);
        var accountCompleted = ReadGrowthAccountQuestRows(reader);
        NextGrowthResult(reader);
        bool guildValid = reader.Read();
        ExperienceBonuses? bonuses = reward.Bonuses;
        if (bonuses?.GuildEntitlement is not null && !guildValid)
            bonuses = bonuses with { Parts = bonuses.Parts.Where(part => part.Source != ExperienceBonusSource.Guild).ToImmutableArray() };
        var batchState = ReadMariaGrowthBatchState(reader, db, owner, expected, readAdventure, battlePassPolicy);

        var current = expected with
        {
            Slot = stored.Slot, Name = stored.Name, Position = stored.Position, Return = stored.Return,
            Job = stored.Job, GrowType = stored.GrowType, Level = stored.Level,
            AcceptedStoryLevel = stored.AcceptedStoryLevel, QuestCycleDay = stored.QuestCycleDay,
            Emotion = stored.Emotion, CloneTitleItemId = stored.CloneTitleItemId, BlacklistCount = stored.BlacklistCount,
            Learning = learning, Skills = skills, ActiveMainQuests = active, DungeonState = dungeon, Guild = guild,
            CompletedQuests = completed.Completed, QuestDailyClaims = completed.Daily, QuestAnswers = completed.Answers,
            AccountCompletedQuests = accountCompleted.Completed, AccountQuestDailyClaims = accountCompleted.Daily,
            AccountQuestAnswers = accountCompleted.Answers
        };
        return new(current, false, 0, 0, bonuses, batchState);
    }

    static void AddMariaGrowthAccountReads(MySqlBatch batch, MySqlConnection db, AccountOwners.Lease owner,
        Character expected, bool readAdventure, BattlePassMissionPolicy? battlePassPolicy)
    {
        if (readAdventure)
        {
            batch.BatchCommands.Add(GrowthReadCommand(
                "SELECT EXISTS(SELECT 1 FROM account_pvp_private_characters WHERE character_id=@id)", ("@id", expected.Id)));
            batch.BatchCommands.Add(GrowthReadCommand("""
                SELECT revision,name,created_date,level,experience,remainder,capsule_experience,brave_experience,points,month,
                  name_initialized,capsule_week,login_streak_days,last_login_day,opening_experience,excluded_experience
                FROM account_adventures WHERE account=@account
                """, ("@account", DirectoryText(db, owner.Account))));
            batch.BatchCommands.Add(GrowthReadCommand(
                "SELECT baseline_experience,position_experience FROM character_adventure_credits WHERE character_id=@id AND account=@account",
                ("@id", expected.Id), ("@account", DirectoryText(db, owner.Account))));
        }



        if (battlePassPolicy is not null)
        {
            if (battlePassPolicy.EventControlled)
                batch.BatchCommands.Add(GrowthReadCommand(
                    "SELECT revision,starts_at,ends_at,override_active FROM server_events WHERE event_id=@id",
                    ("@id", DfoServer.Game.Events.ServerEventService.BattlePassId)));
            batch.BatchCommands.Add(GrowthReadCommand("""
                SELECT total_experience,pass_type,revision FROM account_battle_pass_seasons
                WHERE account=@account AND season_key=@season
                """, ("@account", DirectoryText(db, owner.Account)), ("@season", battlePassPolicy.SeasonKey)));
            batch.BatchCommands.Add(GrowthReadCommand("""
                SELECT category,period_key,mission_id,current_count FROM account_battle_pass_mission_progress
                WHERE account=@account AND season_key=@season
                """, ("@account", DirectoryText(db, owner.Account)), ("@season", battlePassPolicy.SeasonKey)));
            batch.BatchCommands.Add(GrowthReadCommand("""
                SELECT category,period_key,mission_id FROM account_battle_pass_mission_claims
                WHERE account=@account AND season_key=@season
                """, ("@account", DirectoryText(db, owner.Account)), ("@season", battlePassPolicy.SeasonKey)));
            batch.BatchCommands.Add(GrowthReadCommand("""
                SELECT level,track FROM account_battle_pass_claims WHERE account=@account AND season_key=@season
                """, ("@account", DirectoryText(db, owner.Account)), ("@season", battlePassPolicy.SeasonKey)));
        }
    }

    MariaGrowthBatchState? ReadMariaGrowthAccountState(MySqlConnection db, MySqlTransaction tx,
        AccountOwners.Lease owner, Character expected)
    {
        bool readAdventure = AdventureCreditEnabled;
        var policy = battlePassMissionPolicy;
        if (!readAdventure && policy is null) return null;
        using var batch = new MySqlBatch(db, tx);
        AddMariaGrowthAccountReads(batch, db, owner, expected, readAdventure, policy);
        using var reader = batch.ExecuteReader();
        return ReadMariaGrowthBatchState(reader, db, owner, expected, readAdventure, policy, firstResult: true);
    }

    MariaGrowthBatchState? ReadMariaGrowthBatchState(MySqlDataReader reader, MySqlConnection db,
        AccountOwners.Lease owner, Character expected, bool readAdventure,
        BattlePassMissionPolicy? battlePassPolicy, bool firstResult = false)
    {
        void Advance()
        {
            if (!firstResult) NextGrowthResult(reader);
            firstResult = false;
        }

        MariaGrowthAdventureSnapshot? adventure = null;
        if (readAdventure)
        {
            Advance();
            bool privateCharacter = reader.Read() && reader.GetInt64(0) != 0;
            Advance();
            AdventureState? adventureState = null;
            int storedMonth = 0;
            if (reader.Read())
            {
                byte[] bytes = (byte[])reader[8];
                var points = ImmutableArray.CreateBuilder<uint>(5);
                for (int index = 0; index < 5; index++)
                    points.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4, 4)));
                adventureState = new AdventureState(reader.GetInt64(0), DirectoryName(reader, 1), reader.GetInt32(2),
                    reader.GetInt32(3), checked((ulong)reader.GetInt64(4)),
                    decimal.Parse(DirectoryName(reader, 5), System.Globalization.CultureInfo.InvariantCulture),
                    checked((ulong)reader.GetInt64(6)), checked((ulong)reader.GetInt64(7)), points.ToImmutable(),
                    reader.GetInt32(9))
                {
                    NameInitialized = reader.GetBoolean(10), CapsuleWeek = reader.GetInt32(11),
                    LoginStreakDays = reader.GetInt32(12), LastLoginDay = reader.GetInt32(13),
                    OpeningExperience = decimal.Parse(DirectoryName(reader, 14), System.Globalization.CultureInfo.InvariantCulture),
                    ExcludedExperience = decimal.Parse(DirectoryName(reader, 15), System.Globalization.CultureInfo.InvariantCulture)
                };
                storedMonth = adventureState.Month;
            }
            Advance();
            bool creditExists = reader.Read();
            ulong baseline = creditExists ? checked((ulong)reader.GetInt64(0)) : 0;
            ulong position = creditExists ? checked((ulong)reader.GetInt64(1)) : 0;
            adventure = new(privateCharacter, adventureState, storedMonth, creditExists, baseline, position);
        }

        MariaGrowthBattlePassSnapshot? battlePass = null;
        if (battlePassPolicy is not null)
        {
            var schedule = new DfoServer.Game.Events.ServerEventSchedule(DfoServer.Game.Events.ServerEventService.BattlePassId);
            if (battlePassPolicy.EventControlled)
            {
                Advance();
                if (reader.Read())
                    schedule = new(schedule.EventId, reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3) != 0);
            }
            Advance();
            bool seasonExists = reader.Read();
            long totalExperience = seasonExists ? reader.GetInt64(0) : 0;
            byte passType = seasonExists ? checked((byte)reader.GetInt64(1)) : (byte)0;
            long revision = seasonExists ? reader.GetInt64(2) : 0;
            Advance();
            var progress = new Dictionary<BattlePassMissionKey, long>();
            while (reader.Read())
                progress.Add(new(checked((byte)reader.GetInt32(0)), reader.GetInt64(1), reader.GetInt32(2)), reader.GetInt64(3));
            Advance();
            var claims = new HashSet<BattlePassMissionKey>();
            while (reader.Read()) claims.Add(new(checked((byte)reader.GetInt32(0)), reader.GetInt64(1), reader.GetInt32(2)));
            Advance();
            var rewardClaims = ImmutableHashSet.CreateBuilder<BattlePassRewardKey>();
            while (reader.Read()) rewardClaims.Add(new(checked((byte)reader.GetInt64(1)), reader.GetInt32(0)));
            battlePass = new(schedule, seasonExists, totalExperience, passType, revision, rewardClaims.ToImmutable(), progress, claims);
        }
        return adventure is null && battlePass is null ? null : new(owner.Account, DirectoryText(db, owner.Account), expected.Id, adventure,
            adventureCatalog, growthCatalog, battlePassPolicy, battlePass);
    }

    static MySqlBatchCommand GrowthReadCommand(string sql, params (string Name, object Value)[] parameters)
    {
        var command = new MySqlBatchCommand(sql);
        foreach (var (name, value) in parameters) command.Parameters.Add(new MySqlParameter(name, value));
        return command;
    }

    static void NextGrowthResult(MySqlDataReader reader)
    {
        if (!reader.NextResult()) throw new InvalidDataException("MariaDB成长读取结果集不完整");
    }

    static CharacterSkill[] ReadGrowthSkills(DbDataReader reader)
    {
        var skills = new List<CharacterSkill>();
        while (reader.Read()) skills.Add(new(checked((ushort)reader.GetInt32(0)), checked((byte)reader.GetInt32(1))));
        return skills.ToArray();
    }

    static ActiveMainQuest[] ReadGrowthActiveQuests(DbDataReader reader)
    {
        var active = new List<ActiveMainQuest>();
        while (reader.Read()) active.Add(new(checked((byte)reader.GetInt32(0)), checked((ushort)reader.GetInt32(1)), checked((uint)reader.GetInt64(2)))
        { AcceptanceId = Guid.ParseExact(DirectoryName(reader, 3), "N") });
        return active.ToArray();
    }

    static CharacterDungeonState? ReadGrowthDungeonState(DbDataReader reader)
    {
        if (!reader.Read()) return null;
        if (DirectoryName(reader, 0) != DirectoryName(reader, 6)) throw new InvalidDataException("副本owner账号归属损坏");
        var state = new CharacterDungeonState(checked((uint)reader.GetInt64(1)), reader.GetInt64(2),
            checked((uint)reader.GetInt64(3)), checked((uint)reader.GetInt64(4)), checked((ulong)reader.GetInt64(5)))
        { PracticeDay = reader.GetInt32(7), PracticeUsed = checked((byte)reader.GetInt32(8)) };
        state.Validate();
        return state;
    }

    static GuildMembership? ReadGrowthGuild(DbDataReader reader, ushort characterId)
    {
        if (!reader.Read()) return null;
        return new GuildMembership(checked((uint)reader.GetInt64(0)), DirectoryName(reader, 1), checked((byte)reader.GetInt32(2)),
            checked((ushort)reader.GetInt32(3)), DirectoryName(reader, 4), DirectoryName(reader, 5),
            checked((uint)reader.GetInt64(6)), checked((uint)reader.GetInt64(7)))
        {
            Tier = checked((byte)reader.GetInt32(8)), Crystals = checked((uint)reader.GetInt64(9)),
            Grade = GuildRoleRules.NormalizeGrade(characterId, checked((ushort)reader.GetInt32(10)), checked((byte)reader.GetInt32(11)))
        };
    }

    static (int[] Completed, ImmutableDictionary<int, int> Daily, ImmutableDictionary<int, byte> Answers)
        ReadGrowthAccountQuestRows(DbDataReader reader)
    {
        var completed = new List<int>();
        var daily = ImmutableDictionary.CreateBuilder<int, int>();
        var answers = ImmutableDictionary.CreateBuilder<int, byte>();
        while (reader.Read())
        {
            int id = reader.GetInt32(0), period = reader.GetInt32(1);
            completed.Add(id);
            if (period != 0) daily.Add(id, period);
            if (!reader.IsDBNull(2)) answers.Add(id, checked((byte)reader.GetInt32(2)));
        }
        return (completed.ToArray(), daily.ToImmutable(), answers.ToImmutable());
    }
}
