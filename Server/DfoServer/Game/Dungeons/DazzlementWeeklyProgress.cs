using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal readonly record struct DazzlementStashEntry(int ItemId, int Count)
{
    public static readonly DazzlementStashEntry Empty = new(-1, 0);
    public bool IsEmpty => this == Empty;
}

internal readonly record struct DazzlementSelectSlot(bool Unlocked, bool Claimed, int ItemId, int ItemCount);
internal readonly record struct DazzlementRewardSelection(int StashSlotIndex, int ItemId)
{
    public bool Skipped => StashSlotIndex == -1 && ItemId == 0;
}

internal sealed record DazzlementWeeklyProgress(int Week, byte ClearedFloors, int BasicRewardCount, bool BasicRewardClaimed,
    ImmutableArray<DazzlementSelectSlot> Slots, ImmutableArray<DazzlementStashEntry> Stash)
{
    public static DazzlementWeeklyProgress Initial(int week) => new(week, 0, 0, false, [default, default, default], []);

    public bool HasUnclaimedRewards => BasicRewardCount > 0 && !BasicRewardClaimed ||
        Slots.Any(slot => slot.Unlocked && !slot.Claimed);

    public DazzlementWeeklyProgress ForPeriod(int week) => Week < week && !HasUnclaimedRewards ? Initial(week) : this;

    public string? EntryRejection(DazzlementTowerAdmission admission, DazzlementTowerCatalog catalog)
    {
        var progress = ForPeriod(admission.Week);
        if (progress.Week > admission.Week) return "dazzlement-period-rollback";
        if (progress.Week < admission.Week) return "dazzlement-unclaimed-weekly-reward";
        return progress.ClearedFloors >= catalog.MaxLayer ? "dazzlement-weekly-floors-cleared" : null;
    }

    public DazzlementFloorClear Clear(DazzlementTowerCatalog catalog, DazzlementTowerAdmission admission,
        DazzlementDungeonEntry dungeon, Func<int, int> draw)
    {
        byte floor = checked((byte)(ClearedFloors + 1));
        int basic = catalog.RollBasicRewardCount(draw);
        var drops = catalog.RollStashDrops(dungeon.Grade, draw);
        int? slot = catalog.UnlockedSlotForFloor(floor);
        var after = this with
        {
            ClearedFloors = floor,
            BasicRewardCount = checked(BasicRewardCount + basic),
            Slots = slot is { } index ? Slots.SetItem(index - 1, new(true, false, 0, 0)) : Slots,
            Stash = Stash.AddRange(drops.Select(row => new DazzlementStashEntry(row.ItemId, row.Count)))
        };
        var presented = ImmutableArray.CreateBuilder<(int ItemId, int Count)>();
        presented.Add((catalog.BasicRewardItemId, basic));
        presented.AddRange(drops);
        if (slot is not null) presented.Add((catalog.OpenSlotKeyItemId, 1));
        return new(admission, dungeon.DungeonId, floor, basic, slot, drops, presented.ToImmutable(), this, after);
    }

    public DazzlementClaimPlan? PlanClaim(DazzlementTowerAdmission period, DazzlementTowerCatalog catalog,
        IReadOnlyList<DazzlementRewardSelection> selections)
    {
        var progress = ForPeriod(period.Week);
        if (progress.Week > period.Week || progress.Week == period.Week && progress.ClearedFloors < catalog.MaxLayer ||
            !progress.HasUnclaimedRewards || selections.Count != DazzlementTowerCatalog.SelectSlotCount)
            return null;
        var grants = ImmutableArray.CreateBuilder<InventoryReward>();
        var slots = progress.Slots.ToBuilder();
        var stash = progress.Stash.ToBuilder();
        var basic = selections[0];
        if (basic.StashSlotIndex != -1) return null;
        if (!basic.Skipped)
        {
            if (basic.ItemId != catalog.BasicRewardItemId || progress.BasicRewardCount <= 0 || progress.BasicRewardClaimed)
                return null;
            grants.Add(new(basic.ItemId, progress.BasicRewardCount));
        }
        for (int index = 1; index < selections.Count; index++)
        {
            var selection = selections[index];
            if (selection.Skipped) continue;
            if (slots[index - 1] is not { Unlocked: true, Claimed: false } ||
                selection.StashSlotIndex < 0 || selection.StashSlotIndex >= stash.Count)
                return null;
            var entry = stash[selection.StashSlotIndex];
            if (entry.IsEmpty || entry.ItemId != selection.ItemId) return null;
            stash[selection.StashSlotIndex] = DazzlementStashEntry.Empty;
            slots[index - 1] = new(true, true, entry.ItemId, entry.Count);
            grants.Add(new(entry.ItemId, entry.Count));
        }
        if (grants.Count == 0) return null;
        var after = progress with
        {
            BasicRewardClaimed = progress.BasicRewardClaimed || !basic.Skipped,
            Slots = slots.ToImmutable(), Stash = stash.ToImmutable()
        };
        return new(after.ForPeriod(period.Week), grants.ToImmutable());
    }

    public bool Matches(DazzlementWeeklyProgress other) =>
        Week == other.Week && ClearedFloors == other.ClearedFloors && BasicRewardCount == other.BasicRewardCount &&
        BasicRewardClaimed == other.BasicRewardClaimed && Slots.AsSpan().SequenceEqual(other.Slots.AsSpan()) &&
        Stash.AsSpan().SequenceEqual(other.Stash.AsSpan());
}

internal sealed record DazzlementClaimPlan(DazzlementWeeklyProgress After, ImmutableArray<InventoryReward> Grants);
internal sealed record DazzlementClaimResult(ushort Error, Character Character, InventoryPlan? Inventory);
internal sealed record DazzlementFloorClear(DazzlementTowerAdmission Admission, int DungeonId, byte ClearedFloor,
    int BasicRewardCount, int? UnlockedSlot, ImmutableArray<(int ItemId, int Count)> StashDrops,
    ImmutableArray<(int ItemId, int Count)> DisplayItems, DazzlementWeeklyProgress Before, DazzlementWeeklyProgress After);
