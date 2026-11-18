using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Strongway2019;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IStrongway2019EventStore
{
    public Strongway2019EventState ReadStrongway2019Event(AccountOwners.Lease owner, DateTimeOffset at) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);

        var participantResult = ReadStrongway2019EventInTransaction(db, tx, owner, at);
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Strongway2019EventState ReadStrongway2019EventInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, DateTimeOffset at)
    {
        return ReadStrongway2019Event(db, tx, owner.Account, at);
    }

    static Strongway2019EventState ReadStrongway2019Event(DbConnection db, DbTransaction tx, string account, DateTimeOffset at)
    {
        int week = Strongway2019RewardPeriod.At(at).Week;
        var schedule = ServerEventRepository.Read(db, tx, ServerEventService.Strongway2019Id);
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT count(DISTINCT CASE WHEN c.week=@week AND s.mode=0 THEN c.instance_id END),
              count(DISTINCT CASE WHEN s.mode=2 THEN c.instance_id END),
              count(DISTINCT CASE WHEN s.mode=3 THEN c.instance_id END),
              count(DISTINCT CASE WHEN s.mode=3 AND s.elapsed_ms<=420000 THEN c.instance_id END)
            FROM character_strongway2019_completions c
            JOIN character_strongway2019_statistics s ON s.account=c.account AND s.character_id=c.character_id AND s.instance_id=c.instance_id
            WHERE c.account=@account AND s.elapsed_ms IS NOT NULL AND c.created_at<=@at
            """;
        GuildBind(query, "@account", account);
        GuildBind(query, "@week", week);
        GuildBind(query, "@at", at.ToUnixTimeSeconds());
        long[] progress;
        using (var reader = query.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidDataException("强者之路活动统计缺失");
            progress = [reader.GetInt64(0), reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)];
        }
        var claimed = ReadStrongwayClaims(db, tx, account, week);
        return new(week, schedule.Revision, schedule.IsActive(at), Enumerable.Range(0, 5).Select(id =>
            new Strongway2019EventRow((byte)id, (ushort)Math.Min(progress[id], Strongway2019EventService.Goal((byte)id)), claimed[id])).ToImmutableArray());
    }

    public Strongway2019EventCommit ClaimStrongway2019Event(AccountOwners.Lease owner, Character expected,
        Strongway2019EventPlan plan) => owner.Execute(() =>
    {
        if (plan.Id >= 5 || plan.Item.Uid != 0 || plan.Item.Core.ItemId != Strongway2019EventService.Reward(plan.Id) ||
            plan.Item.Core.Count != 1 || plan.Item.IsExpired(plan.At.ToUnixTimeSeconds()))
            throw new InvalidDataException("强者之路活动奖励计划无效");
        plan.Item.ValidateDetails(allocating: true);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "Strongway2019.EventClaim");
        using var tx = write.Transaction;

        var participantResult = ClaimStrongway2019EventInTransaction(db, tx, out bool commit, owner, expected, plan);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Strongway2019EventCommit ClaimStrongway2019EventInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, Strongway2019EventPlan plan)
    {
        commit = false;
        if (plan.Id >= 5 || plan.Item.Uid != 0 || plan.Item.Core.ItemId != Strongway2019EventService.Reward(plan.Id) ||
            plan.Item.Core.Count != 1 || plan.Item.IsExpired(plan.At.ToUnixTimeSeconds()))
            throw new InvalidDataException("强者之路活动奖励计划无效");
        plan.Item.ValidateDetails(allocating: true);
        RequireWeeklyAttendanceCharacter(db, tx, owner, expected);
        var state = ReadStrongway2019Event(db, tx, owner.Account, plan.At);
        if (!state.Active || state.Week != plan.State.Week || state.Revision != plan.State.Revision ||
            state.Rows[plan.Id].Claimed || state.Rows[plan.Id].Progress < Strongway2019EventService.Goal(plan.Id))
            return new Strongway2019EventCommit(state, 0);
        int period = plan.Id < 2 ? state.Week : 0;
        var delivery = new MailboxDelivery($"strongway312:{owner.Account}:{plan.Id}:{period}",
            new(expected.Id, owner.Account, expected.Name, expected.Job, expected.GrowType, expected.Level),
            "强者之路活动奖励", "挑战任务已完成，请查收强者之路奖励礼盒。", 0, [plan.Item], plan.At.ToUnixTimeSeconds());
        var (error, mail) = DeliverMailInTransaction(db, tx, delivery);
        if (error != MailboxError.None) throw new InvalidOperationException("强者之路活动邮件投递失败: " + error);
        InsertStrongwayClaim(db, tx, owner.Account, plan.Id, period, expected.Id, plan.At.ToUnixTimeSeconds(), mail);
        var result = ReadStrongway2019Event(db, tx, owner.Account, plan.At);
        commit = true;
        return new Strongway2019EventCommit(result, mail);
    }
}
