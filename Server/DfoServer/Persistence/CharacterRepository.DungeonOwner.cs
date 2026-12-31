using System.Data.Common;
using DfoServer.Game.Accounts;
using System.Text.Json;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IPartyDungeonStore
{
    bool IPartyDungeonStore.SupportsConcurrentDeathWrites => database is MariaDbAccountDatabase;

    public const uint GrowthCapsuleFullExperience = 10_000_000;

    public Character ClaimGrowthCapsule(AccountOwners.Lease owner, Character expected, uint requiredExperience = GrowthCapsuleFullExperience) => owner.Execute(() =>
    {
        var state = expected.DungeonState ?? throw new InvalidOperationException("成长胶囊缺少角色附属状态");
        if (state.GrowthCapsuleExperience < requiredExperience)
            throw new InvalidOperationException("成长胶囊经验未满");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ClaimGrowthCapsule");
        using var tx = write.Transaction;

        var participantResult = ClaimGrowthCapsuleInTransaction(db, tx, out bool commit, owner, expected, requiredExperience);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character ClaimGrowthCapsuleInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, uint requiredExperience = GrowthCapsuleFullExperience)
    {
        commit = false;
        var state = expected.DungeonState ?? throw new InvalidOperationException("成长胶囊缺少角色附属状态");
        if (state.GrowthCapsuleExperience < requiredExperience)
            throw new InvalidOperationException("成长胶囊经验未满");
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.Revision != expected.Revision || current.DungeonState != state)
            throw new InvalidOperationException("成长胶囊角色状态已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", expected.Revision);
        GuildBind(command, "@oldCapsule", state.GrowthCapsuleExperience);
        GuildBind(command, "@newCapsule", state.GrowthCapsuleExperience - requiredExperience);
        command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("成长胶囊revision冲突");
        command.CommandText = """
            UPDATE character_dungeon_state SET capsule_experience=@newCapsule
            WHERE character_id=@id AND account=@account AND capsule_experience=@oldCapsule
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("成长胶囊经验已变化");
        var committed = Require(db, tx, owner.Account, expected.Name);
        commit = true;
        return committed;
    }

    public Character ReserveDungeonAttempt(AccountOwners.Lease owner, Character expected, uint nextObjectKey,
        WeeklyDungeonEntry? weekly = null) => ReserveDungeonEntry(owner, expected, nextObjectKey, weekly).Character;

    public DungeonEntryCommit ReserveDungeonEntry(AccountOwners.Lease owner, Character expected, uint nextObjectKey,
        WeeklyDungeonEntry? weekly = null) => owner.Execute(() =>
    {
        var state = ReservationState(expected, nextObjectKey);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ReserveDungeonAttempt");
        using var tx = write.Transaction;

        var participantResult = ReserveDungeonEntryInTransaction(db, tx, out bool commit, owner, expected, nextObjectKey, weekly);
        if (commit) { DungeonEntryAttempt.BeginCommit(); tx.Commit(); }
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal DungeonEntryCommit ReserveDungeonEntryInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, uint nextObjectKey, WeeklyDungeonEntry? weekly = null)
    {
        commit = false;
        var state = ReservationState(expected, nextObjectKey);
        ReserveInTransaction(db, tx, owner, expected, expected.Revision, state, nextObjectKey, weekly: weekly);
        var committed = Require(db, tx, owner.Account, expected.Name);
        var membership = ReadDungeonGuildMembership(db, tx, expected.Id);
        commit = true;
        return new DungeonEntryCommit(committed, null) { GuildMembership = membership };
    }

    // #510/#511 入场票、入场一次性疲劳与尝试号预留同一写事务：任一步失败整笔回滚，重复请求或提交失败都不会只扣一半。
    public DungeonEntryCommit CommitDungeonEntry(AccountOwners.Lease owner, Character expected, uint nextObjectKey, DungeonEntryCharge charge) => owner.Execute(() =>
    {
        if (charge.Marriage is not null || charge.DungeonId == MarriageDungeonAdmission.DungeonId)
            throw new InvalidOperationException("夫妻副本只能通过双方原子入场");
        if (charge.IsEmpty) throw new InvalidDataException("单人无费用入场使用原对象预留合同");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitDungeonEntry");
        using var tx = write.Transaction;
        var committed = CommitDungeonEntryInTransaction(db, tx, owner, expected, nextObjectKey, charge, out var cachedFatigue);
        // SQL等待也可能跨06:00，真正提交前再次检查，旧日整笔回滚。
        charge.Practice?.RequireCurrentDay();
        DungeonEntryAttempt.BeginCommit();
        tx.Commit();
        InstallEntryFatigue(owner, charge, cachedFatigue);
        return committed;
    });

    internal DungeonEntryCommit CommitDungeonEntryInTransaction(DbConnection db, DbTransaction tx,
        AccountOwners.Lease owner, Character expected, uint nextObjectKey, DungeonEntryCharge charge, out DungeonTransientFatigue? cachedFatigue,
        DungeonIncountUsage? partyCounted = null)
    {
        charge.Practice?.RequireCurrentDay();
        var requiredEvent = charge.RequiredEvent;
        bool epicRoad = charge.DungeonId is 400000097 or 400000098;
        if (epicRoad && requiredEvent?.Schedule.EventId != Game.Events.ServerEventService.EpicRoadId)
            throw new DungeonEventAdmissionRejectedException();
        // 所有活动复用同一次事务内复验，仍由各自入口处理拒绝。
        if (requiredEvent is not null && !requiredEvent.Matches(ServerEventRepository.Read(db, tx, requiredEvent.Schedule.EventId)))
        {
            if (epicRoad) throw new DungeonEventAdmissionRejectedException();
            throw new DfoServer.Game.Inventory.Models.InventoryEventRejectedException();
        }
        var state = ReservationState(expected, nextObjectKey);
        var identity = charge.Identity;
        if (identity.CharacterId != expected.Id || identity.InstanceId == Guid.Empty || identity.Epoch <= 0 ||
            identity.TaskAttempt != state.LastAttempt + 1 || charge.MapId <= 0)
            throw new InvalidDataException("入场费用需要本次待安装实例的身份");
        AdmitOrdinaryLuke(db, tx, owner, expected, charge);
        AdmitPreyNormal(db, tx, owner, expected, charge);
        AdmitAntonNormal(db, tx, owner, expected, charge);
        if (charge.SingleBinding is { } single)
        {
            if (!single.Group.Dungeons.Contains(charge.DungeonId)) throw new InvalidDataException("单人绑定副本与原入场不符");
            BindSingleDungeonInTransaction(db, tx, owner, expected, single);
        }
        AdmitDazzlementTower(db, tx, owner, expected, charge);
        AdmitGuildDungeon(db, tx, expected.Id, charge);
        CharacterFatigueState? fatigueBefore = null, fatigueAfter = null;
        if (charge.Fatigue > 0)
        {
            fatigueBefore = expected.Fatigue ?? throw new InvalidOperationException("入场疲劳需要已初始化的疲劳owner");
            fatigueAfter = fatigueBefore.ConsumeAtEntry(charge.Fatigue);
        }
        DungeonIncountCommit? counted = null;
        if (charge.Dimension is { } dimension)
        {
            var storedUsage = ReadDungeonIncount(db, tx, expected.Id, owner.Account, dimension.Catalog.DailyRow.CountKey, dimension.Period);
            var normalizedUsage = DimensionDungeonAdmission.NormalizeLegacyOverflow(storedUsage,
                dimension.Catalog.BaseDailyLimit, dimension.ExtraEntries);
            if (normalizedUsage != storedUsage)
            {
                using var normalize = db.CreateCommand();
                normalize.Transaction = tx;
                normalize.CommandText = """
                    UPDATE character_dungeon_incount SET daily_used=@daily
                    WHERE character_id=@id AND account=@account AND dungeon=@dungeon AND day=@day;
                    """;
                GuildBind(normalize, "@daily", normalizedUsage.DailyUsed);
                GuildBind(normalize, "@id", expected.Id);
                GuildBind(normalize, "@account", owner.Account);
                GuildBind(normalize, "@dungeon", dimension.Catalog.DailyRow.CountKey);
                GuildBind(normalize, "@day", dimension.Period.Day);
                normalize.ExecuteNonQuery();
                storedUsage = normalizedUsage;
            }
            var wantedUsage = partyCounted is null ? dimension.DailyBefore :
                new DungeonIncountUsage(checked(dimension.DailyBefore.DailyUsed + 1), checked(dimension.DailyBefore.WeeklyUsed + 1));
            if (dimension.DungeonId != charge.DungeonId ||
                partyCounted is { } actualUsage && actualUsage != wantedUsage ||
                storedUsage != wantedUsage)
                throw new InvalidOperationException("异界入场计数已变化，不能提交旧抽样");
            if (dimension.HiddenCharge is { } hidden)
            {
                if (ReadDungeonIncount(db, tx, expected.Id, owner.Account, hidden.Dungeon, hidden.Period) != hidden.ExpectedUsage ||
                    CommitDungeonIncountInTransaction(db, tx, owner, expected, hidden.Dungeon, hidden.Period, hidden.Row, null, [], true) is null)
                    throw new InvalidOperationException("异界隐藏领主周额度已变化");
            }
        }
        if (charge.Incount is { } incount)
            counted = CommitDungeonIncountInTransaction(db, tx, owner, expected,
                incount.Dungeon, incount.Period, incount.Row, null, incount.Account, incount.Increment) ??
                throw new InvalidOperationException("入场次数在提交前已用尽");
        var payment = charge.InventoryPayment;
        var energy = DfoServer.Game.Inventory.Services.QuickSlotEquipmentEnergy.Plan(expected, payment?.After ?? expected.Inventory,
            charge.QuickSlotEnergySource, fatigueBefore is not null && fatigueAfter is not null ? fatigueBefore.Remaining - fatigueAfter.Remaining : 0);
        if (energy is not null) payment = payment is null ? energy : payment.WithAfter(energy.After);
        var admissionExpected = expected;
        if (payment is { } items)
        {
            ValidateInventoryPlan(expected, items);
            var current = RequireDungeonEntryCharacter(db, tx, owner, expected, expected.Revision, state, fatigueBefore, reuseInventory: true);
            // 扣票会合法刷新任务条件；先核对原抽样，再保留同事务提交后的完整事实。
            admissionExpected = CommitInventoryInTransaction(db, tx, owner, current, expected, items);
        }
        long revision = admissionExpected.Revision;
        ReserveInTransaction(db, tx, owner, admissionExpected, revision, state, nextObjectKey, fatigueBefore, charge.Weekly);
        var practice = charge.Practice is { } admission ? CommitPracticeEntry(db, tx, owner, expected, admission) : null;
        CommitTagEvildomAdmission(db, tx, owner, expected, charge, checked(revision + 1));
        CommitImperialArenaAdmission(db, tx, owner, expected, charge, checked(revision + 1));
        CommitMockBattleAdmission(db, tx, owner, expected, charge);
        CommitHopeAdmission(db, tx, owner, expected, charge, checked(revision + 1));
        CommitGriefEntry(db, tx, owner, expected, charge, checked(revision + 1));
        WriteSpecialEntry(db, tx, owner, expected, charge, checked(revision + 1));
        if (fatigueBefore is not null && fatigueAfter is not null)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            GuildBind(command, "@id", expected.Id);
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@used", fatigueAfter.Used);
            GuildBind(command, "@remaining", fatigueAfter.Remaining);
            command.CommandText = "UPDATE character_fatigue SET used=@used,remaining=@remaining WHERE character_id=@id AND account=@account";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("入场疲劳缺少原疲劳owner");
            WriteFatigueBattery(db, tx, owner.Account, expected.Id, fatigueAfter);
            ApplyBattlePassDungeonActivity(db,tx,owner.Account,DfoServer.Game.BattlePass.BattlePassDungeonActivity.PrepareFatigue(
                identity,"entry",charge.MapId,fatigueBefore,fatigueAfter,charge.BattlePassMissionClock));
        }
        var committed = Require(db, tx, owner.Account, expected.Name);
        cachedFatigue = fatigueBefore is not null && fatigueAfter is not null
            ? new(charge.Hope is null ? CharacterFatigueState.StartDungeonRuleId : "operation-hope-first-area-v1", revision, fatigueBefore, fatigueAfter) : null;
        return new DungeonEntryCommit(committed, charge.Incount?.Row is not null ? counted?.Usage : null)
            { GuildMembership = ReadDungeonGuildMembership(db, tx, expected.Id), Practice = practice };
    }

    static DfoServer.Game.Guild.GuildDungeonMembership ReadDungeonGuildMembership(DbConnection db, DbTransaction tx, ushort id)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT guild_id,joined_at_unix FROM guild_members WHERE character_id=@id";
        DirectoryBind(command, "@id", id);
        using var row = command.ExecuteReader();
        return row.Read() ? new(id, checked((uint)row.GetInt64(0)), row.GetInt64(1)) : new(id, 0, 0);
    }

    public PartyDungeonEntryCommit[] CommitPartyDungeonEntry(IReadOnlyList<PartyDungeonReservation> reservations)
    {
        var fiendwarCommit = reservations.FirstOrDefault()?.FiendwarCommit;
        var fiendwarTarget = reservations.FirstOrDefault()?.FiendwarTarget;
        if ((fiendwarCommit is null) != (fiendwarTarget is null) ||
            reservations.Any(row => row.FiendwarCommit != fiendwarCommit || row.FiendwarTarget != fiendwarTarget))
            throw new InvalidDataException("漩涡组队入场提交能力不属于同一原Run");
        if (reservations.Any(r => r.Charge.Practice is not null))
            throw new InvalidOperationException("组队入场不支持练习模式");
        if (reservations.Count is < 1 or > 4 || reservations.Select(r => r.Charge.Identity.InstanceId).Distinct().Count() != 1)
            throw new InvalidDataException("组队入场需要同一实例的一至四个当前成员");
        return AccountOwners.Lease.ExecuteGroup(reservations.Select(r => (r.Owner, r.Expected.Id)).ToArray(), () =>
        {
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.CommitPartyDungeonEntry");
            using var tx = write.Transaction;
            var result = CommitPartyDungeonEntryInTransaction(db, tx, reservations, out var fatigue);
            DungeonEntryAttempt.BeginCommit();
            if (fiendwarCommit is null) tx.Commit();
            else fiendwarCommit(reservations[0].Charge.Identity.InstanceId, fiendwarTarget!, tx.Commit);
            for (int i = 0; i < reservations.Count; i++)
                InstallEntryFatigue(reservations[i].Owner, reservations[i].Charge, fatigue[i]);
            return result;
        });
    }

    // 数据候选只参与原事务；Run提交能力和临时疲劳的安装仍由外层确认COMMIT后处理。
    internal PartyDungeonEntryCommit[] CommitPartyDungeonEntryInTransaction(System.Data.Common.DbConnection db,
        System.Data.Common.DbTransaction tx, IReadOnlyList<PartyDungeonReservation> reservations,
        out DungeonTransientFatigue?[] fatigue)
    {
        if (reservations.Count is < 1 or > 4 || reservations.Select(r => r.Charge.Identity.InstanceId).Distinct().Count() != 1 ||
            reservations.Any(r => r.Charge.Practice is not null))
            throw new InvalidDataException("组队入场需要同一已冻结实例与原成员");
            int? lukeDay = reservations[0].Charge.OrdinaryLukeEntry?.OrdinaryLukeDay;
            if (reservations.Any(r => r.Charge.OrdinaryLukeEntry?.OrdinaryLukeDay != lukeDay))
                throw new InvalidDataException("组队普通卢克成员必须冻结同一入场业务日");
            var anton = reservations[0].Charge.AntonNormalEntry?.AntonNormal;
            if (reservations.Any(r => r.Charge.AntonNormalEntry?.AntonNormal != anton))
                throw new InvalidDataException("组队普通安徒恩成员必须冻结同一业务日、分支与资源");
            var prey = reservations[0].Charge.PreyNormalEntry?.PreyNormal;
            if (reservations.Any(r => r.Charge.PreyNormalEntry?.PreyNormal != prey))
                throw new InvalidDataException("组队普通普雷成员必须冻结同一业务日、分支与资源");
            if (reservations.Any(r => r.Charge.Marriage is not null || r.Charge.DungeonId == MarriageDungeonAdmission.DungeonId))
            {
                var admission = reservations[0].Charge.Marriage;
                var members = reservations.Select(row => row.Expected.Id).ToArray();
                if (admission is null || reservations.Count != 2 || reservations.Any(row => row.Charge.Marriage != admission ||
                    row.Charge.DungeonId != MarriageDungeonAdmission.DungeonId || !admission.HasTicketPayment(row.Charge.Items) ||
                    row.Charge.Fatigue != 0) || members.Any(member => !admission.Matches(ReadMarriage(db, tx, member), members)))
                    throw new InvalidOperationException("夫妻副本入场关系、成员或版本已变化");
            }
            var result = new PartyDungeonEntryCommit[reservations.Count];
            var memberships = new DfoServer.Game.Guild.GuildDungeonMembership[reservations.Count];
            fatigue = new DungeonTransientFatigue?[reservations.Count];
            var quotaSettings = RaidLimits.Current;
            for (int i = 0; i < reservations.Count; i++)
            {
                var r = reservations[i];
                var count = r.Incount;
                var counted = count is null ? null : CommitDungeonIncountInTransaction(db, tx, r.Owner, r.Expected,
                    count.Dungeon, count.Period, count.Row, null, count.Account, count.Increment, check: true, limitSnapshot: quotaSettings);
                if (count is not null && counted is null) throw new InvalidOperationException("组队成员入场次数已变化");
                var character = CommitDungeonEntryInTransaction(db, tx, r.Owner, r.Expected, r.NextObjectKey, counted?.QuotaExempt == true ? r.Charge with { Weekly = null } : r.Charge, out fatigue[i], counted?.Usage);
                memberships[i] = character.GuildMembership!;
                result[i] = new(character.Character, r.Charge.Dimension is null && counted is not null && count is { Increment: true, Row: { } row }
                    ? [.. DungeonIncountPolicy.EntryViews(counted.QuotaExempt ? row with { Unlimited = true } : row, counted.Usage, r.Charge.Hope is not null)] : [])
                    { QuotaExempt = counted?.QuotaExempt == true };
            }
            var frozenMemberships = System.Collections.Immutable.ImmutableArray.CreateRange(memberships);
            CommitEvildomWarEntryInTransaction(db, tx, reservations, result);
            long enteredAt = reservations[0].Charge.BattlePassMissionClock.GetUtcNow().ToUnixTimeSeconds();
            for (int i = 0; i < result.Length; i++)
                result[i] = result[i] with { GuildMemberships = frozenMemberships, EnteredAt = enteredAt };
            return result;
    }
    public Character[] CommitPartyDungeonExit(IReadOnlyList<PartyDungeonExitReservation> reservations) =>
        AccountOwners.Lease.ExecuteGroup(reservations.Select(r => (r.Owner, r.Expected.Id)).ToArray(), () =>
        {
            using var db = database.Open();
            if (reservations.All(r => !r.Changed)) return CommitPartyDungeonExitInTransaction(db, null, reservations);
            using var write = database.BeginWrite(db, "CharacterRepository.CommitPartyDungeonExit");
            using var tx = write.Transaction;
            var result = CommitPartyDungeonExitInTransaction(db, tx, reservations);
            tx.Commit();
            return result;
        });

    internal Character[] CommitPartyDungeonExitInTransaction(System.Data.Common.DbConnection db,
        System.Data.Common.DbTransaction? tx, IReadOnlyList<PartyDungeonExitReservation> reservations)
    {
        var unchanged = Validate();
        if (reservations.All(r => !r.Changed)) return unchanged;
        if (tx is null) throw new InvalidOperationException("组队退场写入必须参与原事务");
            var result = reservations.Select(r =>
            {
                var character = r.Position != r.Expected.Position || r.ReturnPosition is { } back && back != r.Expected.Return || r.Inventory is not null
                    ? SaveInTransaction(db,tx,r.Owner,r.Expected,r.Position,r.ReturnPosition ?? r.Expected.Return,r.Inventory) : r.Expected;
                return r.Hope is { } hope
                    ? ClearOperationHopeAcceptancesInTransaction(db,tx,r.Owner,character,hope.Catalog,[hope.Acceptance]) : character;
            }).ToArray();
        return result;

        Character[] Validate()
        {
                foreach (var r in reservations)
                {
                    using var command = db.CreateCommand();
                    command.Transaction = tx;
                    command.CommandText = "SELECT revision FROM characters WHERE id=@id AND account=@account";
                    GuildBind(command, "@id", r.Expected.Id);
                    GuildBind(command, "@account", r.Owner.Account);
                    if (command.ExecuteScalar() is not long revision || revision != r.Expected.Revision)
                        throw new InvalidOperationException("组队退场前角色revision已变化");
                }
                return reservations.Select(r => r.Expected).ToArray();
        }
    }

    public Character[]? TryCommitPartyDungeonRecoveryExit(IReadOnlyList<PartyDungeonExitReservation> reservations, out string? failureReason)
    {
        failureReason = null;
        try { return CommitPartyDungeonExit(reservations); }
        catch (SqliteException error) when (!SqliteBusyRetry.IsBusy(error))
        {
            // 原提交栈已退出并完整回滚；保留暂停Run及连接，让原成员稍后重试。
            // SQLBUSY仍交给原分派层有界重试，不在这里另建循环。
            failureReason = error.Message;
            return null;
        }
    }

    internal static void InstallEntryFatigue(AccountOwners.Lease owner, DungeonEntryCharge charge, DungeonTransientFatigue? fatigue)
    {
        if (fatigue is null) return;
        fatigue.Committed = true;
        var receipts = DungeonTransientReceipts.Get(owner, charge.Identity);
        if (charge.Hope is { } hope)
            receipts.HopeAreaFatigue[hope.Catalog.Maps[charge.MapId].AreaId] = fatigue;
        else receipts.Fatigue[charge.MapId] = fatigue;
    }

    static CharacterDungeonState ReservationState(Character expected, uint nextObjectKey)
    {
        var state = expected.DungeonState ?? throw new InvalidOperationException("副本owner未初始化");
        // 本入口只预留新尝试，允许新实例复用旧数值；同实例的丢弃仍走独立的单调游标提交。
        if (nextObjectKey is < 1 or > 65536 || state.LastAttempt == long.MaxValue)
            throw new InvalidDataException("副本对象key或尝试号耗尽");
        return state;
    }

    Character RequireDungeonEntryCharacter(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        Character expected, long revision, CharacterDungeonState state, CharacterFatigueState? fatigue, bool reuseInventory = false)
    {
        var current = Require(db, tx, owner.Account, expected.Name, reuseInventory ? expected.Inventory : null);
        if (fatigue is not null && current.Fatigue != fatigue)
            throw new InvalidOperationException("入场疲劳的原owner已变化");
        if (current.Id != expected.Id || current.Revision != revision || current.DungeonState != state ||
            current.Job != expected.Job || current.GrowType != expected.GrowType || current.Level != expected.Level ||
            current.Position != expected.Position || !current.ActiveMainQuests.SequenceEqual(expected.ActiveMainQuests) ||
            !current.CompletedQuests.SequenceEqual(expected.CompletedQuests) || !SameLearning(current.Learning, expected.Learning))
            throw new InvalidOperationException("副本准入的角色或任务前提已变化");
        return current;
    }

    // 只参与调用方事务：复核准入前提，推进 revision 与尝试号，并累加每周地下城列。
    // 有扣票时使用已校验原抽样后的本事务提交事实；任一步失败仍整笔回滚。
    void ReserveInTransaction(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, Character expected, long revision,
        CharacterDungeonState state, uint nextObjectKey, CharacterFatigueState? fatigue = null, WeeklyDungeonEntry? weekly = null)
    {
        RequireDungeonEntryCharacter(db, tx, owner, expected, revision, state, fatigue);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision
            """;
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", revision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副本准入revision冲突");
        GuildBind(command, "@key", nextObjectKey);
        GuildBind(command, "@oldKey", state.NextObjectKey);
        GuildBind(command, "@oldAttempt", state.LastAttempt);
        command.CommandText = """
            UPDATE character_dungeon_state SET next_object_key=@key,last_attempt=last_attempt+1
            WHERE character_id=@id AND account=@account AND next_object_key=@oldKey AND last_attempt=@oldAttempt
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("副本身份预留冲突");
        if (weekly is null) return;
        GuildBind(command, "@week", weekly.Week);
        GuildBind(command, "@slot", weekly.Slot);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_weekly_dungeon(character_id,account,week,slot,used) VALUES(@id,@account,@week,@slot,1)
            ON CONFLICT(character_id,week,slot) DO UPDATE SET used=used+1
            """ : "UPDATE character_weekly_dungeon SET used=used+1 WHERE character_id=@id AND week=@week AND slot=@slot; INSERT INTO character_weekly_dungeon(character_id,account,week,slot,used) SELECT @id,@account,@week,@slot,1 WHERE NOT EXISTS(SELECT 1 FROM character_weekly_dungeon WHERE character_id=@id AND week=@week AND slot=@slot)");
        command.ExecuteNonQuery();
    }
}
