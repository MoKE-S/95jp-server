using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    long panelEntryRevision;
    internal bool PanelStampCurrent(PartyPanelStamp stamp, RaidLimitSnapshot? limits)
    {
        if (!ReferenceEquals(limits, RaidLimitsSnapshot) || Selected is not { } character ||
            stamp.Quota != EntryResetRevision || stamp.Refund != RefundRevision ||
            stamp.Entry != Volatile.Read(ref panelEntryRevision) || stamp.Fatigue != FatiguePanelRevision ||
            IncountPeriod(stamp.Key) != stamp.Period) return false;
        if (ChannelEntry?.Type is not (54 or 61)) return true;
        var display = FatigueForClient(character);
        return (stamp.Remaining, stamp.Maximum) == (display.Remaining, display.Maximum);
    }

    internal (PartyPanelRow Row, PartyPanelStamp Stamp)? CapturePartyPanelRow(PartyMember member, int dungeon, RaidLimitSnapshot? limits)
    {
        try
        {
            return owner.Execute<(PartyPanelRow, PartyPanelStamp)?>(() =>
            {
                if (!ReferenceEquals(member.Actor.Session, this) || !member.IsCurrent() || Selected is not { } character ||
                    !ReferenceEquals(limits, RaidLimitsSnapshot)) return null;
                var fatigue = FatigueForClient(character);
                // 客户端只做 maximum - used；恢复药等可能使累计 Used 不等于当前缺口。
                ushort used = checked((ushort)(fatigue.Maximum - fatigue.Remaining));
                int daily = 0, weekly = 0, key = dungeon;
                DungeonIncountPeriod period;
                if (dungeon != 0)
                {
                    if (IncountRow((uint)dungeon) is not { } row) return null;
                    key = row.CountKey;
                    period = IncountPeriod(key);
                    var usage = row.Unlimited ? default : repository.LoadDungeonIncount(owner, character.Id,
                        key, period);
                    daily = DungeonIncountPolicy.DailyRemaining(row, usage);
                    weekly = DungeonIncountPolicy.WeeklyRemaining(row, usage);
                }
                else period = IncountPeriod(key);
                return (new(member.Slot, character.Id, used, fatigue.Maximum, daily, weekly),
                    new(member, key, period, EntryResetRevision, panelEntryRevision, RefundRevision,
                        FatiguePanelRevision, fatigue.Remaining, fatigue.Maximum));
            });
        }
        catch (AccountOwners.Lease.StaleGenerationException error) when (error.Matches(owner)) { return null; }
    }
}
