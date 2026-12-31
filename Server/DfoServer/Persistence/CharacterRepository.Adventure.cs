using System.Data.Common;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Adventure;
using DfoServer.GameWorld.Dungeons;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public AdventureSnapshot ReadAdventure(AccountOwners.Lease owner, AdventureCatalog catalog, DateTimeOffset now) => owner.Execute(() =>
    {
        using var db = database.Open(); using var tx = AccountDatabase.ReadSnapshot(db);

        var result = ReadAdventureInTransaction(db, tx, owner, catalog, now);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AdventureSnapshot ReadAdventureInTransaction(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, AdventureCatalog catalog, DateTimeOffset now)
    {
        return ReadAdventure(db, tx, owner.Account, catalog, now);
    }

    // 718名册与719次数一次读出，只读本账号角色，不装载背包、技能或冒险团进度。
    // 本周没有入场记录时已用次数为0；5号列没有副本来源，保持-1（客户端显示"-"）。
    public ImmutableArray<AdventureWeeklyCharacter> ReadAdventureWeeklyRoster(AccountOwners.Lease owner, int week) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = ReadAdventureWeeklyRosterInTransaction(db, null, owner, week);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal ImmutableArray<AdventureWeeklyCharacter> ReadAdventureWeeklyRosterInTransaction(DbConnection db, DbTransaction? tx, AccountOwners.Lease owner, int week)
    {
        var usage = new Dictionary<ushort, int[]>();
        using (var query = db.CreateCommand())
        {
            query.Transaction = tx;
            GuildBind(query, "@account", owner.Account);
            GuildBind(query, "@week", week);
            query.CommandText = "SELECT character_id,slot,used FROM character_weekly_dungeon WHERE account=@account AND week=@week";
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                ushort id = checked((ushort)reader.GetInt64(0));
                int slot = reader.GetInt32(1);
                if (slot is < 0 or >= WeeklyDungeonPolicy.SlotCount) throw new InvalidDataException("每周地下城列号越界");
                if (!usage.TryGetValue(id, out int[]? row)) usage.Add(id, row = EmptyWeeklyUsage());
                row[slot] = checked((int)reader.GetInt64(2));
            }
        }
        using var roster = db.CreateCommand(); roster.Transaction = tx;
        GuildBind(roster, "@account", owner.Account);
        roster.CommandText = "SELECT id,name,level,job,grow_type FROM characters c WHERE account=@account AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id) ORDER BY slot,id";
        var rows = ImmutableArray.CreateBuilder<AdventureWeeklyCharacter>();
        using var reader2 = roster.ExecuteReader();
        while (reader2.Read())
        {
            ushort id = checked((ushort)reader2.GetInt64(0));
            rows.Add(new(id, DirectoryName(reader2, 1), checked((ushort)reader2.GetInt32(2)), checked((byte)reader2.GetInt32(3)),
                checked((byte)reader2.GetInt32(4)), usage.TryGetValue(id, out int[]? row) ? ImmutableArray.Create(row) : ImmutableArray.Create(EmptyWeeklyUsage())));
        }
        return rows.ToImmutable();
    }

    static int[] EmptyWeeklyUsage()
    {
        var row = new int[WeeklyDungeonPolicy.SlotCount];
        Array.Fill(row, -1);
        for (int slot = 0; slot < row.Length; slot++) if (WeeklyDungeonPolicy.Mapped(slot)) row[slot] = 0;
        return row;
    }

    // 实例级自测屏障：首行读取后切换配置，验证同一名单不会混用两个版本。
    internal Action? WeeklyFirstUsageRead { get; set; }
    public ImmutableArray<AdventureWeeklyCharacter> ReadAdventureWeeklyRoster(AccountOwners.Lease owner, DateTimeOffset now,
        DungeonIncountCatalog? incounts = null, RaidWeeklyCycle? lukeCycle = null, RaidLimitSnapshot? frozenLimits = null) => owner.Execute(() =>
    {
        var limits = frozenLimits ?? RaidLimits.Current;
        var firstUsage = WeeklyFirstUsageRead;
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);
        using var query = db.CreateCommand();
        query.Transaction = tx;
        DirectoryBind(query, "@account", DirectoryText(db, owner.Account));
        query.CommandText = """
            SELECT id,name,level,job,grow_type FROM characters c WHERE c.account=@account
              AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id)
            ORDER BY slot,id
            """;
        var characters = new List<(ushort Id, string Name, ushort Level, byte Job, byte Grow)>();
        using (var reader = query.ExecuteReader())
            while (reader.Read())
                characters.Add((checked((ushort)reader.GetInt64(0)), DirectoryName(reader, 1), checked((ushort)reader.GetInt32(2)),
                    checked((byte)reader.GetInt32(3)), checked((byte)reader.GetInt32(4))));
        if (characters.Count == 0) return [];
        var usage = characters.ToDictionary(row => row.Id, _ => (Week: EmptyWeeklyUsage(), Day: new int[WeeklyDungeonPolicy.SlotCount]));
        var periods = RaidClearCounts.Periods(now, lukeCycle);
        DirectoryBind(query, "@dayStart", periods[3].DayStart);
        DirectoryBind(query, "@lukeWeek", periods[1].Week);
        DirectoryBind(query, "@fiendWeek", periods[2].Week);
        DirectoryBind(query, "@preyWeek", periods[3].Week);
        query.CommandText = """
            SELECT r.character_id,r.raid_type,
              SUM(CASE WHEN COALESCE(r.phase1_anchor,r.phase0_anchor)>=@dayStart
                AND COALESCE(r.phase1_anchor,r.phase0_anchor)<@dayStart+86400 THEN 1 ELSE 0 END),
              SUM(CASE WHEN r.clear_week=CASE r.raid_type
                WHEN 1 THEN @lukeWeek WHEN 2 THEN @fiendWeek ELSE @preyWeek END THEN 1 ELSE 0 END)
            FROM character_raid_runs r WHERE r.account=@account AND r.state=2 AND r.reward_epoch<>9223372036854775807 AND COALESCE(CAST(json_extract(COALESCE(r.phase1_receipt,r.phase0_receipt),'$.QuotaExempt') AS CHAR),'false') NOT IN ('true','1') AND r.raid_type IN (1,2,3)
              AND r.entry_epoch=COALESCE((SELECT q.entry_epoch FROM account_raid_quota_epochs q
                WHERE q.account=r.account AND q.raid_type=r.raid_type),0)
              AND (r.clear_week=CASE r.raid_type WHEN 1 THEN @lukeWeek WHEN 2 THEN @fiendWeek ELSE @preyWeek END
                OR COALESCE(r.phase1_anchor,r.phase0_anchor)>=@dayStart)
            GROUP BY r.character_id,r.raid_type
            """;
        using (var reader = query.ExecuteReader())
            while (reader.Read())
                if (usage.TryGetValue(checked((ushort)reader.GetInt64(0)), out var row))
                {
                    if (limits.Unlimited((RaidKind)reader.GetInt32(1))) continue;
                    int slot = 3 - reader.GetInt32(1);
                    row.Day[slot] = checked(Convert.ToInt32(reader.GetValue(2)));
                    row.Week[slot] = checked(Convert.ToInt32(reader.GetValue(3)));
                }

        var tracked = new Dictionary<int, (int Slot, int Reset)>
        {
            [291100320] = (3, 4), [8523] = (4, 1), [5428] = (7, 4), [8500] = (8, 4)
        };
        query.CommandText = """
            SELECT k.character_id,k.dungeon,COALESCE(c.day,0),COALESCE(c.daily_used,0),
                COALESCE(c.week,0),COALESCE(c.weekly_used,0),COALESCE(e.day,0),COALESCE(e.daily_extra,0),
                COALESCE(e.week,0),COALESCE(e.weekly_extra,0)
            FROM (SELECT character_id,dungeon FROM character_dungeon_incount WHERE account=@account
                AND dungeon IN (291100320,8523,5428,8500)
                UNION SELECT character_id,dungeon FROM character_dungeon_incount_extra WHERE account=@account
                AND dungeon IN (291100320,8523,5428,8500)) k
            LEFT JOIN character_dungeon_incount c ON c.character_id=k.character_id AND c.account=@account AND c.dungeon=k.dungeon
            LEFT JOIN character_dungeon_incount_extra e ON e.character_id=k.character_id AND e.account=@account AND e.dungeon=k.dungeon
            """;
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                if (!usage.TryGetValue(checked((ushort)reader.GetInt64(0)), out var row)) continue;
                int dungeon = reader.GetInt32(1);
                if (limits.DungeonUnlimited(dungeon)) continue;
                var (slot, fallback) = tracked[dungeon];
                var period = DungeonIncountPolicy.Period(now, incounts?.WeeklyResetDay(dungeon) ?? fallback);
                row.Day[slot] = Math.Max(0, CountAt(2, period.Day) - CountAt(6, period.Day));
                row.Week[slot] = Math.Max(0, CountAt(4, period.Week) - CountAt(8, period.Week));
                if (firstUsage is { } probe) { firstUsage = WeeklyFirstUsageRead = null; probe(); }
                int CountAt(int at, int key) => reader.GetInt32(at) == key ? reader.GetInt32(at + 1) : 0;
            }

        var tower = DazzlementTowerAdmission.At(now);
        DirectoryBind(query, "@towerWeek", tower.Week);
        DirectoryBind(query, "@towerDay", tower.Day);
        query.CommandText = """
            SELECT character_id,cleared_floors,0 FROM character_dazzlement_tower_progress WHERE account=@account AND week=@towerWeek
            UNION ALL
            SELECT character_id,0,1 FROM account_dazzlement_tower_bindings
              WHERE account=@account AND week=@towerWeek AND last_entry_day >= @towerDay AND character_id IS NOT NULL
            """;
        using (var reader = query.ExecuteReader())
            while (reader.Read())
                if (usage.TryGetValue(checked((ushort)reader.GetInt64(0)), out var row))
                {
                    row.Week[6] = Math.Max(row.Week[6], reader.GetInt32(1));
                    row.Day[6] = Math.Max(row.Day[6], reader.GetInt32(2));
                }
        return characters.Select(row => new AdventureWeeklyCharacter(row.Id, row.Name, row.Level, row.Job, row.Grow,
            ImmutableArray.Create(usage[row.Id].Week), ImmutableArray.Create(usage[row.Id].Day))).ToImmutableArray();
    });

    public ImmutableArray<byte> ReadAdventureWeeklyConfig(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = ReadAdventureWeeklyConfigInTransaction(db, null, owner);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal ImmutableArray<byte> ReadAdventureWeeklyConfigInTransaction(DbConnection db, DbTransaction? tx, AccountOwners.Lease owner)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        GuildBind(query, "@account", owner.Account);
        query.CommandText = "SELECT slots FROM account_adventure_weekly_config WHERE account=@account";
        return query.ExecuteScalar() is byte[] slots && slots.Length == AdventureWeekly.Slots
            ? ImmutableArray.Create(slots) : AdventureWeekly.Default;
    }

    // 配置是账号级5字节排列，与账号revision及其他冒险团写入解耦，避免互相冲突。
    public void WriteAdventureWeeklyConfig(AccountOwners.Lease owner, ImmutableArray<byte> slots) => owner.Execute(() =>
    {
        AdventureWeekly.Validate(slots);
        using var db = database.Open(); using var write = database.BeginWrite(db, "CharacterRepository.WriteAdventureWeeklyConfig");
        using var tx = write.Transaction;

        var result = WriteAdventureWeeklyConfigInTransaction(db, tx, out bool commit, owner, slots);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool WriteAdventureWeeklyConfigInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, ImmutableArray<byte> slots)
    {
        commit = false;
        AdventureWeekly.Validate(slots);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_adventure_weekly_config(account,slots) VALUES(@account,@slots)
            ON CONFLICT(account) DO UPDATE SET slots=excluded.slots
            """ : "UPDATE account_adventure_weekly_config SET slots=@slots WHERE account=@account; INSERT INTO account_adventure_weekly_config(account,slots) SELECT @account,@slots WHERE NOT EXISTS(SELECT 1 FROM account_adventure_weekly_config WHERE account=@account)");
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@slots", slots.ToArray());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("每周地下城配置未写入");
        commit = true;
        return true;
    }

    public int ReadAdventureLevel(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = ReadAdventureLevelInTransaction(db, null, owner);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal int ReadAdventureLevelInTransaction(DbConnection db, DbTransaction? tx, AccountOwners.Lease owner)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        GuildBind(query, "@account", owner.Account);
        query.CommandText = "SELECT level FROM account_adventures WHERE account=@account";
        // 尚未初始化账号的首次结算按初始等级1处理：该级没有属性行，不产生加成。
        return query.ExecuteScalar() is long level ? checked((int)level) : 1;
    }

    public void InitializeAdventure(AccountOwners.Lease owner, AdventureCatalog catalog, DateTimeOffset now) => owner.Execute(() =>
    {
        using var db = database.Open();
        int day = AdventurePeriod.LoginDay(now);
        using var query = db.CreateCommand(); GuildBind(query, "@account", owner.Account);
        query.CommandText = "SELECT login_streak_days,last_login_day FROM account_adventures WHERE account=@account";
        bool exists = false; int streak = 0, lastDay = 0;
        using (var reader = query.ExecuteReader())
            if (reader.Read()) { exists = true; streak = reader.GetInt32(0); lastDay = reader.GetInt32(1); }
        // 冒险团和当前战令日来源均已初始化时保持只读；时钟回拨不新增旧日来源。
        if (exists && day <= lastDay && !BattlePassDailyLoginPending(db, null, owner.Account, lastDay, day, now)) return true;
        using var write = database.BeginWrite(db, "CharacterRepository.InitializeAdventure");
        using var tx = write.Transaction;
        var result = InitializeAdventureInTransaction(db, tx, out bool commit, owner, catalog, now);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool InitializeAdventureInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, AdventureCatalog catalog, DateTimeOffset now)
    {
        commit = false;

        int day = AdventurePeriod.LoginDay(now);
        using var query = db.CreateCommand(); query.Transaction = tx; GuildBind(query, "@account", owner.Account);
        query.CommandText = "SELECT login_streak_days,last_login_day FROM account_adventures WHERE account=@account";
        bool exists = false; int streak = 0, lastDay = 0;
        using (var reader = query.ExecuteReader())
            if (reader.Read()) { exists = true; streak = reader.GetInt32(0); lastDay = reader.GetInt32(1); }
        // 冒险团和当前战令日来源均已初始化时保持只读；时钟回拨不新增旧日来源。
        if (exists && day <= lastDay && !BattlePassDailyLoginPending(db, tx, owner.Account, lastDay, day, now)) return true;
        if (!exists)
        {
            var state = AdventureState.Initial(owner.Account, now) with { LoginStreakDays = 1, LastLoginDay = day };
            state.Validate(catalog);
            query.CommandText = """
                INSERT INTO account_adventures(account,revision,name,created_date,level,experience,remainder,
                    capsule_experience,brave_experience,points,month,name_initialized,login_streak_days,last_login_day)
                VALUES(@account,0,@name,@date,1,0,'0',0,0,@points,@month,0,@streak,@day)
                """;
            GuildBind(query, "@name", state.Name);
            GuildBind(query, "@date", state.CreatedDate);
            GuildBind(query, "@points", new byte[20]);
            GuildBind(query, "@month", state.Month);
            GuildBind(query, "@streak", state.LoginStreakDays);
            GuildBind(query, "@day", day);
            query.ExecuteNonQuery();
        }
        else if (day > lastDay)
        {
            // 新的06:00周期才推进连续天数与账号版本；断一天或更久归零重计。
            GuildBind(query, "@streak", AdventurePeriod.NextLoginStreak(lastDay, streak, day));
            GuildBind(query, "@day", day);
            GuildBind(query, "@previous", lastDay);
            query.CommandText = "UPDATE account_adventures SET login_streak_days=@streak,last_login_day=@day,revision=revision+1 WHERE account=@account AND last_login_day=@previous";
            if (query.ExecuteNonQuery() != 1) throw new InvalidOperationException("冒险团登录周期已变化");
        }
        // 本次真实登录与冒险团日事实共用事务；同日首次配置战令也只补当日的一次来源。
        ApplyBattlePassDailyLogin(db, tx, owner.Account, day, now);
        commit = true;
        return true;
    }

    static AdventureSnapshot ReadAdventure(DbConnection db, DbTransaction tx, string account, AdventureCatalog catalog, DateTimeOffset now)
    {
        using var query = db.CreateCommand(); query.Transaction = tx; GuildBind(query, "@account", account);
        query.CommandText = "SELECT revision,name,created_date,level,experience,remainder,capsule_experience,brave_experience,points,month,name_initialized,capsule_week,login_streak_days,last_login_day,opening_experience,excluded_experience FROM account_adventures WHERE account=@account";
        var state = AdventureState.Initial(account, now);
        using (var reader = query.ExecuteReader())
        {
            if (reader.Read())
            {
                byte[] bytes = (byte[])reader[8];
                var points = ImmutableArray.CreateBuilder<uint>(5);
                for (int i = 0; i < 5; i++) points.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4)));
                state = state with { Revision = reader.GetInt64(0), Name = DirectoryName(reader, 1), CreatedDate = reader.GetInt32(2),
                    Level = reader.GetInt32(3), Experience = checked((ulong)reader.GetInt64(4)),
                    Remainder = decimal.Parse(DirectoryName(reader, 5), CultureInfo.InvariantCulture),
                    CapsuleExperience = checked((ulong)reader.GetInt64(6)), BraveExperience = checked((ulong)reader.GetInt64(7)),
                    Points = points.ToImmutable(), Month = reader.GetInt32(9), NameInitialized = reader.GetBoolean(10),
                    CapsuleWeek = reader.GetInt32(11), LoginStreakDays = reader.GetInt32(12), LastLoginDay = reader.GetInt32(13),
                    OpeningExperience = decimal.Parse(DirectoryName(reader, 14), CultureInfo.InvariantCulture),
                    ExcludedExperience = decimal.Parse(DirectoryName(reader, 15), CultureInfo.InvariantCulture) };
            }
        }
        query.CommandText = "SELECT item_id,count FROM account_adventure_purchases WHERE account=@account ORDER BY item_id";
        var purchases = ImmutableDictionary.CreateBuilder<int, uint>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) purchases.Add(reader.GetInt32(0), checked((uint)reader.GetInt64(1)));
        state = state with { Purchases = purchases.ToImmutable() };
        query.CommandText = "SELECT job,grow,character_id FROM account_adventure_representatives WHERE account=@account ORDER BY job,grow";
        var selections = ImmutableArray.CreateBuilder<AdventureSelection>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) selections.Add(new(checked((byte)reader.GetInt32(0)),
            checked((byte)reader.GetInt32(1)), reader.IsDBNull(2) ? null : checked((ushort)reader.GetInt32(2))));
        state = state with { Representatives = selections.ToImmutable() };
        query.CommandText = "SELECT area,ordinal,character_id,member_snapshot FROM account_adventure_expedition_members WHERE account=@account ORDER BY area,ordinal";
        var members = new Dictionary<byte, List<ushort>>();
        var frozen = new Dictionary<byte, List<ExpeditionMember>>();
        using (var reader = query.ExecuteReader()) while (reader.Read())
        {
            byte area = checked((byte)reader.GetInt32(0));
            if (!members.TryGetValue(area, out var rows)) { members.Add(area, rows = []); frozen.Add(area, []); }
            rows.Add(checked((ushort)reader.GetInt32(2)));
            frozen[area].Add(JsonSerializer.Deserialize<ExpeditionMember>(DirectoryName(reader, 3)) ?? throw new InvalidDataException("远征冻结成员缺失"));
        }
        query.CommandText = "SELECT area,run_id,started,ends,reward,extra_reward,attributes FROM account_adventure_expeditions WHERE account=@account ORDER BY area";
        var expeditions = ImmutableArray.CreateBuilder<AdventureExpedition>();
        using (var reader = query.ExecuteReader()) while (reader.Read())
        {
            byte area = checked((byte)reader.GetInt32(0));
            expeditions.Add(new(area, Guid.ParseExact(DirectoryName(reader, 1), "N"), reader.GetInt64(2), reader.GetInt64(3),
                checked((uint)reader.GetInt64(4)), checked((uint)reader.GetInt64(5)),
                JsonSerializer.Deserialize<ImmutableArray<byte>>(DirectoryName(reader, 6)), members[area].ToImmutableArray())
                { FrozenMembers = frozen[area].ToImmutableArray() });
        }
        state = state with { Expeditions = expeditions.ToImmutable() };
        state = AdventurePeriod.Apply(state, catalog, now);
        state.Validate(catalog);
        // 账号联动只读取身份、成长和版本，不装载其他角色的背包或技能树。
        query.CommandText = """
            SELECT c.id,c.slot,c.name,c.job,c.grow_type,c.level,coalesce(d.proficiency_level,0),c.revision
            FROM characters c LEFT JOIN character_dungeon_state d ON d.character_id=c.id AND d.account=c.account
            WHERE c.account=@account AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id) ORDER BY c.slot,c.id
            """;
        var roster = ImmutableArray.CreateBuilder<AdventureMember>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) roster.Add(new(checked((ushort)reader.GetInt32(0)),
            checked((ushort)reader.GetInt32(1)), DirectoryName(reader, 2), checked((byte)reader.GetInt32(3)),
            checked((byte)reader.GetInt32(4)), checked((byte)reader.GetInt32(5)), checked((uint)reader.GetInt64(6)), reader.GetInt64(7)));
        // 推荐地下城保留原有u16饱和；团本只汇总既有合资格终局，不把入场、阶段奖励或失败计为通关。
        query.CommandText = "SELECT coalesce(sum(recommended_dungeon_clears),0) FROM character_dungeon_state WHERE account=@account";
        var counts = new ushort[AdventureContent.Count];
        counts[AdventureContent.RecommendedDungeon] = (ushort)Math.Min(Convert.ToInt64(query.ExecuteScalar()), ushort.MaxValue);
        query.CommandText = """
            SELECT raid_type,count(*) FROM character_raid_runs
            WHERE account=@account AND state=2 AND raid_type IN(1,2,3) GROUP BY raid_type
            """;
        var raids = new AdventureRaidClears();
        using (var reader = query.ExecuteReader()) while (reader.Read())
        {
            uint clears = (uint)Math.Min(reader.GetInt64(1), uint.MaxValue);
            raids = reader.GetInt32(0) switch
            {
                1 => raids with { Luke = clears },
                2 => raids with { Fiendwar = clears },
                3 => raids with { Prey = clears },
                _ => raids
            };
        }
        query.CommandText = (db is SqliteConnection ? """
            SELECT max(
              (SELECT count(DISTINCT match_id) FROM character_pvp_rating_claims WHERE account=@account AND outcome=0),
              (SELECT coalesce(sum(CAST(json_extract(state_json,'$.Wins') AS INTEGER)),0) FROM character_pvp_ratings WHERE account=@account)
            )
            """ : "SELECT GREATEST(\n  (SELECT count(DISTINCT match_id) FROM character_pvp_rating_claims WHERE account=@account AND outcome=0),\n  (SELECT coalesce(sum(CAST(JSON_UNQUOTE(JSON_EXTRACT(state_json,'$.Wins')) AS SIGNED)),0) FROM character_pvp_ratings WHERE account=@account)\n)");
        uint duelWins = (uint)Math.Clamp(Convert.ToInt64(query.ExecuteScalar()), 0L, uint.MaxValue);
        query.CommandText = "SELECT count(*) FROM dungeon_despair_clear_receipts WHERE account=@account AND dungeon_id=11107";
        uint despairClears = (uint)Math.Min(Convert.ToInt64(query.ExecuteScalar()), uint.MaxValue);
        query.CommandText = "SELECT count(*) FROM character_grief_tower_clears WHERE account=@account AND layer=100";
        uint lamentClears = (uint)Math.Min(Convert.ToInt64(query.ExecuteScalar()), uint.MaxValue);
        return new(state, roster.ToImmutable())
        {
            ContentCounts = ImmutableArray.Create(counts), RaidClears = raids,
            DuelWins = duelWins, DespairTowerClears = despairClears, LamentTowerClears = lamentClears
        };
    }

}
