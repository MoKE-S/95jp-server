using System.Data.Common;
using System.Text.Json;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.ImperialArena;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IImperialArenaRunStore
{
    static void CommitImperialArenaAdmission(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        Character expected, DungeonEntryCharge charge, long reservedRevision)
    {
        if (charge.ImperialArena is not { } admission) return;
        admission.Validate();
        if (!ReferenceEquals(admission.Primary, expected) || charge.DungeonId != admission.DungeonId ||
            charge.Identity.CharacterId != expected.Id || charge.Items is not null || charge.Fatigue != 0 ||
            charge.Weekly is not null || charge.TagEvildom is not null || charge.Hope is not null || charge.Grief is not null ||
            charge.Special is not null || charge.Incount is not null || charge.Dazzlement is not null || charge.Marriage is not null)
            throw new InvalidDataException("帝国竞技场不能混用其它副本费用或准入");
        var period = admission.Route.Period;
        var state = ReadImperialArenaState(db, tx, owner.Account, period);
        if (state.Configuration != admission.Configuration || state.PaidMode != admission.Mode)
            throw new InvalidOperationException("帝国竞技场本日券或编队已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@first", admission.Primary.Id);
        GuildBind(command, "@second", admission.Standby.Id);
        GuildBind(command, "@primary", reservedRevision);
        GuildBind(command, "@standby", admission.Standby.Revision);
        command.CommandText = """
            SELECT count(*) FROM characters c WHERE account=@account AND level>=90 AND
              ((id=@first AND revision=@primary) OR (id=@second AND revision=@standby))
              AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id)
            """;
        if (command.ExecuteScalar() is not 2L) throw new InvalidOperationException("帝国竞技场双角色身份或版本已变化");
        GuildBind(command, "@instance", charge.Identity.InstanceId.ToString("N"));
        GuildBind(command, "@day", period.Day);
        GuildBind(command, "@week", period.Week);
        GuildBind(command, "@mode", (int)admission.Mode);
        GuildBind(command, "@configuration", admission.Configuration.Revision);
        GuildBind(command, "@attempt", charge.Identity.TaskAttempt);
        GuildBind(command, "@admitted", admission.AdmittedAt);
        GuildBind(command, "@minimum", admission.MinimumHardClearMilliseconds);
        GuildBind(command, "@team", JsonSerializer.Serialize(new int[] { admission.Primary.Job, admission.Standby.Job,
            admission.Primary.GrowType, admission.Standby.GrowType }));
        GuildBind(command, "@route", JsonSerializer.Serialize(admission.Route));
        command.CommandText = """
            INSERT INTO account_imperial_arena_runs(account,instance_id,day,week,mode,first,second,configuration_revision,
              task_attempt,admitted_at,minimum_clear_ms,team_json,route_json)
            VALUES(@account,@instance,@day,@week,@mode,@first,@second,@configuration,@attempt,@admitted,@minimum,@team,@route)
            """;
        command.ExecuteNonQuery();
    }

    public ImperialArenaDeathCommit CommitImperialArenaDeath(AccountOwners.Lease owner, ImperialArenaDeathPlan plan) => owner.Execute(() =>
    {
        plan.Validate();
        var admission = plan.Admission;
        string instance = plan.Death.Death.Identity.InstanceId.ToString("N");
        string eventId = plan.Death.Death.EventId.ToString("N");
        string content = JsonSerializer.Serialize(new { plan.Round, plan.Reward, plan.Items, plan.Created, plan.ElapsedMilliseconds });
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitImperialArenaDeath");
        using var tx = write.Transaction;

        var participantResult = CommitImperialArenaDeathInTransaction(db, tx, out bool commit, owner, plan);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal ImperialArenaDeathCommit CommitImperialArenaDeathInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, ImperialArenaDeathPlan plan)
    {
        commit = false;
        plan.Validate();
        var admission = plan.Admission;
        string instance = plan.Death.Death.Identity.InstanceId.ToString("N");
        string eventId = plan.Death.Death.EventId.ToString("N");
        string content = JsonSerializer.Serialize(new { plan.Round, plan.Reward, plan.Items, plan.Created, plan.ElapsedMilliseconds });
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@instance", instance);
        command.CommandText = """
            SELECT day,week,mode,first,second,task_attempt,configuration_revision,admitted_at,route_json,cleared_round,events_json,closed
            FROM account_imperial_arena_runs WHERE account=@account AND instance_id=@instance
            """;
        int previous;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read() || row.GetInt32(0) != admission.Route.Period.Day || row.GetInt32(1) != admission.Route.Period.Week ||
                row.GetInt32(2) != (int)admission.Mode || row.GetInt32(3) != admission.Primary.Id || row.GetInt32(4) != admission.Standby.Id ||
                row.GetInt64(5) != plan.Death.Death.Identity.TaskAttempt || row.GetInt64(6) != admission.Configuration.Revision ||
                row.GetInt64(7) != admission.AdmittedAt || DirectoryName(row, 8) != JsonSerializer.Serialize(admission.Route))
                throw new InvalidOperationException("帝国竞技场击杀缺少匹配的已提交准入");
            previous = row.GetInt32(9);
            using var events = JsonDocument.Parse(DirectoryName(row, 10));
            if (previous >= plan.Round)
            {
                var accepted = events.RootElement[plan.Round - 1];
                if (accepted.GetProperty("Event").GetString() != eventId || accepted.GetProperty("Content").GetString() != content)
                    throw new InvalidDataException("帝国竞技场已提交击杀的冻结内容发生变化");
                uint mailId = accepted.GetProperty("Mail").GetUInt32();
                row.Close(); commit = true;
                return new ImperialArenaDeathCommit(plan, mailId, true);
            }
            if (row.GetInt32(11) != 0) throw new InvalidOperationException("帝国困难已结束的挑战不能继续计奖");
        }
        if (previous != plan.Round - 1 || !plan.Run.IsPendingDeath(plan.Death) ||
            plan.Run.TagEvildomLife is not { Defeated: false, Cancelled: false } ||
            ReadDungeonState(db, admission.Primary.Id, tx)?.LastAttempt != plan.Death.Death.Identity.TaskAttempt)
            throw new InvalidOperationException("帝国竞技场击杀必须来自当前实例的下一回合");
        var state = ReadImperialArenaState(db, tx, owner.Account, admission.Route.Period);
        if (state.Configuration != admission.Configuration || state.PaidMode != admission.Mode ||
            admission.Mode == ImperialArenaMode.Hard && state.HardRewardRound != plan.PreviousHardRound ||
            state.RewardedMonsters.Contains(plan.MonsterId) && !plan.Reward.IsEmpty)
            throw new InvalidOperationException("帝国竞技场奖励资格在提交前已变化");
        uint delivered = 0;
        ClearRewardDelivery? granted = null;
        if (!plan.Items.IsEmpty && admission.Mode == ImperialArenaMode.Normal)
        {
            var recipient = FindMailRecipientById(db, tx, admission.Primary.Id);
            if (recipient is null || recipient.Account != owner.Account) throw new InvalidOperationException("帝国竞技场固定收件人已不存在");
            granted = GrantClearRewardInTransaction(db, tx, owner, admission.Primary.Id, plan.Items,
                "imperial-arena:" + instance + ":" + plan.Round, "帝国竞技场", plan.Created);
            delivered = granted.MailId;
        }
        GuildBind(command, "@day", admission.Route.Period.Day);
        GuildBind(command, "@monster", plan.MonsterId);
        GuildBind(command, "@event", eventId);
        GuildBind(command, "@reward", content);
        GuildBind(command, "@mail", delivered);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_imperial_arena_rewards(account,day,monster,instance_id,event_id,reward_json,mail_id)
            VALUES(@account,@day,@monster,@instance,@event,@reward,@mail) ON CONFLICT(account,day,monster) DO NOTHING
            """ : "INSERT INTO account_imperial_arena_rewards(account,day,monster,instance_id,event_id,reward_json,mail_id) SELECT @account,@day,@monster,@instance,@event,@reward,@mail WHERE NOT EXISTS(SELECT 1 FROM account_imperial_arena_rewards WHERE account=@account AND day=@day AND monster=@monster)");
        command.ExecuteNonQuery();
        GuildBind(command, "@round", plan.Round);
        if (admission.Mode == ImperialArenaMode.Hard)
        {
            command.CommandText = (db is SqliteConnection ? "UPDATE account_imperial_arena_days SET hard_round=max(hard_round,@round) WHERE account=@account AND day=@day" : "UPDATE account_imperial_arena_days SET hard_round=GREATEST(hard_round,@round) WHERE account=@account AND day=@day");
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("帝国竞技场本日困难券消失");
        }
        GuildBind(command, "@record", JsonSerializer.Serialize(new { Event = eventId, Content = content, Mail = delivered }));
        GuildBind(command, "@elapsed", plan.Round == admission.Route.Opponents(admission.Mode).Length ? plan.ElapsedMilliseconds : (object)DBNull.Value);
        GuildBind(command, "@previous", previous);
        string appendEvent = db is SqliteConnection ? "json_insert(events_json,'$[#]',json(@record))" : "JSON_ARRAY_APPEND(events_json,'$',JSON_EXTRACT(@record,'$'))";
        command.CommandText = $"""
            UPDATE account_imperial_arena_runs SET cleared_round=@round,events_json={appendEvent},elapsed_ms=@elapsed
            WHERE account=@account AND instance_id=@instance AND cleared_round=@previous
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("帝国竞技场回合提交冲突");
        if (admission.Mode == ImperialArenaMode.Hard && plan.Round == admission.Route.Hard.Length)
        {
            var completed = DateTimeOffset.FromUnixTimeSeconds(plan.Created);
            if (ImperialArenaRankingPolicy.Eligible(admission.Route.Period, admission.MinimumHardClearMilliseconds, plan.ElapsedMilliseconds, completed))
            {
                GuildBind(command, "@rankedWeek", admission.Route.Period.Week);
                command.CommandText = "UPDATE account_imperial_arena_runs SET ranked_week=@rankedWeek WHERE account=@account AND instance_id=@instance";
                command.ExecuteNonQuery();
            }
            granted = CompleteImperialArenaRun(db, tx, owner, instance);
            delivered = granted?.MailId ?? 0;
            GuildBind(command, "@completedMail", delivered);
            command.CommandText = db is SqliteConnection
                ? "UPDATE account_imperial_arena_runs SET events_json=json_set(events_json,'$[#-1].Mail',@completedMail) WHERE account=@account AND instance_id=@instance"
                : "UPDATE account_imperial_arena_runs SET events_json=JSON_SET(events_json,CONCAT('$[',@round-1,'].Mail'),@completedMail) WHERE account=@account AND instance_id=@instance AND cleared_round=@round";
            command.ExecuteNonQuery();
        }
        ApplyBattlePassDungeonDeath(db,tx,owner.Account,plan.Run,plan.Death);
        commit = true;
        return new ImperialArenaDeathCommit(plan, delivered, false) { Delivery = granted };
    }

    public ImmutableArray<uint> CompleteImperialArenaRuns(AccountOwners.Lease owner, Guid? instance = null) =>
        [..CompleteImperialArenaDeliveries(owner, instance).SelectMany(row => row.MailIds)];

    public ImmutableArray<ClearRewardDelivery> CompleteImperialArenaDeliveries(AccountOwners.Lease owner, Guid? instance = null) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var query = db.CreateCommand();
        GuildBind(query, "@account", owner.Account);
        GuildBind(query, "@instance", instance?.ToString("N") ?? (object)DBNull.Value);
        query.CommandText = "SELECT instance_id FROM account_imperial_arena_runs WHERE account=@account AND mode=2 AND closed=0 AND (@instance IS NULL OR instance_id=@instance)";
        var pending = new List<string>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) pending.Add(DirectoryName(reader, 0));
        if (pending.Count == 0) return ImmutableArray<ClearRewardDelivery>.Empty;
        using var write = database.BeginWrite(db, "CharacterRepository.CompleteImperialArenaRuns");
        using var tx = write.Transaction;

        var participantResult = CompleteImperialArenaDeliveriesInTransaction(db, tx, out bool commit, owner, instance);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 原只读预检保留在公开包装；参与者借用原事务复验，不开第二个reader/writer。
    internal ImmutableArray<ClearRewardDelivery> CompleteImperialArenaDeliveriesInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Guid? instance = null)
    {
        commit = false;
        using var query = db.CreateCommand(); query.Transaction = tx;
        GuildBind(query, "@account", owner.Account);
        GuildBind(query, "@instance", instance?.ToString("N") ?? (object)DBNull.Value);
        query.CommandText = "SELECT instance_id FROM account_imperial_arena_runs WHERE account=@account AND mode=2 AND closed=0 AND (@instance IS NULL OR instance_id=@instance)";
        var pending = new List<string>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) pending.Add(DirectoryName(reader, 0));
        if (pending.Count == 0) return ImmutableArray<ClearRewardDelivery>.Empty;
        var deliveries = ImmutableArray.CreateBuilder<ClearRewardDelivery>();
        foreach (var run in pending)
        {
            if (CompleteImperialArenaRun(db, tx, owner, run) is { } delivery) deliveries.Add(delivery);
        }
        commit = true;
        return deliveries.ToImmutable();
    }

    // 困难每回合先保存完整附件和本日资格；终局一次投递，断线可由后续owner恢复。
    ClearRewardDelivery? CompleteImperialArenaRun(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, string instance)
    {
        string account = owner.Account;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", account);
        GuildBind(command, "@instance", instance);
        command.CommandText = "SELECT first,admitted_at FROM account_imperial_arena_runs WHERE account=@account AND instance_id=@instance AND mode=2 AND closed=0";
        ushort first;
        long created;
        using (var run = command.ExecuteReader())
        {
            if (!run.Read()) return null;
            first = checked((ushort)run.GetInt32(0)); created = run.GetInt64(1);
        }
        command.CommandText = "SELECT reward_json FROM account_imperial_arena_rewards WHERE account=@account AND instance_id=@instance AND mail_id=0 ORDER BY monster";
        var items = new List<InventoryItem>();
        using (var rewards = command.ExecuteReader()) while (rewards.Read())
        {
            using var content = JsonDocument.Parse(DirectoryName(rewards, 0));
            foreach (var element in content.RootElement.GetProperty("Items").EnumerateArray())
            {
                var item = element.Deserialize<InventoryItem>() ?? throw new InvalidDataException("帝国困难冻结附件为空");
                if (item.Uid != 0 || !item.Core.IsStackable || item.Core.Count <= 0)
                    throw new InvalidDataException("帝国困难冻结附件不是合法堆叠奖励");
                items.Add(item);
            }
        }
        ClearRewardDelivery? delivered = null;
        if (items.Count > 0)
        {
            var recipient = FindMailRecipientById(db, tx, first);
            if (recipient is null || recipient.Account != account) throw new InvalidOperationException("帝国困难固定收件人已不存在");
            delivered = GrantClearRewardInTransaction(db, tx, owner, first, items,
                "imperial-arena:" + instance + ":hard-final", "帝国竞技场", created);
            GuildBind(command, "@mail", delivered.MailId);
            command.CommandText = "UPDATE account_imperial_arena_rewards SET mail_id=@mail WHERE account=@account AND instance_id=@instance AND mail_id=0";
            command.ExecuteNonQuery();
        }
        command.CommandText = "UPDATE account_imperial_arena_runs SET closed=1 WHERE account=@account AND instance_id=@instance AND mode=2 AND closed=0";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("帝国困难结算状态冲突");
        return delivered;
    }
}
