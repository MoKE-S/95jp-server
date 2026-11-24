using System.Collections.Immutable;
using PvfLib;

namespace DfoServer.GameWorld.Items;

internal readonly record struct DungeonFreePassCost(int World, int Route, int ItemId, int Count)
{
    public static ImmutableArray<DungeonFreePassCost> Load(PvfArchive archive)
    {
        if (!archive.Contains(CosmoPassCost.Path)) return [];
        var document = new PvfTokenDocument(archive.ReadTokens(CosmoPassCost.Path), archive.ResolveString);
        var sections = document.Sections.Where(section => section.Name == "freepass item").ToArray();
        if (sections.Length == 0) return [];
        if (!document.Diagnostics.IsEmpty || sections is not [{ IsBlock: true, Children.Length: 0 } section] ||
            section.Values.Length % 4 != 0 || section.Values.Any(value => value.Type != 0))
            throw new InvalidDataException("副本通行证声明须为唯一完整整数四元组表");
        var rows = ImmutableArray.CreateBuilder<DungeonFreePassCost>();
        var keys = new HashSet<(int, int, int)>();
        for (int at = 0; at < section.Values.Length; at += 4)
        {
            var row = new DungeonFreePassCost(section.Values[at].Value, section.Values[at + 1].Value,
                section.Values[at + 2].Value, section.Values[at + 3].Value);
            if (row.World <= 0 || row.ItemId <= 0 || row.Count <= 0)
                throw new InvalidDataException("副本通行证编号或费用无效");
            if (keys.Add((row.World, row.Route, row.ItemId))) rows.Add(row);
        }
        return rows.ToImmutable();
    }
}
