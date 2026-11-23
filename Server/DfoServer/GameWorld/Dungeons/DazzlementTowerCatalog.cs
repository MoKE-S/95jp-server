using System.Collections.Immutable;
using PvfLib;

namespace DfoServer.GameWorld.Dungeons;

internal readonly record struct DazzlementDungeonEntry(int DungeonId, int Grade, int Weight);

internal sealed class DazzlementTowerCatalog
{
    public const string ResourcePath = "etc/towerofdazzlement.etc";
    public const int SelectSlotCount = 4;

    readonly (int Count, int Weight)[] basicRewards;
    readonly DazzlementDungeonEntry[] dungeons;
    readonly Dictionary<int, (int Rolls, (int ItemId, int Count, int Weight)[] Entries)> dropPools = [];
    readonly Dictionary<int, int> openSlots = [];

    public int MaxLayer { get; }
    public int BasicRewardItemId { get; }
    public int BaseLayerDungeonId { get; }
    public int OpenSlotKeyItemId { get; }
    public IReadOnlyDictionary<int, DazzlementDungeonEntry> DungeonsById { get; }

    public DazzlementTowerCatalog(PvfArchive archive)
    {
        var document = new PvfTokenDocument(archive.ReadTokens(ResourcePath), archive.ResolveString);
        if (!document.Diagnostics.IsEmpty) throw new InvalidDataException("眩惑之塔专表块结构异常");
        MaxLayer = Scalar("max layer", 100);
        BasicRewardItemId = Scalar("basic reward item index");
        BaseLayerDungeonId = Scalar("base layer dungeon index");
        OpenSlotKeyItemId = Scalar("open slot key item index");

        basicRewards = Values(Required("basic reward drop count"), block: true).Chunk(2).Select(pair =>
            pair is [> 0, > 0] ? (pair[0], pair[1]) : throw Malformed("basic reward drop count")).ToArray();
        ValidateWeights(basicRewards.Select(row => row.Weight));

        foreach (var pair in Values(Required("open reward slot"), block: true).Chunk(2))
        {
            if (pair is not [> 0, > 0] || pair[0] > MaxLayer || pair[1] >= SelectSlotCount ||
                openSlots.ContainsValue(pair[1]) || !openSlots.TryAdd(pair[0], pair[1]))
                throw Malformed("open reward slot");
        }

        dungeons = Values(Required("dungeon list"), block: true).Chunk(3).Select(row =>
            row is [> 0, >= 0, > 0] ? new DazzlementDungeonEntry(row[0], row[1], row[2]) :
                throw Malformed("dungeon list")).ToArray();
        ValidateWeights(dungeons.Select(row => row.Weight));
        if (dungeons.Select(row => row.DungeonId).Distinct().Count() != dungeons.Length)
            throw Malformed("dungeon list");
        DungeonsById = dungeons.ToDictionary(row => row.DungeonId);
        if (!DungeonsById.ContainsKey(BaseLayerDungeonId)) throw Malformed("base layer dungeon index");

        foreach (var section in document.Sections.Where(row => row.Name == "drop list"))
        {
            int[] values = Values(section, block: true);
            if (values.Length < 5 || values[0] < 0 || values[1] is < 1 or > 253) throw Malformed(section.Name);
            var entries = values.Skip(2).Chunk(3).Select(row =>
                row is [> 0, > 0, > 0] ? (ItemId: row[0], Count: row[2], Weight: row[1]) :
                    throw Malformed(section.Name)).ToArray();
            ValidateWeights(entries.Select(row => row.Weight));
            if (!dropPools.TryAdd(values[0], (values[1], entries))) throw Malformed(section.Name);
        }
        if (dungeons.Any(row => !dropPools.ContainsKey(row.Grade))) throw Malformed("drop list");

        PvfTokenSection Required(string name)
        {
            var rows = document.Sections.Where(row => row.Name == name).ToArray();
            return rows.Length == 1 ? rows[0] : throw Malformed(name);
        }

        int Scalar(string name, int maximum = int.MaxValue)
        {
            var values = Values(Required(name), block: false);
            return values is [> 0] && values[0] <= maximum ? values[0] : throw Malformed(name);
        }
    }

    static int[] Values(PvfTokenSection section, bool block) =>
        section.IsBlock == block && section.Children.IsEmpty && !section.Values.IsEmpty && section.Values.All(token => token.Type == 0)
            ? section.Values.Select(token => token.Value).ToArray() : throw Malformed(section.Name);

    static void ValidateWeights(IEnumerable<int> weights)
    {
        if (weights.Sum(weight => (long)weight) is <= 0 or > int.MaxValue) throw Malformed("weight");
    }

    static InvalidDataException Malformed(string field) => new($"眩惑之塔资源字段非法：{field}");

    static T Select<T>(T[] rows, Func<T, int> weight, Func<int, int> draw)
    {
        int sum = rows.Sum(weight);
        int roll = draw(sum);
        if (roll < 0 || roll >= sum) throw Malformed("roll");
        foreach (var row in rows)
        {
            roll -= weight(row);
            if (roll < 0) return row;
        }
        throw Malformed("weight");
    }

    public DazzlementDungeonEntry SelectDungeon(Func<int, int> draw) => Select(dungeons, row => row.Weight, draw);
    public int RollBasicRewardCount(Func<int, int> draw) => Select(basicRewards, row => row.Weight, draw).Count;
    public int? UnlockedSlotForFloor(int floor) => openSlots.TryGetValue(floor, out int slot) ? slot : null;

    public ImmutableArray<(int ItemId, int Count)> RollStashDrops(int grade, Func<int, int> draw)
    {
        var (rolls, entries) = dropPools[grade];
        var drops = ImmutableArray.CreateBuilder<(int, int)>(rolls);
        for (int i = 0; i < rolls; i++)
        {
            var row = Select(entries, entry => entry.Weight, draw);
            drops.Add((row.ItemId, row.Count));
        }
        return drops.MoveToImmutable();
    }
}
