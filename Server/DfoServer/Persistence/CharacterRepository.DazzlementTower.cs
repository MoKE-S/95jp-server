using System.Data.Common;
using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public DazzlementTowerState LoadDazzlementTower(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();
        return ReadDazzlementTower(db, null, owner.Account);
    });

    internal DazzlementTowerState LoadDazzlementTowerInTransaction(DbConnection db, DbTransaction? tx, AccountOwners.Lease owner) =>
        ReadDazzlementTower(db, tx, owner.Account);

    public DazzlementTowerProgress LoadDazzlementTowerProgress(AccountOwners.Lease owner, ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();
        return ReadDazzlementTowerProgress(db, null, owner.Account, characterId);
    });

    public (DazzlementTowerState State, DazzlementTowerProgress Progress) LoadDazzlementTowerSnapshot(
        AccountOwners.Lease owner, ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);
        var state = ReadDazzlementTower(db, tx, owner.Account);
        var progress = ReadDazzlementTowerProgress(db, tx, owner.Account, characterId);
        tx.Commit();
        return (state, progress);
    });

    static DazzlementTowerState ReadDazzlementTower(DbConnection db, DbTransaction? tx, string account)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT b.slot,b.week,b.character_id,b.last_entry_day,c.name,c.job
            FROM account_dazzlement_tower_bindings b LEFT JOIN characters c ON c.id=b.character_id AND c.account=b.account
            WHERE b.account=@account ORDER BY b.slot
            """;
        DirectoryBind(query, "@account", DirectoryText(db, account));
        using var reader = query.ExecuteReader();
        int week = 0;
        var bindings = ImmutableArray.CreateBuilder<DazzlementTowerBinding>();
        while (reader.Read())
        {
            if (week != 0 && week != reader.GetInt32(1)) throw new InvalidDataException("眩惑绑定周不一致");
            week = reader.GetInt32(1);
            if (!reader.IsDBNull(2) && reader.IsDBNull(4)) throw new InvalidDataException("眩惑绑定角色归属损坏");
            bindings.Add(new(reader.GetInt32(0), reader.IsDBNull(2) ? null : checked((ushort)reader.GetInt32(2)), reader.GetInt32(3),
                reader.IsDBNull(4) ? "" : DirectoryName(reader, 4), reader.IsDBNull(5) ? (byte)0 : checked((byte)reader.GetInt32(5))));
        }
        return new(week, bindings.ToImmutable());
    }

    static DazzlementTowerProgress ReadDazzlementTowerProgress(
        DbConnection db, DbTransaction? tx, string account, ushort characterId)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json
            FROM character_dazzlement_tower_progress
            WHERE character_id=@id AND account=@account
            """;
        DirectoryBind(query, "@id", characterId);
        DirectoryBind(query, "@account", DirectoryText(db, account));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return DazzlementTowerProgress.Initial(0);
        int week = reader.GetInt32(0);
        byte clearedFloors = checked((byte)reader.GetInt32(1));
        int basicCount = reader.GetInt32(2);
        bool basicClaimed = reader.GetInt32(3) != 0;
        var slots = JsonSerializer.Deserialize<DazzlementSelectSlot[]>(DirectoryName(reader, 4))
            ?? throw new InvalidDataException("眩惑槽位 JSON 损坏");
        var stash = JsonSerializer.Deserialize<DazzlementStashEntry[]>(DirectoryName(reader, 5))
            ?? throw new InvalidDataException("眩惑储物箱 JSON 损坏");
        if (slots.Length != DazzlementTowerProgress.SelectableSlotCount)
            throw new InvalidDataException("眩惑槽位数量损坏");
        return new DazzlementTowerProgress(week, clearedFloors, basicCount, basicClaimed, [.. slots], [.. stash]);
    }

    static void WriteDazzlementTowerProgress(
        DbConnection db, DbTransaction tx, string account, ushort characterId, DazzlementTowerProgress progress)
    {
        var normalized = progress.Normalized();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", characterId);
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@week", normalized.Week);
        DirectoryBind(command, "@cleared", normalized.ClearedFloors);
        DirectoryBind(command, "@basicCount", normalized.BasicRewardCount);
        DirectoryBind(command, "@basicClaimed", normalized.BasicRewardClaimed ? 1 : 0);
        DirectoryBind(command, "@slots", JsonSerializer.Serialize(normalized.Slots));
        DirectoryBind(command, "@stash", JsonSerializer.Serialize(normalized.Stash));
        command.CommandText = db is SqliteConnection ? """
            INSERT INTO character_dazzlement_tower_progress(
              character_id,account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json)
            VALUES(@id,@account,@week,@cleared,@basicCount,@basicClaimed,@slots,@stash)
            ON CONFLICT(character_id) DO UPDATE SET
              account=excluded.account,
              week=excluded.week,
              cleared_floors=excluded.cleared_floors,
              basic_reward_count=excluded.basic_reward_count,
              basic_reward_claimed=excluded.basic_reward_claimed,
              slots_json=excluded.slots_json,
              stash_json=excluded.stash_json
            """ : """
            UPDATE character_dazzlement_tower_progress SET week=@week,cleared_floors=@cleared,
              basic_reward_count=@basicCount,basic_reward_claimed=@basicClaimed,slots_json=@slots,stash_json=@stash
            WHERE character_id=@id AND account=@account;
            INSERT INTO character_dazzlement_tower_progress(character_id,account,week,cleared_floors,
              basic_reward_count,basic_reward_claimed,slots_json,stash_json)
            SELECT @id,@account,@week,@cleared,@basicCount,@basicClaimed,@slots,@stash
            WHERE NOT EXISTS(SELECT 1 FROM character_dazzlement_tower_progress WHERE character_id=@id)
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑角色进度写入失败");
    }

    static void AdmitDazzlementTower(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        Character expected, DungeonEntryCharge charge)
    {
        if (charge.Dazzlement is not { } admission) return;
        if (admission.Week <= 0 || admission.Day < 0 || charge.Identity.QuestId != 0)
            throw new InvalidDataException("眩惑绑定需要正式入场及有效周期");
        var state = ReadDazzlementTower(db, tx, owner.Account);
        if (state.Rejection(expected.Id, admission) is { } reason) throw new InvalidOperationException(reason);
        var progress = ReadDazzlementTowerProgress(db, tx, owner.Account, expected.Id);
        if (charge.DazzlementCatalog is { } catalog)
        {
            if (progress.EntryRejection(admission, catalog) is { } progressReason)
                throw new InvalidOperationException(progressReason);
        }
        else if (progress.Week > admission.Week)
            throw new InvalidOperationException("dazzlement-period-rollback");
        else if (progress.Week != 0 && progress.Week < admission.Week && progress.HasUnclaimedUnlockedReward)
            throw new InvalidOperationException("dazzlement-unclaimed-weekly-reward");
        var effectiveProgress = progress.ForPeriod(admission.Week);
        if (progress != effectiveProgress)
            WriteDazzlementTowerProgress(db, tx, owner.Account, expected.Id, effectiveProgress);

        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(command, "@week", admission.Week);
        if (state.Week != admission.Week)
        {
            // 只在本账号首次新周入场时回收旧名单；删角留下的空槽本周仍占用名额。
            command.CommandText = "DELETE FROM account_dazzlement_tower_bindings WHERE account=@account AND week<@week";
            command.ExecuteNonQuery();
        }
        int slot = state.Week == admission.Week
            ? state.Bindings.SingleOrDefault(row => row.CharacterId == expected.Id)?.Slot ?? state.Bindings.Length + 1 : 1;
        DirectoryBind(command, "@slot", slot);
        DirectoryBind(command, "@id", expected.Id);
        DirectoryBind(command, "@day", admission.Day);
        command.CommandText = db is SqliteConnection ? """
            INSERT INTO account_dazzlement_tower_bindings(account,slot,week,character_id,last_entry_day)
            VALUES(@account,@slot,@week,@id,@day)
            ON CONFLICT(account,slot) DO UPDATE SET last_entry_day=excluded.last_entry_day
            WHERE account_dazzlement_tower_bindings.week=excluded.week
              AND account_dazzlement_tower_bindings.character_id=excluded.character_id
              AND account_dazzlement_tower_bindings.last_entry_day<excluded.last_entry_day
            """ : """
            UPDATE account_dazzlement_tower_bindings SET last_entry_day=@day
            WHERE account=@account AND slot=@slot AND week=@week AND character_id=@id;
            INSERT INTO account_dazzlement_tower_bindings(account,slot,week,character_id,last_entry_day)
            SELECT @account,@slot,@week,@id,@day
            WHERE NOT EXISTS(SELECT 1 FROM account_dazzlement_tower_bindings WHERE account=@account AND slot=@slot)
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑绑定或当日资格已变化");
    }

    static string DazzlementDropsJson(DazzlementFloorClear clear) =>
        JsonSerializer.Serialize(clear.StashDrops.Select(row => new DazzlementStashEntry(row.ItemId, row.Count)));

    static void ReadDazzlementClear(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        PreparedDungeonSettlement prepared)
    {
        if (prepared.Dazzlement is not { } clear) return;
        using var query = db.CreateCommand();
        query.Transaction = tx;
        DirectoryBind(query, "@id", prepared.Fact.Identity.CharacterId);
        DirectoryBind(query, "@instance", prepared.Fact.Identity.InstanceId.ToString("N"));
        query.CommandText = """
            SELECT account,event_id,task_attempt,week,game_day,floor,dungeon_id,basic_reward_count,unlocked_slot,drops_json
            FROM character_dazzlement_tower_clears
            WHERE character_id=@id AND instance_id=@instance
            """;
        using var reader = query.ExecuteReader();
        if (!reader.Read() || DirectoryName(reader, 0) != owner.Account ||
            DirectoryName(reader, 1) != prepared.EventId.ToString("N") ||
            reader.GetInt64(2) != prepared.Fact.Identity.TaskAttempt ||
            reader.GetInt32(3) != clear.Admission.Week ||
            reader.GetInt32(4) != clear.Admission.Day ||
            reader.GetInt32(5) != clear.ClearedFloor ||
            reader.GetInt32(6) != clear.DungeonId ||
            reader.GetInt32(7) != clear.BasicRewardCount ||
            reader.GetInt32(8) != (clear.UnlockedSlot ?? 0) ||
            DirectoryName(reader, 9) != DazzlementDropsJson(clear))
            throw new InvalidDataException("眩惑已提交通关回执的实例、层数或冻结奖励不一致");
    }

    static void CommitDazzlementClear(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        Character expected, PreparedDungeonSettlement prepared)
    {
        if (prepared.Dazzlement is not { } clear) return;
        var identity = prepared.Fact.Identity;
        if (clear.DungeonId != prepared.Fact.DungeonId || clear.ClearedFloor != clear.Before.ClearedFloors + 1 ||
            clear.After.ClearedFloors != clear.ClearedFloor)
            throw new InvalidDataException("眩惑通关层数与冻结计划不一致");
        var currentProgress = ReadDazzlementTowerProgress(db, tx, owner.Account, expected.Id)
            .ForPeriod(clear.Admission.Week);
        if (currentProgress != clear.Before.ForPeriod(clear.Admission.Week))
            throw new InvalidOperationException("眩惑通关前角色层数或储物箱已变化");
        var bindings = ReadDazzlementTower(db, tx, owner.Account);
        if (bindings.Week != clear.Admission.Week ||
            !bindings.Bindings.Any(row => row.CharacterId == expected.Id && row.LastEntryDay == clear.Admission.Day))
            throw new InvalidOperationException("眩惑通关缺少当日已提交入场绑定");

        WriteDazzlementTowerProgress(db, tx, owner.Account, expected.Id, clear.After);

        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        DirectoryBind(insert, "@id", expected.Id);
        DirectoryBind(insert, "@instance", identity.InstanceId.ToString("N"));
        DirectoryBind(insert, "@account", DirectoryText(db, owner.Account));
        DirectoryBind(insert, "@event", prepared.EventId.ToString("N"));
        DirectoryBind(insert, "@attempt", identity.TaskAttempt);
        DirectoryBind(insert, "@week", clear.Admission.Week);
        DirectoryBind(insert, "@day", clear.Admission.Day);
        DirectoryBind(insert, "@floor", clear.ClearedFloor);
        DirectoryBind(insert, "@dungeon", clear.DungeonId);
        DirectoryBind(insert, "@basic", clear.BasicRewardCount);
        DirectoryBind(insert, "@slot", clear.UnlockedSlot ?? 0);
        DirectoryBind(insert, "@drops", DazzlementDropsJson(clear));
        insert.CommandText = """
            INSERT INTO character_dazzlement_tower_clears(
              character_id,instance_id,account,event_id,task_attempt,week,game_day,floor,dungeon_id,
              basic_reward_count,unlocked_slot,drops_json)
            VALUES(@id,@instance,@account,@event,@attempt,@week,@day,@floor,@dungeon,@basic,@slot,@drops)
            """;
        insert.ExecuteNonQuery();
    }

    public DazzlementClaimResult ClaimDazzlementTowerRewards(
        AccountOwners.Lease owner,
        Character expected,
        DazzlementTowerAdmission period,
        DazzlementTowerCatalog catalog,
        IReadOnlyList<DazzlementRewardSelection> selections,
        ItemCatalog items,
        GoldLimitCatalog goldLimits,
        EpicPieceCatalog pieces,
        DateTimeOffset utcNow) => owner.Execute<DazzlementClaimResult>(() =>
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(selections);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(goldLimits);
        ArgumentNullException.ThrowIfNull(pieces);

        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ClaimDazzlementTowerRewards");
        using var tx = write.Transaction;
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.Revision != expected.Revision)
            throw new InvalidOperationException("眩惑领奖角色版本或身份已变化");

        var progress = ReadDazzlementTowerProgress(db, tx, owner.Account, current.Id);
        if (!progress.TryPlanClaim(period, catalog, selections, out var after, out var grants, out var claimedSlots, out ushort error))
        {
            tx.Commit();
            return new(false, error, current, null, progress, []);
        }

        var rewards = grants.Select(row => new InventoryReward(row.ItemId, row.Count)).ToArray();
        var grant = InventoryRewardGrantService.TryGrantBatch(current, rewards, items, goldLimits, pieces, utcNow, allowOverflowMail: false);
        if (!grant.Accepted || grant.Plan is not { } plan)
        {
            tx.Commit();
            return new(false, grant.Error == 0 ? (ushort)17 : grant.Error, current, null, progress, []);
        }

        if (plan.Changed)
            WriteInventory(db, tx, owner, current.Id, plan, plan.After);
        WriteDazzlementTowerProgress(db, tx, owner.Account, current.Id, after);
        if (claimedSlots.Length > 0 && current.ActiveMainQuests.Any(quest => quest is { QuestId: 6403, ConditionState: not 0 }))
        {
            var active = current.ActiveMainQuests.Select(quest => quest.QuestId == 6403
                ? quest with { ConditionState = 0 } : quest).ToArray();
            WriteQuestConditions(db, tx, current.Id, current.ActiveMainQuests, active);
        }
        var updated = Require(db, tx, owner.Account, expected.Name);
        tx.Commit();
        return new(true, 0, updated, plan.Changed ? plan : null, after, claimedSlots);
    });
}
