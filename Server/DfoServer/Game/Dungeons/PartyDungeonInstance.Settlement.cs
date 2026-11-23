using System.Collections.Immutable;
using DfoServer.Game.Party;
using DfoServer.Game.Session;

namespace DfoServer.Game.Dungeons;

internal sealed record DungeonPlayReport(ushort Actor, byte Rank, byte MaximumRank,
    ImmutableArray<ushort> Members, byte[] Body);

internal sealed record PartyDungeonSettlementWork(PartyMember Member, DungeonRunIdentity Identity,
    DungeonPlayReport Report, FormalDungeonSettlementResult? Result = null);

internal sealed partial class PartyDungeonInstance
{
    readonly PartyDungeonSettlementWork?[] settlementReports = new PartyDungeonSettlementWork?[8];
    volatile bool resultQueued;
    volatile bool resultReleased;

    internal bool ResultPending => resultQueued && !resultReleased;

    internal bool RecordSettlementReport(GameSession session, DungeonPlayReport report) => Execute(current =>
    {
        var member = current.SingleOrDefault(candidate => ReferenceEquals(candidate.Actor.Session, session));
        if (member is null || session.CapturePartySettlementReport(report) is not { } identity || identity.InstanceId != Id)
            return false;
        if (settlementReports[member.Slot] is { } previous)
        {
            if (previous.Member != member) return false;
            if (previous.Identity == identity) return previous.Report.Body.AsSpan().SequenceEqual(report.Body);
            if (previous.Result is not null) return false;
        }
        if (resultReleased) return false;
        settlementReports[member.Slot] = new(member, identity, report);
        resultQueued = true;
        return true;
    });

    internal PartyDungeonSettlementWork[] ReadReadySettlement() => ResultPending ? Execute(ReadySettlement) : [];

    PartyDungeonSettlementWork[] ReadySettlement(PartyMember[] current)
    {
        if (resultReleased || pendingDeath is not null || pendingScene is not null)
            return [];
        var work = new PartyDungeonSettlementWork[current.Length];
        for (int index = 0; index < current.Length; index++)
        {
            var member = current[index];
            if (settlementReports[member.Slot] is not { } row || row.Member != member ||
                member.Actor.Session.CapturePartySettlementReport(row.Report) != row.Identity)
                return [];
            work[index] = row;
        }
        return work;
    }

    internal bool RecordSettlementCommit(PartyDungeonSettlementWork work, FormalDungeonSettlementResult? result) =>
        Execute(current =>
        {
            int slot = work.Member.Slot;
            if (!current.Contains(work.Member) || !ReferenceEquals(settlementReports[slot], work)) return false;
            if (result?.Receipt is not { } receipt)
            {
                settlementReports[slot] = null;
                return false;
            }
            if (receipt.PartySlot != slot || receipt.Snapshot.Identity != work.Identity)
                throw new InvalidOperationException("Party result receipt does not belong to the original member report");
            settlementReports[slot] = work with { Result = result };
            return true;
        });

    internal PartyDungeonSettlementWork[] ReleaseSettlement() => Execute(current =>
    {
        var work = ReadySettlement(current);
        if (work.Length == 0 || work.Any(row => row.Result is null)) return [];
        resultReleased = true;
        foreach (var row in work)
            settlementReports[row.Member.Slot] = row with { Result = null };
        return work;
    });
}
