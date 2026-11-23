using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public DazzlementTowerState LoadDazzlementTower(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();

        var participantResult = LoadDazzlementTowerInTransaction(db, null, owner);
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal DazzlementTowerState LoadDazzlementTowerInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner)
    {
        return ReadDazzlementTower(db, tx, owner.Account);
    }

    public (DazzlementTowerState State, DazzlementWeeklyProgress Progress) LoadDazzlementTowerSnapshot(AccountOwners.Lease owner,
        ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);
        var snapshot = (ReadDazzlementTower(db, tx, owner.Account), ReadDazzlementProgress(db, tx, owner.Account, characterId));
        tx.Commit();
        return snapshot;
    });

    static DazzlementWeeklyProgress ReadDazzlementProgress(DbConnection db, DbTransaction tx, string account, ushort id)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json
            FROM character_dazzlement_tower_progress WHERE character_id=@id
            """;
        DirectoryBind(command, "@id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return DazzlementWeeklyProgress.Initial(0);
        var slots = JsonSerializer.Deserialize<ImmutableArray<DazzlementSelectSlot>>(DirectoryName(reader,5));
        var stash = JsonSerializer.Deserialize<ImmutableArray<DazzlementStashEntry>>(DirectoryName(reader,6));
        if (DirectoryName(reader,0) != account || slots.IsDefault || slots.Length != 3 || stash.IsDefault ||
            stash.Any(item => !item.IsEmpty && (item.ItemId <= 0 || item.Count <= 0)))
            throw new InvalidDataException("眩惑进度归属或储物箱内容无效");
        return new(reader.GetInt32(1), checked((byte)reader.GetInt32(2)), reader.GetInt32(3), reader.GetBoolean(4), slots, stash);
    }

    static void WriteDazzlementProgress(DbConnection db, DbTransaction tx, string account, ushort id, DazzlementWeeklyProgress state)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = db is SqliteConnection ? """
            INSERT INTO character_dazzlement_tower_progress(character_id,account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json)
            VALUES(@id,@account,@week,@floors,@basic,@claimed,@slots,@stash)
            ON CONFLICT(character_id) DO UPDATE SET week=excluded.week,cleared_floors=excluded.cleared_floors,
              basic_reward_count=excluded.basic_reward_count,basic_reward_claimed=excluded.basic_reward_claimed,
              slots_json=excluded.slots_json,stash_json=excluded.stash_json
            WHERE character_dazzlement_tower_progress.account=excluded.account
            """ : """
            UPDATE character_dazzlement_tower_progress SET week=@week,cleared_floors=@floors,basic_reward_count=@basic,
              basic_reward_claimed=@claimed,slots_json=@slots,stash_json=@stash WHERE character_id=@id AND account=@account;
            INSERT INTO character_dazzlement_tower_progress(character_id,account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json)
              SELECT @id,@account,@week,@floors,@basic,@claimed,@slots,@stash
              WHERE NOT EXISTS(SELECT 1 FROM character_dazzlement_tower_progress WHERE character_id=@id)
            """;
        DirectoryBind(command, "@id", id);
        DirectoryBind(command, "@account", DirectoryText(db,account));
        DirectoryBind(command, "@week", state.Week);
        DirectoryBind(command, "@floors", state.ClearedFloors);
        DirectoryBind(command, "@basic", state.BasicRewardCount);
        DirectoryBind(command, "@claimed", state.BasicRewardClaimed ? 1 : 0);
        DirectoryBind(command, "@slots", JsonSerializer.Serialize(state.Slots));
        DirectoryBind(command, "@stash", JsonSerializer.Serialize(state.Stash));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑进度归属已变化");
    }

    static void ApplyDazzlementClear(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        PreparedDungeonSettlement prepared, bool duplicate)
    {
        if (prepared.Dazzlement is not { } clear) return;
        var identity = prepared.Fact.Identity;
        if (clear.DungeonId != prepared.Fact.DungeonId || clear.Admission.Week != clear.Before.Week ||
            clear.Before.ClearedFloors + 1 != clear.ClearedFloor || clear.After.ClearedFloors != clear.ClearedFloor)
            throw new InvalidDataException("眩惑通关楼层与冻结事实不一致");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        DirectoryBind(command, "@id", identity.CharacterId);
        DirectoryBind(command, "@account", DirectoryText(db,owner.Account));
        DirectoryBind(command, "@instance", identity.InstanceId.ToString("N"));
        DirectoryBind(command, "@event", prepared.EventId.ToString("N"));
        DirectoryBind(command, "@attempt", identity.TaskAttempt);
        DirectoryBind(command, "@week", clear.Admission.Week);
        DirectoryBind(command, "@day", clear.Admission.Day);
        DirectoryBind(command, "@floor", clear.ClearedFloor);
        DirectoryBind(command, "@dungeon", clear.DungeonId);
        DirectoryBind(command, "@basic", clear.BasicRewardCount);
        DirectoryBind(command, "@slot", clear.UnlockedSlot.GetValueOrDefault());
        DirectoryBind(command, "@drops", JsonSerializer.Serialize(clear.StashDrops.Select(drop => new DazzlementStashEntry(drop.ItemId, drop.Count))));
        if (duplicate)
        {
            command.CommandText = """
                SELECT count(*) FROM character_dazzlement_tower_clears WHERE character_id=@id AND account=@account
                  AND instance_id=@instance AND event_id=@event AND task_attempt=@attempt AND week=@week AND game_day=@day
                  AND floor=@floor AND dungeon_id=@dungeon AND basic_reward_count=@basic AND unlocked_slot=@slot AND drops_json=@drops
                """;
            if (Convert.ToInt64(command.ExecuteScalar()) != 1) throw new InvalidDataException("眩惑通关重试缺少匹配回执");
            return;
        }
        var state = ReadDazzlementTower(db, tx, owner.Account);
        if (state.Week != clear.Admission.Week || !state.Bindings.Any(row => row.CharacterId == identity.CharacterId &&
            row.LastEntryDay == clear.Admission.Day) ||
            !ReadDazzlementProgress(db, tx, owner.Account, identity.CharacterId).ForPeriod(clear.Admission.Week).Matches(clear.Before))
            throw new InvalidOperationException("眩惑入场或储物箱状态已变化");
        WriteDazzlementProgress(db, tx, owner.Account, identity.CharacterId, clear.After);
        command.CommandText = """
            INSERT INTO character_dazzlement_tower_clears(character_id,instance_id,account,event_id,task_attempt,week,game_day,floor,dungeon_id,basic_reward_count,unlocked_slot,drops_json)
            VALUES(@id,@instance,@account,@event,@attempt,@week,@day,@floor,@dungeon,@basic,@slot,@drops)
            """;
        command.ExecuteNonQuery();
    }

    public DazzlementClaimResult ClaimDazzlementRewards(AccountOwners.Lease owner, Character expected,
        DazzlementTowerAdmission period, DazzlementTowerCatalog catalog, IReadOnlyList<DazzlementRewardSelection> selections,
        ItemCatalog items, GoldLimitCatalog gold, EpicPieceCatalog pieces, DateTimeOffset now) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ClaimDazzlementRewards");
        using var tx = write.Transaction;
        var current = Require(db, tx, owner.Account, expected.Name, expected.Inventory);
        if (current.Id != expected.Id || current.Revision != expected.Revision)
            throw new InvalidOperationException("眩惑领奖角色版本或身份已变化");
        var progress = ReadDazzlementProgress(db, tx, owner.Account, current.Id);
        if (progress.PlanClaim(period, catalog, selections) is not { } claim)
            return new DazzlementClaimResult(19, current, null);
        var grant = InventoryRewardGrantService.TryGrantBatch(current, claim.Grants, items, gold, pieces, now);
        if (!grant.Accepted || grant.Plan is not { Changed: true } inventory)
            return new DazzlementClaimResult(grant.Error == 0 ? (ushort)17 : grant.Error, current, null);
        var character = CommitInventoryInTransaction(db, tx, owner, current, expected, inventory);
        WriteDazzlementProgress(db, tx, owner.Account, current.Id, claim.After);
        tx.Commit();
        return new DazzlementClaimResult(0, character, inventory);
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

    static void AdmitDazzlementTower(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        Character expected, DungeonEntryCharge charge)
    {
        if (charge.Dazzlement is not { } admission) return;
        if (admission.Week <= 0 || admission.Day < 0 || charge.Identity.QuestId != 0)
            throw new InvalidDataException("眩惑绑定需要正式入场及有效周期");
        var state = ReadDazzlementTower(db, tx, owner.Account);
        if (state.Rejection(expected.Id, admission) is { } reason) throw new InvalidOperationException(reason);
        if (charge.DazzlementCatalog is { } catalog)
        {
            if (!catalog.DungeonsById.ContainsKey(charge.DungeonId)) throw new InvalidDataException("眩惑入场地图不在抽图目录");
            var progress = ReadDazzlementProgress(db, tx, owner.Account, expected.Id);
            if (progress.EntryRejection(admission, catalog) is { } progressRejection)
                throw new InvalidOperationException(progressRejection);
        }
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@week", admission.Week);
        if (state.Week != admission.Week)
        {
            // 只在本账号首次新周入场时回收旧名单；删角留下的空槽本周仍占用名额。
            command.CommandText = "DELETE FROM account_dazzlement_tower_bindings WHERE account=@account AND week<@week";
            command.ExecuteNonQuery();
        }
        int slot = state.Week == admission.Week
            ? state.Bindings.SingleOrDefault(row => row.CharacterId == expected.Id)?.Slot ?? state.Bindings.Length + 1 : 1;
        GuildBind(command, "@slot", slot);
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@day", admission.Day);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_dazzlement_tower_bindings(account,slot,week,character_id,last_entry_day)
            VALUES(@account,@slot,@week,@id,@day)
            ON CONFLICT(account,slot) DO UPDATE SET last_entry_day=excluded.last_entry_day
            WHERE account_dazzlement_tower_bindings.week=excluded.week
              AND account_dazzlement_tower_bindings.character_id=excluded.character_id
              AND account_dazzlement_tower_bindings.last_entry_day<excluded.last_entry_day
            """ : "UPDATE account_dazzlement_tower_bindings SET last_entry_day=@day WHERE account=@account AND slot=@slot AND (account_dazzlement_tower_bindings.week=@week AND account_dazzlement_tower_bindings.character_id=@id AND account_dazzlement_tower_bindings.last_entry_day<@day); INSERT INTO account_dazzlement_tower_bindings(account,slot,week,character_id,last_entry_day) SELECT @account,@slot,@week,@id,@day WHERE NOT EXISTS(SELECT 1 FROM account_dazzlement_tower_bindings WHERE account=@account AND slot=@slot)");
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑绑定或当日资格已变化");
    }
}
