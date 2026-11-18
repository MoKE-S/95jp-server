using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.ImperialArena;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IImperialArenaStore
{
public ImperialArenaDailyRoute ReadImperialArenaRoute(AccountOwners.Lease owner, ImperialArenaCatalog catalog, ImperialArenaPeriod period) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var command = db.CreateCommand();
        GuildBind(command, "@day", period.Day);
        command.CommandText = "SELECT route_json FROM imperial_arena_daily_routes WHERE day=@day";
        ImperialArenaDailyRoute Decode(string json)
        {
            var route = JsonSerializer.Deserialize<ImperialArenaDailyRoute>(json) ?? throw new InvalidDataException("帝国每日路线为空");
            if (route.Period != period)
                throw new InvalidDataException("帝国每日路线结构无效");
            route.Validate(catalog);
            return route;
        }
        if (DirectoryScalarText(command.ExecuteScalar()) is string existing) return Decode(existing);
        var candidate = ImperialArenaDailyRoute.Create(catalog, period);
        using var write = database.BeginWrite(db, "CharacterRepository.ReadImperialArenaRoute");
        using var tx = write.Transaction;

        var participantResult = ReadImperialArenaRouteInTransaction(db, tx, out bool commit, owner, catalog, period);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal ImperialArenaDailyRoute ReadImperialArenaRouteInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, ImperialArenaCatalog catalog, ImperialArenaPeriod period)
    {
        commit = false;
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@day", period.Day);
        command.CommandText = "SELECT route_json FROM imperial_arena_daily_routes WHERE day=@day";
        ImperialArenaDailyRoute Decode(string json)
        {
            var route = JsonSerializer.Deserialize<ImperialArenaDailyRoute>(json) ?? throw new InvalidDataException("帝国每日路线为空");
            if (route.Period != period)
                throw new InvalidDataException("帝国每日路线结构无效");
            route.Validate(catalog);
            return route;
        }
        if (DirectoryScalarText(command.ExecuteScalar()) is string existing) return Decode(existing);
        var candidate = ImperialArenaDailyRoute.Create(catalog, period);

        command.Transaction = tx;
        GuildBind(command, "@route", JsonSerializer.Serialize(candidate));
        command.CommandText = (db is SqliteConnection ? "INSERT INTO imperial_arena_daily_routes(day,route_json) VALUES(@day,@route) ON CONFLICT(day) DO NOTHING" : "INSERT INTO imperial_arena_daily_routes(day,route_json) VALUES(@day,@route) ON DUPLICATE KEY UPDATE day=VALUES(day)");
        command.ExecuteNonQuery();
        command.CommandText = "SELECT route_json FROM imperial_arena_daily_routes WHERE day=@day";
        var result = Decode(DirectoryScalarText(command.ExecuteScalar()) ?? throw new InvalidDataException("帝国每日路线未冻结"));
        commit = true;
        return result;
    }

    public ImperialArenaState ReadImperialArenaState(AccountOwners.Lease owner, ImperialArenaPeriod period) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);

        var participantResult = ReadImperialArenaStateInTransaction(db, tx, owner, period);
        tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal ImperialArenaState ReadImperialArenaStateInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, ImperialArenaPeriod period)
    {
        var result = ReadImperialArenaState(db, tx, owner.Account, period);

        return result;
    }

    static ImperialArenaConfiguration ReadImperialArenaConfiguration(DbConnection db, DbTransaction? tx, string account)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT revision,first,second FROM account_imperial_arena_configuration WHERE account=@account";
        GuildBind(command, "@account", account);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return ImperialArenaConfiguration.Empty;
        var result = new ImperialArenaConfiguration(reader.GetInt64(0), checked((ushort)reader.GetInt32(1)), checked((ushort)reader.GetInt32(2)));
        result.Validate();
        return result;
    }

    static ImperialArenaState ReadImperialArenaState(DbConnection db, DbTransaction tx, string account, ImperialArenaPeriod period)
    {
        var configuration = ReadImperialArenaConfiguration(db, tx, account);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", account);
        GuildBind(command, "@day", period.Day);
        command.CommandText = "SELECT mode,hard_round FROM account_imperial_arena_days WHERE account=@account AND day=@day";
        ImperialArenaMode mode = ImperialArenaMode.None;
        int round = 0;
        using (var reader = command.ExecuteReader())
            if (reader.Read()) { mode = (ImperialArenaMode)reader.GetInt32(0); round = reader.GetInt32(1); }
        command.CommandText = "SELECT monster FROM account_imperial_arena_rewards WHERE account=@account AND day=@day";
        var rewarded = ImmutableHashSet.CreateBuilder<int>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) rewarded.Add(reader.GetInt32(0));
        return new(configuration, period, mode, rewarded.ToImmutable(), round);
    }
    public ImperialArenaConfiguration SaveImperialArenaConfiguration(AccountOwners.Lease owner,
        ImperialArenaConfiguration expected, ImperialArenaConfiguration desired) => owner.Execute(() =>
    {
        expected.Validate(); desired.Validate();
        if (expected.Revision != desired.Revision) throw new InvalidDataException("帝国竞技场配置规划版本不一致");
        using var db = database.Open();
        if (ReadImperialArenaConfiguration(db, null, owner.Account) != expected)
            throw new InvalidOperationException("帝国竞技场配置已变化");
        if (expected == desired) return expected;
        using var write = database.BeginWrite(db, "CharacterRepository.SaveImperialArenaConfiguration");
        using var tx = write.Transaction;

        var participantResult = SaveImperialArenaConfigurationInTransaction(db, tx, out bool commit, owner, expected, desired);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal ImperialArenaConfiguration SaveImperialArenaConfigurationInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, ImperialArenaConfiguration expected, ImperialArenaConfiguration desired)
    {
        commit = false;
        expected.Validate(); desired.Validate();
        if (expected.Revision != desired.Revision) throw new InvalidDataException("帝国竞技场配置规划版本不一致");
        if (ReadImperialArenaConfiguration(db, tx, owner.Account) != expected)
            throw new InvalidOperationException("帝国竞技场配置已变化");
        if (expected == desired) return expected;

        if (ReadImperialArenaConfiguration(db, tx, owner.Account) != expected)
            throw new InvalidOperationException("帝国竞技场配置已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@first", desired.First);
        GuildBind(command, "@second", desired.Second);
        if (!desired.IsEmpty)
        {
            command.CommandText = """
                SELECT count(*) FROM characters c WHERE c.account=@account AND c.id IN(@first,@second) AND c.level>=90
                  AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id)
                """;
            if (Convert.ToInt64(command.ExecuteScalar()) != 2) throw new InvalidOperationException("帝国竞技场角色资格或账号归属已变化");
        }
        var result = desired with { Revision = checked(expected.Revision + 1) };
        GuildBind(command, "@revision", result.Revision);
        GuildBind(command, "@before", expected.Revision);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_imperial_arena_configuration(account,revision,first,second) VALUES(@account,@revision,@first,@second)
            ON CONFLICT(account) DO UPDATE SET revision=excluded.revision,first=excluded.first,second=excluded.second
            WHERE account_imperial_arena_configuration.revision=@before
            """ : "UPDATE account_imperial_arena_configuration SET revision=@revision,first=@first,second=@second WHERE account=@account AND (account_imperial_arena_configuration.revision=@before); INSERT INTO account_imperial_arena_configuration(account,revision,first,second) SELECT @account,@revision,@first,@second WHERE NOT EXISTS(SELECT 1 FROM account_imperial_arena_configuration WHERE account=@account)");
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("帝国竞技场配置提交冲突");
        commit = true;
        return result;
    }

    public bool MatchesImperialArenaCharacters(AccountOwners.Lease owner, ImperialArenaCharacters expected) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);

        var participantResult = MatchesImperialArenaCharactersInTransaction(db, tx, owner, expected);
        tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool MatchesImperialArenaCharactersInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, ImperialArenaCharacters expected)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM account_imperial_arena_configuration WHERE account=@account AND revision=@configuration AND first=@first AND second=@second)
              AND EXISTS(SELECT 1 FROM characters WHERE account=@account AND id=@first AND revision=@primary AND clone_title_item_id=@primaryTitle)
              AND EXISTS(SELECT 1 FROM characters WHERE account=@account AND id=@second AND revision=@standby AND clone_title_item_id=@standbyTitle)
              AND COALESCE((SELECT revision FROM account_wallets WHERE account=@account),0)=@wallet
            """;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@configuration", expected.Projection.State.Configuration.Revision);
        GuildBind(command, "@first", expected.Primary.Id);
        GuildBind(command, "@second", expected.Standby.Id);
        GuildBind(command, "@primary", expected.Primary.Revision);
        GuildBind(command, "@standby", expected.Standby.Revision);
        GuildBind(command, "@primaryTitle", expected.Primary.CloneTitleItemId);
        GuildBind(command, "@standbyTitle", expected.Standby.CloneTitleItemId);
        GuildBind(command, "@wallet", expected.Standby.Inventory.AccountWallet.Revision);
        bool result = Convert.ToInt64(command.ExecuteScalar()) == 1 &&
            ReadEffectiveExpertContractExpiry(db, expected.Primary.Id, tx) == expected.Primary.Learning.ExpertContractExpiresAt &&
            ReadEffectiveExpertContractExpiry(db, expected.Standby.Id, tx) == expected.Standby.Learning.ExpertContractExpiresAt;

        return result;
    }

    public Character PurchaseImperialArenaEntry(AccountOwners.Lease owner, Character expected, ImperialArenaMode mode,
        ImperialArenaPeriod period, int gold) => owner.Execute(() =>
    {
        if (mode is not (ImperialArenaMode.Normal or ImperialArenaMode.Hard) || gold <= 0 || expected.Level < 90 || expected.IsPvpPrivate)
            throw new InvalidDataException("帝国竞技场付费请求无效");
        using var db = database.Open();
        using (var read = AccountDatabase.ReadSnapshot(db))
        {
            var state = ReadImperialArenaState(db, read, owner.Account, period);
            RequireImperialArenaPurchaseTeam(db, read, owner.Account, expected.Id, state.Configuration);
            if (state.PaidMode == mode)
            {
                var actual = Require(db, read, owner.Account, expected.Name);
                if (actual.Id != expected.Id || actual.Revision != expected.Revision)
                    throw new InvalidOperationException("帝国竞技场角色版本已变化");
                read.Commit(); return expected;
            }
            if (state.PaidMode != ImperialArenaMode.None) throw new InvalidOperationException("帝国竞技场本日模式已固定");
        }
        using var write = database.BeginWrite(db, "CharacterRepository.PurchaseImperialArenaEntry");
        using var tx = write.Transaction;

        var participantResult = PurchaseImperialArenaEntryInTransaction(db, tx, out bool commit, owner, expected, mode, period, gold);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 原只读预检保留在公开包装；参与者借用原事务复验，不开第二个reader/writer。
    internal Character PurchaseImperialArenaEntryInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, ImperialArenaMode mode, ImperialArenaPeriod period, int gold)
    {
        commit = false;
        if (mode is not (ImperialArenaMode.Normal or ImperialArenaMode.Hard) || gold <= 0 || expected.Level < 90 || expected.IsPvpPrivate)
            throw new InvalidDataException("帝国竞技场付费请求无效");
        {var read = tx;        {
            var state = ReadImperialArenaState(db, read, owner.Account, period);
            RequireImperialArenaPurchaseTeam(db, read, owner.Account, expected.Id, state.Configuration);
            if (state.PaidMode == mode)
            {
                var actual = Require(db, read, owner.Account, expected.Name);
                if (actual.Id != expected.Id || actual.Revision != expected.Revision)
                    throw new InvalidOperationException("帝国竞技场角色版本已变化");
                 return expected;
            }
            if (state.PaidMode != ImperialArenaMode.None) throw new InvalidOperationException("帝国竞技场本日模式已固定");
        }
}
        var current = ReadImperialArenaState(db, tx, owner.Account, period);
        RequireImperialArenaPurchaseTeam(db, tx, owner.Account, expected.Id, current.Configuration);
        if (current.PaidMode != ImperialArenaMode.None)
            throw new InvalidOperationException("帝国竞技场入场券状态已变化");
        if (expected.Inventory.Gold < gold) throw new InvalidOperationException("帝国竞技场入场金币不足");
        var plan = new InventoryPlan(expected.Inventory, expected.Inventory with { Gold = expected.Inventory.Gold - checked((uint)gold) }, "imperial_arena_ticket");
        var committed = CommitInventoryInTransaction(db, tx, owner, expected, plan);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO account_imperial_arena_days(account,day,mode) VALUES(@account,@day,@mode)";
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@day", period.Day);
        GuildBind(command, "@mode", (int)mode);
        command.ExecuteNonQuery();
        commit = true;
        return committed;
    }

    static void RequireImperialArenaPurchaseTeam(DbConnection db, DbTransaction tx, string account,
        ushort primary, ImperialArenaConfiguration configuration)
    {
        if (configuration.IsEmpty || configuration.First != primary)
            throw new InvalidOperationException("帝国竞技场购券需要当前有效队首和双角色编队");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT count(*) FROM characters c WHERE c.account=@account AND c.id IN(@first,@second) AND c.level>=90
              AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id)
            """;
        GuildBind(command, "@account", account);
        GuildBind(command, "@first", configuration.First);
        GuildBind(command, "@second", configuration.Second);
        if (Convert.ToInt64(command.ExecuteScalar()) != 2) throw new InvalidOperationException("帝国竞技场购券编队资格已失效");
    }

    void RemoveImperialArenaCharacter(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, ushort character)
    {
        string account = owner.Account;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", account);
        GuildBind(command, "@id", character);
        // 先结清固定收件人的冻结奖励，再沿删角既有规则清邮箱；账号日资格和周成绩继续保留。
        command.CommandText = "SELECT instance_id FROM account_imperial_arena_runs WHERE account=@account AND first=@id AND mode=2 AND closed=0";
        var pending = new List<string>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) pending.Add(DirectoryName(reader, 0));
        foreach (var instance in pending) CompleteImperialArenaRun(db, tx, owner, instance);
        command.CommandText = "UPDATE account_imperial_arena_configuration SET first=0,second=0,revision=revision+1 WHERE account=@account AND (first=@id OR second=@id)";
        command.ExecuteNonQuery();
    }
}
