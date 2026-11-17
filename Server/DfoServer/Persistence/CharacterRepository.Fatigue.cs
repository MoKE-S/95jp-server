using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{

    static void CreateFatigue(DbConnection db, DbTransaction tx, string account, ushort id)
    {
        ushort maximum = ReadAccountWallet(db, account, tx).ContractExpiry(56) > DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            ? CharacterFatigueState.BlackDiamondMaximum : CharacterFatigueState.OrdinaryMaximum;
        InsertFatigueState(db, tx, account, id, maximum, FatigueDailyReset.Day(DateTimeOffset.UtcNow, TimeZoneInfo.Local));
    }

    public Character ResetDailyFatigue(AccountOwners.Lease owner, Character expected, int day, DateTimeOffset now) => owner.Execute(() =>
    {
        if (expected.Fatigue is not { } before || day <= before.ResetDay) return expected;
        var target = FatigueDailyReset.Restore(before, day, expected.BlackDiamondExpiresAt > now.ToUnixTimeSeconds());
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ResetDailyFatigue", deferred: true);
        using var tx = write.Transaction;

        var participantResult = ResetDailyFatigueInTransaction(db, tx, out bool commit, owner, expected, day, now);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character ResetDailyFatigueInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, int day, DateTimeOffset now)
    {
        commit = false;
        if (expected.Fatigue is not { } before || day <= before.ResetDay) return expected;
        var target = FatigueDailyReset.Restore(before, day, expected.BlackDiamondExpiresAt > now.ToUnixTimeSeconds());
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", expected.Revision);
        GuildBind(command, "@name", expected.Name);
        command.CommandText = db is SqliteConnection ? "SELECT revision FROM characters WHERE id=@id AND account=@account AND name=@name" :
            "SELECT revision FROM characters WHERE id=@id AND account=@account AND __r95_name_key=" + CharacterDirectorySchema.NameKey("@name");
        if (command.ExecuteScalar() is not long revision || revision != expected.Revision || ReadFatigue(db, expected.Id, tx) != before ||
            ReadAccountWallet(db, owner.Account, tx).ContractExpiry(56) != expected.BlackDiamondExpiresAt)
            throw new InvalidOperationException("每日疲劳恢复的角色或资格快照已变化");
        if (growthCatalog?.FatigueBattery is { } battery && before.ResetDay > 0)
        {
            command.CommandText = "SELECT COUNT(*) FROM characters WHERE account=@account AND level>=@level";
            GuildBind(command, "@level", DfoServer.GameWorld.Characters.CharacterGrowthCatalog.MaximumSupportedLevel);
            int endLevels = checked((int)(long)command.ExecuteScalar()!);
            var charged = FatigueBattery.Recharge(before, battery, expected.Level, endLevels, day - before.ResetDay);
            target = target with { BatteryCharging = charged.BatteryCharging, BatteryBuff = charged.BatteryBuff };
        }
        GuildBind(command, "@day", day);
        GuildBind(command, "@maximum", target.Maximum);
        GuildBind(command, "@remaining", target.Remaining);
        command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("每日疲劳恢复revision冲突");
        command.CommandText = "UPDATE character_fatigue SET used=0,maximum=@maximum,remaining=@remaining WHERE character_id=@id AND account=@account";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("每日疲劳恢复缺少原owner");
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_fatigue_reset_days(character_id,service_day) VALUES(@id,@day)
            ON CONFLICT(character_id) DO UPDATE SET service_day=excluded.service_day
            WHERE service_day<excluded.service_day
            """ : "UPDATE character_fatigue_reset_days SET service_day=@day WHERE character_id=@id AND (service_day<@day); INSERT INTO character_fatigue_reset_days(character_id,service_day) SELECT @id,@day WHERE NOT EXISTS(SELECT 1 FROM character_fatigue_reset_days WHERE character_id=@id)");
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("每日疲劳恢复日戳冲突");
        WriteFatigueBattery(db, tx, owner.Account, expected.Id, target);
        // 只改疲劳与版本，不在每日定时器的writer内重载两遍整套角色资产。
        var committed = expected with { Fatigue = target, Revision = checked(expected.Revision + 1) };
        commit = true;
        return committed;
    }

    public Character GrantBlackDiamondFatigue(AccountOwners.Lease owner, Character expected, DateTimeOffset now) => owner.Execute(() =>
    {
        bool expand = expected.Fatigue?.Maximum == CharacterFatigueState.OrdinaryMaximum;
        if (expected.BlackDiamondExpiresAt <= now.ToUnixTimeSeconds() ||
            !expand && expected.Inventory.StaminaUntil == 0) return expected;
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.GrantBlackDiamondFatigue", deferred: true);
        using var tx = write.Transaction;

        var participantResult = GrantBlackDiamondFatigueInTransaction(db, tx, out bool commit, owner, expected, now);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character GrantBlackDiamondFatigueInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, DateTimeOffset now)
    {
        commit = false;
        bool expand = expected.Fatigue?.Maximum == CharacterFatigueState.OrdinaryMaximum;
        if (expected.BlackDiamondExpiresAt <= now.ToUnixTimeSeconds() ||
            !expand && expected.Inventory.StaminaUntil == 0) return expected;
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.Revision != expected.Revision || current.Fatigue != expected.Fatigue ||
            current.BlackDiamondExpiresAt != expected.BlackDiamondExpiresAt || current.Inventory.StaminaUntil != expected.Inventory.StaminaUntil)
            throw new InvalidOperationException("黑钻疲劳补齐的原角色快照已变化");
        using var query = db.CreateCommand();
        query.Transaction = tx;
        GuildBind(query, "@id", current.Id);
        GuildBind(query, "@account", owner.Account);
        GuildBind(query, "@revision", current.Revision);
        // 选角显式修复旧版误罚，与疲劳补齐共用一次事务；普通读取仍保持只读。
        query.CommandText = "UPDATE characters SET revision=revision+1,stamina_until=0 WHERE id=@id AND account=@account AND revision=@revision";
        if (query.ExecuteNonQuery() != 1) throw new InvalidOperationException("黑钻疲劳补齐revision冲突");
        if (expand)
        {
            var target = current.Fatigue!.GrantBlackDiamondCapacity();
            GuildBind(query, "@maximum", target.Maximum);
            GuildBind(query, "@remaining", target.Remaining);
            query.CommandText = "UPDATE character_fatigue SET maximum=@maximum,remaining=@remaining WHERE character_id=@id AND account=@account";
            if (query.ExecuteNonQuery() != 1) throw new InvalidOperationException("黑钻疲劳补齐缺少原owner");
        }
        var committed = Require(db, tx, owner.Account, current.Name);
        commit = true;
        return committed;
    }

    public Character ConsumeDungeonRoomFatigue(AccountOwners.Lease owner, Character expected, SinglePlayerDungeonRun run, TimeProvider? battlePassClock = null,
        DfoServer.Game.Inventory.Models.InventoryItem? energySource = null) => owner.Execute(() =>
    {
        var snapshot = run.Snapshot;
        var identity = snapshot.Identity;
        var state = expected.Fatigue ?? throw new InvalidOperationException("普通副本疲劳owner未初始化");
        state.Validate();
        bool ordinary = run.Entry.UsesRoomFatigue;
        string rule = CharacterFatigueState.NormalRoomRuleId;
        // 基数与 Run 的应耗统计一致；燃烧仍只在账本乘 2。0 视为普通 1 点。
        ushort basis = run.Entry.RoomFatigueCost == 0 ? (ushort)1 : run.Entry.RoomFatigueCost;
        ushort amount = DfoServer.Game.PcRoom.FatigueAccelerationRules.Cost(basis, run.FatigueAccelerationPercent);
        if (!ordinary || run.CurrentMonsterPlan.Room.Map != snapshot.CurrentMap ||
            snapshot.Phase != SinglePlayerDungeonPhase.Loading || identity.CharacterId != expected.Id ||
            identity.InstanceId == Guid.Empty || identity.TaskAttempt != expected.DungeonState?.LastAttempt)
            throw new InvalidDataException("疲劳扣点需要本服已准入实例的真实首次房间加载");
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ConsumeDungeonRoomFatigue", deferred: true);
        using var tx = write.Transaction;
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.DungeonState != expected.DungeonState)
            throw new InvalidOperationException("扣点实例或角色已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$account", owner.Account);
        var receipts = DungeonTransientReceipts.Get(owner, identity);
        if (receipts.Fatigue.TryGetValue(snapshot.CurrentMap.Id, out var saved) && saved.Committed)
        {
            if (saved.Rule != rule || saved.After != saved.Before.ConsumeOrdinaryRoom(amount))
                throw new InvalidDataException("房间扣点缓存的原始规则或余额变化");
            if (current.Revision == expected.Revision && current.Fatigue == state) return expected;
            if (expected.Revision != saved.BeforeRevision || current.Revision != saved.Revision ||
                saved.Before != state || current.Fatigue != saved.After)
                throw new InvalidOperationException("已提交扣点的原快照精确恢复失效");
            return current;
        }
        if (current.Revision != expected.Revision || current.Fatigue != state)
            throw new InvalidOperationException("扣点的原revision或疲劳owner已变化");
        var target = state.ConsumeOrdinaryRoom(amount);
        var energy = DfoServer.Game.Inventory.Services.QuickSlotEquipmentEnergy.Plan(expected, expected.Inventory,
            energySource, state.Remaining - target.Remaining);
        if (energy is not null)
            current = CommitInventoryInTransaction(db, tx, owner, current, expected, energy);
        else
        {
            command.Parameters.AddWithValue("$revision", expected.Revision);
            command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=$id AND account=$account AND revision=$revision";
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("首次房间扣点revision冲突");
        }
        command.Parameters.AddWithValue("$used", target.Used);
        command.Parameters.AddWithValue("$remaining", target.Remaining);
        command.CommandText = "UPDATE character_fatigue SET used=$used,remaining=$remaining WHERE character_id=$id AND account=$account";
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("首次房间扣点缺少原疲劳owner");
        WriteFatigueBattery(db, tx, owner.Account, expected.Id, target);
        ApplyBattlePassDungeonActivity(db,tx,owner.Account,DfoServer.Game.BattlePass.BattlePassDungeonActivity.PrepareFatigue(
            identity,"room",snapshot.CurrentMap.Id,state,target,battlePassClock ?? TimeProvider.System));
        var committed = Require(db, tx, owner.Account, expected.Name, current.Inventory);
        var cached = new DungeonTransientFatigue(rule, expected.Revision, state, target);
        receipts.Fatigue[snapshot.CurrentMap.Id] = cached;
        tx.Commit();
        cached.Committed = true;
        return committed;
    });

    static void WriteFatigueBattery(DbConnection db, DbTransaction tx, string account, ushort id, CharacterFatigueState state)
    {
        state.Validate();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_fatigue_battery(character_id,charging,buff)
              SELECT character_id,@charging,@buff FROM character_fatigue WHERE character_id=@id AND account=@account
            ON CONFLICT(character_id) DO UPDATE SET charging=excluded.charging,buff=excluded.buff
            """ : "UPDATE character_fatigue_battery b JOIN character_fatigue f ON f.character_id=b.character_id SET b.charging=@charging,b.buff=@buff WHERE f.character_id=@id AND f.account=@account; INSERT INTO character_fatigue_battery(character_id,charging,buff) SELECT character_id,@charging,@buff FROM character_fatigue WHERE character_id=@id AND account=@account AND NOT EXISTS(SELECT 1 FROM character_fatigue_battery WHERE character_id=@id)");
        GuildBind(command, "@id", id);
        GuildBind(command, "@account", account);
        GuildBind(command, "@charging", state.BatteryCharging);
        GuildBind(command, "@buff", state.BatteryBuff);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("疲劳蓄电池缺少原owner");
    }
}
