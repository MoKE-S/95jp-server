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
        return ReadDazzlementTower(db, null, owner.Account);
    });

    public (DazzlementTowerState State, DazzlementWeeklyProgress Progress) LoadDazzlementTowerSnapshot(AccountOwners.Lease owner,
        ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = db.BeginRead();
        var snapshot = (ReadDazzlementTower(db, tx, owner.Account), ReadDazzlementProgress(db, tx, owner.Account, characterId));
        tx.Commit();
        return snapshot;
    });

    static DazzlementWeeklyProgress ReadDazzlementProgress(SqliteConnection db, SqliteTransaction tx, string account, ushort id)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json
            FROM character_dazzlement_tower_progress WHERE character_id=$id
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return DazzlementWeeklyProgress.Initial(0);
        var slots = JsonSerializer.Deserialize<ImmutableArray<DazzlementSelectSlot>>(reader.GetString(5));
        var stash = JsonSerializer.Deserialize<ImmutableArray<DazzlementStashEntry>>(reader.GetString(6));
        if (reader.GetString(0) != account || slots.IsDefault || slots.Length != 3 || stash.IsDefault ||
            stash.Any(item => !item.IsEmpty && (item.ItemId <= 0 || item.Count <= 0)))
            throw new InvalidDataException("眩惑进度归属或储物箱内容无效");
        return new(reader.GetInt32(1), checked((byte)reader.GetInt32(2)), reader.GetInt32(3), reader.GetBoolean(4), slots, stash);
    }

    static void WriteDazzlementProgress(SqliteConnection db, SqliteTransaction tx, string account, ushort id, DazzlementWeeklyProgress state)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO character_dazzlement_tower_progress(character_id,account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json)
            VALUES($id,$account,$week,$floors,$basic,$claimed,$slots,$stash)
            ON CONFLICT(character_id) DO UPDATE SET week=excluded.week,cleared_floors=excluded.cleared_floors,
              basic_reward_count=excluded.basic_reward_count,basic_reward_claimed=excluded.basic_reward_claimed,
              slots_json=excluded.slots_json,stash_json=excluded.stash_json
            WHERE character_dazzlement_tower_progress.account=excluded.account
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$week", state.Week);
        command.Parameters.AddWithValue("$floors", state.ClearedFloors);
        command.Parameters.AddWithValue("$basic", state.BasicRewardCount);
        command.Parameters.AddWithValue("$claimed", state.BasicRewardClaimed ? 1 : 0);
        command.Parameters.AddWithValue("$slots", JsonSerializer.Serialize(state.Slots));
        command.Parameters.AddWithValue("$stash", JsonSerializer.Serialize(state.Stash));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑进度归属已变化");
    }

    static void ApplyDazzlementClear(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        PreparedDungeonSettlement prepared, bool duplicate)
    {
        if (prepared.Dazzlement is not { } clear) return;
        var identity = prepared.Fact.Identity;
        if (clear.DungeonId != prepared.Fact.DungeonId || clear.Admission.Week != clear.Before.Week ||
            clear.Before.ClearedFloors + 1 != clear.ClearedFloor || clear.After.ClearedFloors != clear.ClearedFloor)
            throw new InvalidDataException("眩惑通关楼层与冻结事实不一致");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$id", identity.CharacterId);
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$instance", identity.InstanceId.ToString("N"));
        command.Parameters.AddWithValue("$event", prepared.EventId.ToString("N"));
        command.Parameters.AddWithValue("$attempt", identity.TaskAttempt);
        command.Parameters.AddWithValue("$week", clear.Admission.Week);
        command.Parameters.AddWithValue("$day", clear.Admission.Day);
        command.Parameters.AddWithValue("$floor", clear.ClearedFloor);
        command.Parameters.AddWithValue("$dungeon", clear.DungeonId);
        command.Parameters.AddWithValue("$basic", clear.BasicRewardCount);
        command.Parameters.AddWithValue("$slot", clear.UnlockedSlot.GetValueOrDefault());
        command.Parameters.AddWithValue("$drops", JsonSerializer.Serialize(clear.StashDrops.Select(drop => new DazzlementStashEntry(drop.ItemId, drop.Count))));
        if (duplicate)
        {
            command.CommandText = """
                SELECT count(*) FROM character_dazzlement_tower_clears WHERE character_id=$id AND account=$account
                  AND instance_id=$instance AND event_id=$event AND task_attempt=$attempt AND week=$week AND game_day=$day
                  AND floor=$floor AND dungeon_id=$dungeon AND basic_reward_count=$basic AND unlocked_slot=$slot AND drops_json=$drops
                """;
            if ((long)command.ExecuteScalar()! != 1) throw new InvalidDataException("眩惑通关重试缺少匹配回执");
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
            VALUES($id,$instance,$account,$event,$attempt,$week,$day,$floor,$dungeon,$basic,$slot,$drops)
            """;
        command.ExecuteNonQuery();
    }

    public DazzlementClaimResult ClaimDazzlementRewards(AccountOwners.Lease owner, Character expected,
        DazzlementTowerAdmission period, DazzlementTowerCatalog catalog, IReadOnlyList<DazzlementRewardSelection> selections,
        ItemCatalog items, GoldLimitCatalog gold, EpicPieceCatalog pieces, DateTimeOffset now) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ClaimDazzlementRewards");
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

    static DazzlementTowerState ReadDazzlementTower(SqliteConnection db, SqliteTransaction? tx, string account)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT b.slot,b.week,b.character_id,b.last_entry_day,c.name,c.job
            FROM account_dazzlement_tower_bindings b LEFT JOIN characters c ON c.id=b.character_id AND c.account=b.account
            WHERE b.account=$account ORDER BY b.slot
            """;
        query.Parameters.AddWithValue("$account", account);
        using var reader = query.ExecuteReader();
        int week = 0;
        var bindings = ImmutableArray.CreateBuilder<DazzlementTowerBinding>();
        while (reader.Read())
        {
            if (week != 0 && week != reader.GetInt32(1)) throw new InvalidDataException("眩惑绑定周不一致");
            week = reader.GetInt32(1);
            if (!reader.IsDBNull(2) && reader.IsDBNull(4)) throw new InvalidDataException("眩惑绑定角色归属损坏");
            bindings.Add(new(reader.GetInt32(0), reader.IsDBNull(2) ? null : checked((ushort)reader.GetInt32(2)), reader.GetInt32(3),
                reader.IsDBNull(4) ? "" : reader.GetString(4), reader.IsDBNull(5) ? (byte)0 : checked((byte)reader.GetInt32(5))));
        }
        return new(week, bindings.ToImmutable());
    }

    static void AdmitDazzlementTower(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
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
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$week", admission.Week);
        if (state.Week != admission.Week)
        {
            // 只在本账号首次新周入场时回收旧名单；删角留下的空槽本周仍占用名额。
            command.CommandText = "DELETE FROM account_dazzlement_tower_bindings WHERE account=$account AND week<$week";
            command.ExecuteNonQuery();
        }
        int slot = state.Week == admission.Week
            ? state.Bindings.SingleOrDefault(row => row.CharacterId == expected.Id)?.Slot ?? state.Bindings.Length + 1 : 1;
        command.Parameters.AddWithValue("$slot", slot);
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$day", admission.Day);
        command.CommandText = """
            INSERT INTO account_dazzlement_tower_bindings(account,slot,week,character_id,last_entry_day)
            VALUES($account,$slot,$week,$id,$day)
            ON CONFLICT(account,slot) DO UPDATE SET last_entry_day=excluded.last_entry_day
            WHERE account_dazzlement_tower_bindings.week=excluded.week
              AND account_dazzlement_tower_bindings.character_id=excluded.character_id
              AND account_dazzlement_tower_bindings.last_entry_day<excluded.last_entry_day
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑绑定或当日资格已变化");
    }
}
