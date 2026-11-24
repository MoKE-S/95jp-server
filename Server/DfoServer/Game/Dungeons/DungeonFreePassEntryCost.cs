using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

internal static class DungeonFreePassEntryCost
{
    public static DungeonRequiredItem? Select(int dungeon, DungeonRequiredItem? original, InventorySnapshot inventory,
        EpicPieceCatalog? pieces, DateTimeOffset now, ImmutableArray<DungeonFreePassCost> passes)
    {
        if (pieces is null || original is not { Flag: 1 }) return original;
        if (passes.IsDefaultOrEmpty)
            return ParticularHellEntryCost.Select(dungeon, DaybreakEntryCost.Select(dungeon, original, inventory, pieces, now), inventory, pieces, now);
        var (world, route, another) = (dungeon, original.ItemId, original.Count) switch
        {
            (291100320 or 291100322, 10158964, 1) or (5349, 10158700, 6) => (45, -1, -1),
            (530, 10161610, 20) => (49, 70, 72),
            (316, 10158964, 2) => (39, 46, 44),
            (5097 or 5098, 10161610, 5) => (48, -1, -1),
            (>= 5335 and <= 5339, 10303752, 1) => (46, -1, -1),
            _ => (0, -1, -1)
        };
        if (world == 0) return original;
        var matching = passes.Where(row => row.World == world && (row.Route == route || row.Route == another));
        if (world == 39) matching = matching.OrderByDescending(row => row.Route == route);
        return Available(matching, inventory, pieces, now) is { } pass
            ? new(pass.ItemId, pass.Count, 1) : original;
    }

    public static DungeonRequiredItem? Ancient(InventorySnapshot inventory, EpicPieceCatalog? pieces, DateTimeOffset now,
        ImmutableArray<DungeonFreePassCost> passes) => pieces is not null && !passes.IsDefaultOrEmpty &&
        Available(passes.Where(row => row.World == 13 && row.Route == -1), inventory, pieces, now) is { } pass
            ? new(pass.ItemId, pass.Count, 1) : null;

    public static ItemMaterialCost Assault(AssaultModeMissionRequirement requirement, InventorySnapshot inventory,
        EpicPieceCatalog pieces, DateTimeOffset now, ImmutableArray<DungeonFreePassCost> passes) =>
        !passes.IsDefaultOrEmpty && Available(passes.Where(row => row.World == 49 && row.Route is 71 or 73),
            inventory, pieces, now) is { } pass ? new(pass.ItemId, pass.Count) : new(requirement.ItemId, requirement.ItemCount);

    static DungeonFreePassCost? Available(IEnumerable<DungeonFreePassCost> passes, InventorySnapshot inventory,
        EpicPieceCatalog pieces, DateTimeOffset now)
    {
        foreach (var pass in passes)
            if (InventoryMaterialConsumptionService.Plan(inventory, [new(pass.ItemId, pass.Count)], pieces, now).Accepted)
                return pass;
        return null;
    }
}
