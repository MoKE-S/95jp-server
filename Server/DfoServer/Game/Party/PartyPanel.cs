using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;

namespace DfoServer.Game.Party;

internal readonly record struct PartyPanelStamp(PartyMember Member, int Key, DungeonIncountPeriod Period,
    long Quota, long Entry, long Refund, long Fatigue, ushort Remaining, ushort Maximum);

internal readonly record struct PartyPanelRow(byte Slot, ushort Actor, ushort Used, ushort Maximum, int Daily, int Weekly);

// 仅供同队名册显示。没有跨服角色块，不能压掉失效槽位后将后续行错配给前一人。
internal sealed record PartyPanel(byte Type, ImmutableArray<PartyPanelRow> Rows)
{
    PartySnapshot? Snapshot { get; init; }
    RaidLimitSnapshot? Limits { get; init; }
    ImmutableArray<PartyPanelStamp> Stamps { get; init; }

    // Actor 已冻结 owner 与选角代次。写泵只复核内存和时钟，不调用其他账号的 Execute。
    internal bool IsCurrent(PartySnapshot party)
    {
        if (!ReferenceEquals(Snapshot, party)) return false;
        foreach (var stamp in Stamps)
            if (!stamp.Member.IsCurrent() || !stamp.Member.Actor.Session.PanelStampCurrent(stamp, Limits)) return false;
        return true;
    }

    internal static (byte Type, int Dungeon) Contract(int? channelType) => channelType switch
    {
        46 => (4, 291100320), 51 => (5, 400000016), 49 => (6, 8523),
        54 => (8, 5428), 61 => (9, 0), _ => (0, 0)
    };

    // 发布线程逐个获取原 owner；不持有其他成员的锁，也不让发送泵读取仓储。
    internal static PartyPanel? Capture(PartySnapshot party)
    {
        if (party.Members.Length == 0) return null;
        var first = party.Members[0].Actor.Session;
        var (type, dungeon) = Contract(first.ChannelEntry?.Type);
        if (type == 0) return null;
        var limits = first.RaidLimitsSnapshot;
        var rows = ImmutableArray.CreateBuilder<PartyPanelRow>(party.Members.Length);
        var stamps = ImmutableArray.CreateBuilder<PartyPanelStamp>(party.Members.Length);
        foreach (var member in party.Members.OrderBy(m => m.Slot))
        {
            var session = member.Actor.Session;
            if (session.ChannelEntry != first.ChannelEntry ||
                session.CapturePartyPanelRow(member, dungeon, limits) is not { } row) return null;
            rows.Add(row.Row);
            stamps.Add(row.Stamp);
        }
        var panel = new PartyPanel(type, rows.MoveToImmutable())
            { Snapshot = party, Limits = limits, Stamps = stamps.MoveToImmutable() };
        return panel.IsCurrent(party) ? panel : null;
    }
}
