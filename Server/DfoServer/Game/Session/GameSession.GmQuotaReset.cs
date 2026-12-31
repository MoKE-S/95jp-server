using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    long quotaDisplayRevision;
    internal long QuotaDisplayRevision => Volatile.Read(ref quotaDisplayRevision);
    internal event Action LimitsChanged
    {
        add { if (repository.RaidLimits is { } limits) limits.Changed += value; }
        remove { if (repository.RaidLimits is { } limits) limits.Changed -= value; }
    }
    internal event Action? QuotaChanged;
    long entryResetRevision, fatiguePanelRevision, refundFatigueRevision;
    internal long EntryResetRevision => Volatile.Read(ref entryResetRevision);
    internal long FatiguePanelRevision => Volatile.Read(ref fatiguePanelRevision);
    internal long RefundFatigueRevision => Volatile.Read(ref refundFatigueRevision);

    // 这里只通知本人连接，原 owner 释放后再由发布轮唤醒队友。
    internal void FatiguePanelChanged()
    {
        if (ChannelEntry?.Type is not (54 or 61)) return;
        Interlocked.Increment(ref fatiguePanelRevision);
        QuotaChanged?.Invoke();
    }

    long refundRevision;
    internal long RefundRevision => Volatile.Read(ref refundRevision);
    long panelRevision;
    internal long PanelRevision => Volatile.Read(ref panelRevision);
    internal void RequestPartyPanel()
    {
        Interlocked.Increment(ref panelRevision);
        QuotaChanged?.Invoke();
    }

    public DungeonEntryResetResult ResetDungeonEntries() => owner.Execute(() =>
    {
        EnsureQuotaResetAllowed();
        long next = checked(quotaDisplayRevision + 1);
        var result = repository.ResetDungeonEntries(owner);
        Volatile.Write(ref entryResetRevision, next);
        Volatile.Write(ref quotaDisplayRevision, next);
        QuotaChanged?.Invoke();
        return result;
    });

    public RewardLimitResetResult ResetRewardLimits() => owner.Execute(() =>
    {
        EnsureQuotaResetAllowed();
        long next = checked(quotaDisplayRevision + 1);
        var result = repository.ResetRewardLimits(owner);
        Volatile.Write(ref quotaDisplayRevision, next);
        QuotaChanged?.Invoke();
        return result;
    });

    public DungeonQuotaResetResult ResetDungeonLimits() => owner.Execute(() =>
    {
        EnsureQuotaResetAllowed();
        long next = checked(quotaDisplayRevision + 1);
        var result = repository.ResetDungeonLimits(owner);
        Volatile.Write(ref entryResetRevision, next);
        Volatile.Write(ref quotaDisplayRevision, next);
        QuotaChanged?.Invoke();
        return result;
    });

    void EnsureQuotaResetAllowed()
    {
        if (Phase is SessionPhase.Dungeon or SessionPhase.Settlement || raidCombat is { } raid &&
            (raid.Battle.View.State != AntonRaidBattleState.Completed || raid.Pending.Count != 0))
            throw new InvalidOperationException("角色正在副本、攻坚战或奖励结算中，请结束后再刷新额度");
    }
}
