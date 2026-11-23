using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.GameWorld.Guilds;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    GuildHallWaitClock? guildHallWait;
    GuildHallWaitDeadlineNotice? guildHallWaitDeadline;
    public Action<GuildHallWaitDeadlineNotice>? GuildHallWaitDeadlineArrived { private get; set; }

    // 私有setter只失效本会话计时，不访问存储、网络或其他账号锁。
    void InvalidateGuildHallWait(Character? before, Character? after)
    {
        if (before?.Id != after?.Id || before?.Guild?.Id != after?.Guild?.Id ||
            before?.Position != after?.Position &&
            (before is null || after is null ||
             towns.IsGuildHall(before.Position, completed) != towns.IsGuildHall(after.Position, completed)))
            guildHallWait = null;
    }

    public GuildContributionCommit? TickGuildHallWait(IGuildHallWaitStore store, GuildHallWaitCatalog rules, TimeProvider time)
    {
        GuildHallWaitDeadlineNotice? notice = null;
        GuildContributionCommit? result;
        try
        {
            result = owner.Execute(() =>
            {
                if (!Ready || Selected is not { } character) return null;
                GuildContributionCommit? contribution = null;
                if (Phase != SessionPhase.Town || character.Guild is null ||
                    !towns.IsGuildHall(character.Position, completed) || CaptureGuildManagement() is not { } actor)
                {
                    guildHallWait = null;
                }
                else if (guildHallWait is null)
                {
                    var membership = store.ReadGuildHallWaitMembership(actor);
                    if (membership is not null && membership.GuildId == character.Guild.Id)
                        guildHallWait = new(membership, time);
                }
                else if (guildHallWait.Prepare(rules) is { } credit)
                {
                    var commit = store.CreditGuildHallWait(actor, credit, rules, time.GetUtcNow().ToUnixTimeSeconds());
                    if (!commit.MembershipCurrent) guildHallWait = null;
                    else guildHallWait.Complete(credit, commit, rules);
                    contribution = commit.Contribution;
                }

                uint deadline = guildHallWait?.Deadline(rules) ?? 0;
                bool hadDeadline = guildHallWaitDeadline is { DeadlineUnix: > 0 } previous && previous.Epoch == SelectionEpoch;
                var next = new GuildHallWaitDeadlineNotice(character.Id, SelectionEpoch, deadline);
                if ((deadline != 0 || hadDeadline) && next != guildHallWaitDeadline)
                    notice = next;
                guildHallWaitDeadline = deadline != 0 ? next : null;
                return contribution;
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
        if (notice is not null) GuildHallWaitDeadlineArrived?.Invoke(notice);
        return result;
    }
}
