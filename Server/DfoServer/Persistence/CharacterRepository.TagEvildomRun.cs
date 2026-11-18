using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.TagEvildom;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using DfoServer.Game.Mailbox;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ITagEvildomClearStore
{
    public TagEvildomClearCommit CommitTagEvildomClear(AccountOwners.Lease owner, TagEvildomClearPlan plan) => owner.Execute(() =>
    {
        plan.Validate();
        var fact = plan.Fact;
        var admission = fact.Admission;
        string instance = fact.Identity.InstanceId.ToString("N");
        string content = JsonSerializer.Serialize(new { plan.Reward, plan.Items });
        using var db = database.Open();
        // 零变化历史回放只读，不申请全库writer；首次写入仍在writer事务内复验同一准入/回执。
        using (var read = AccountDatabase.ReadSnapshot(db))
        {
            var restored = ReadTagEvildomClearReceipt(db, read, owner.Account, plan, content);
            read.Commit();
            if (restored is { } mail) return new TagEvildomClearCommit(plan, mail, true);
        }
        using var write = database.BeginWrite(db, "CharacterRepository.CommitTagEvildomClear");
        using var tx = write.Transaction;

        var participantResult = CommitTagEvildomClearInTransaction(db, tx, out bool commit, owner, plan);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 原只读预检保留在公开包装；参与者借用原事务复验，不开第二个reader/writer。
    internal TagEvildomClearCommit CommitTagEvildomClearInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, TagEvildomClearPlan plan)
    {
        commit = false;
        plan.Validate();
        var fact = plan.Fact;
        var admission = fact.Admission;
        string instance = fact.Identity.InstanceId.ToString("N");
        string content = JsonSerializer.Serialize(new { plan.Reward, plan.Items });
        // 零变化历史回放只读，不申请全库writer；首次写入仍在writer事务内复验同一准入/回执。
        {var read = tx;        {
            var restored = ReadTagEvildomClearReceipt(db, read, owner.Account, plan, content);

            if (restored is { } mail) return new TagEvildomClearCommit(plan, mail, true);
        }
}
        if (ReadTagEvildomClearReceipt(db, tx, owner.Account, plan, content) is { } completed)
        {
            commit = true;
            return new TagEvildomClearCommit(plan, completed, true);
        }
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@instance", instance);
        if (!plan.Run.IsPendingDeath(plan.Death) || plan.Run.TagEvildomLife is not { Defeated: false, Cancelled: false } ||
            ReadDungeonState(db, admission.Primary.Id, tx)?.LastAttempt != fact.Identity.TaskAttempt)
            throw new InvalidOperationException("再战首次结算必须来自当前尝试的真实终点准备");
        var configuration = ReadTagEvildomConfiguration(db, tx, owner.Account);
        if (configuration.Teams[admission.TeamIndex] != admission.Team)
            throw new InvalidOperationException("再战固定队伍已被实质更换");
        // 只固定本队身份；其它队的配置revision刷新不阻断已经合法入场的Run。
        GuildBind(command, "@first", admission.Primary.Id);
        GuildBind(command, "@second", admission.Standby.Id);
        command.CommandText = """
            SELECT count(*) FROM characters c WHERE c.account=@account AND c.id IN(@first,@second) AND c.level>=95
              AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id)
            """;
        if (command.ExecuteScalar() is not 2L) throw new InvalidOperationException("再战队首或备用的账号归属/资格已变化");
        var period = plan.Period;
        var state = ReadTagEvildomState(db, tx, owner.Account, period);
        if (state.UsedThisWeek >= 3 || state.ProtectedMembers.Contains(admission.Primary.Id) || state.ProtectedMembers.Contains(admission.Standby.Id))
            throw new InvalidOperationException("再战真实通关次数或当日保护已变化");
        command.CommandText = "UPDATE account_tag_evildom_challenges SET state=2 WHERE account=@account AND instance_id=@instance AND state=0";
        command.ExecuteNonQuery();
        var recipient = FindMailRecipientById(db, tx, admission.Primary.Id);
        if (recipient is null || recipient.Account != owner.Account) throw new InvalidOperationException("再战固定队首收件人不存在");
        GuildBind(command, "@day", period.Day);
        GuildBind(command, "@week", period.Week);
        command.CommandText = """
            INSERT INTO account_tag_evildom_clearances(account,receipt,day,week,first,second)
            VALUES(@account,@instance,@day,@week,@first,@second)
            """;
        command.ExecuteNonQuery();
        var granted = GrantClearRewardInTransaction(db, tx, owner, admission.Primary.Id, plan.Items,
            "tag-evildom:" + instance, "再战魔界", plan.Created);
        uint mailId = granted.MailId;
        GuildBind(command, "@event", fact.EventId.ToString("N"));
        GuildBind(command, "@reward", content);
        GuildBind(command, "@cleared", plan.Created);
        GuildBind(command, "@elapsed", plan.ElapsedMilliseconds);
        GuildBind(command, "@mail", mailId);
        command.CommandText = """
            UPDATE account_tag_evildom_runs SET clearance_receipt=@instance,clear_event=@event,reward_json=@reward,
              cleared_at=@cleared,elapsed_ms=@elapsed,mail_id=@mail
            WHERE account=@account AND instance_id=@instance AND clearance_receipt IS NULL
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("再战通关回执并发冲突");
        ApplyBattlePassTagEvildomCompletion(db, tx, owner.Account, plan);
        commit = true;
        return new TagEvildomClearCommit(plan, mailId, false) { Delivery = granted };
    }

    static uint? ReadTagEvildomClearReceipt(DbConnection db, DbTransaction tx, string account,
        TagEvildomClearPlan plan, string content)
    {
        var fact = plan.Fact;
        var admission = fact.Admission;
        string instance = fact.Identity.InstanceId.ToString("N");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", account);
        GuildBind(command, "@instance", instance);
        command.CommandText = """
            SELECT first,second,task_attempt,configuration_revision,team_index,dungeon_id,resource_key,admitted_at,
              clearance_receipt,clear_event,reward_json,cleared_at,elapsed_ms,mail_id
            FROM account_tag_evildom_runs WHERE account=@account AND instance_id=@instance
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetInt32(0) != admission.Primary.Id || reader.GetInt32(1) != admission.Standby.Id ||
            reader.GetInt64(2) != fact.Identity.TaskAttempt || reader.GetInt64(3) != admission.Configuration.Revision ||
            reader.GetInt32(4) != admission.TeamIndex || reader.GetInt32(5) != admission.DungeonId ||
            DirectoryName(reader, 6) != admission.ResourceKey || reader.GetInt64(7) != admission.AdmittedAt)
            throw new InvalidOperationException("再战通关没有匹配的已提交固定准入");
        if (reader.IsDBNull(8)) return null;
        // 自己的clearance、后续换角/删信不能令重试重新发奖或再次抽样。
        if (DirectoryName(reader, 8) != instance || DirectoryName(reader, 9) != fact.EventId.ToString("N") ||
            DirectoryName(reader, 10) != content || reader.GetInt64(11) != plan.Created || reader.GetInt64(12) != plan.ElapsedMilliseconds)
            throw new InvalidDataException("再战已提交回执的终点、队首或冻结奖励发生变化");
        return checked((uint)reader.GetInt64(13));
    }

    static void CommitTagEvildomAdmission(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        Character expected, DungeonEntryCharge charge, long reservedRevision)
    {
        if (charge.TagEvildom is not { } admission) return;
        admission.Validate();
        if (!ReferenceEquals(admission.Primary, expected) || charge.DungeonId != admission.DungeonId ||
            charge.Identity.CharacterId != expected.Id || charge.Fatigue != 0 || charge.Items is not null ||
            charge.Grief is not null || charge.Hope is not null || charge.Special is not null || charge.Incount is not null || charge.Weekly is not null)
            throw new InvalidDataException("再战准入不能混用其它副本身份、费用或次数");
        RequireTagEvildomConfiguration(ReadTagEvildomConfiguration(db, tx, owner.Account), admission.Configuration);
        // 主角使用本事务付款并预留后的实际版本；备用仍匹配原始只读快照。
        RequireTagEvildomMember(db, tx, owner.Account, admission.Primary, reservedRevision);
        RequireTagEvildomMember(db, tx, owner.Account, admission.Standby, admission.Standby.Revision);
        var state = ReadTagEvildomState(db, tx, owner.Account,
            TagEvildomPeriod.At(DateTimeOffset.FromUnixTimeSeconds(admission.AdmittedAt)));
        if (state.UsedThisWeek >= 3 || state.ProtectedMembers.Contains(admission.Primary.Id) || state.ProtectedMembers.Contains(admission.Standby.Id))
            throw new InvalidOperationException("再战已通关额度或角色当天资格不足");
        CommitTagEvildomChallenge(db, tx, owner, admission, charge.Identity.InstanceId);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        // 每账号仅保留当前未完成准入；跨日未完成次数另由挑战记录保留，历史已通关receipt永不裁剪。
        command.CommandText = "DELETE FROM account_tag_evildom_runs WHERE account=@account AND clearance_receipt IS NULL";
        command.ExecuteNonQuery();
        GuildBind(command, "@instance", charge.Identity.InstanceId.ToString("N"));
        GuildBind(command, "@first", admission.Primary.Id);
        GuildBind(command, "@second", admission.Standby.Id);
        GuildBind(command, "@attempt", charge.Identity.TaskAttempt);
        GuildBind(command, "@configuration", admission.Configuration.Revision);
        GuildBind(command, "@team", admission.TeamIndex);
        GuildBind(command, "@dungeon", admission.DungeonId);
        GuildBind(command, "@resource", admission.ResourceKey);
        GuildBind(command, "@at", admission.AdmittedAt);
        command.CommandText = """
            INSERT INTO account_tag_evildom_runs(account,instance_id,first,second,task_attempt,configuration_revision,team_index,dungeon_id,resource_key,admitted_at)
            VALUES(@account,@instance,@first,@second,@attempt,@configuration,@team,@dungeon,@resource,@at)
            """;
        command.ExecuteNonQuery();
    }

    static void RequireTagEvildomMember(DbConnection db, DbTransaction tx, string account, Character expected, long revision)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT count(*) FROM characters c WHERE c.account=@account AND c.id=@id AND c.revision=@revision
              AND c.name=@name AND c.level=@level AND c.level>=95 AND c.job=@job AND c.grow_type=@grow
              AND NOT EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id)
            """;
        GuildBind(command, "@account", account);
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@revision", revision);
        GuildBind(command, "@name", expected.Name);
        GuildBind(command, "@level", expected.Level);
        GuildBind(command, "@job", expected.Job);
        GuildBind(command, "@grow", expected.GrowType);
        if (Convert.ToInt64(command.ExecuteScalar()) != 1) throw new InvalidOperationException("再战参与者账号、资料或资格已变化");
    }
}
