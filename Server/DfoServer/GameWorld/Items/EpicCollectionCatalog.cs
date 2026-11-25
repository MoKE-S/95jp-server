using System.Collections.Frozen;

namespace DfoServer.GameWorld.Items;

internal sealed class EpicCollectionCatalog
{
    readonly ItemCatalog items;
    readonly FrozenDictionary<int, byte> levels;
    readonly FrozenDictionary<(byte Level, string Name), int> byTemplate;
    internal IReadOnlyList<int> EntryIds { get; }
    internal string OpeningRevision { get; }
    internal CollectBoxEntry? NativeBox { get; }

    internal static bool IsDisplayBox(CollectBoxEntry box) =>
        box.Index is >= 1 and <= 3 && box.Slots.Any(slot => slot.Metadata is >= 201 and <= 203);

    internal static EpicCollectionCatalog? Load(CollectBoxCatalog boxes, ItemCatalog items)
    {
        bool display = boxes.Entries.Any(IsDisplayBox);
        boxes.TryGet(9, out var native);
        if (native is not null && (native.Slots.Length != 24 || native.ResolveExpiration(null) is not null ||
            !native.Slots.Select(slot => slot.Metadata).SequenceEqual(Enumerable.Range(101, 24)) ||
            native.Slots.Any(slot => slot.ItemId <= 0)))
            throw new InvalidDataException("史诗收集箱 9 号属性资源无效");
        if (!display && native is null) return null;
        if (display && (boxes.Entries.Length != 3 || boxes.Entries.Any(box => !IsDisplayBox(box))))
            throw new InvalidDataException("史诗收集箱必须配置三个展示箱");
        return new(boxes, items, native);
    }

    EpicCollectionCatalog(CollectBoxCatalog boxes, ItemCatalog items, CollectBoxEntry? native)
    {
        this.items = items;
        NativeBox = native;
        using var stream = typeof(EpicCollectionCatalog).Assembly.GetManifestResourceStream("DfoServer.Resources.epic-collection.txt")
            ?? throw new InvalidDataException("史诗收集目录缺失");
        using var reader = new StreamReader(stream);
        var representatives = new List<ItemTemplate>(577);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields is not [var levelText, var idText] ||
                !byte.TryParse(levelText, System.Globalization.NumberStyles.None, null, out byte level) ||
                !int.TryParse(idText, System.Globalization.NumberStyles.None, null, out int id))
                throw new InvalidDataException("史诗收集目录行无效");
            var item = items.Get(id);
            if (item.MinimumLevel != level || !Eligible(item))
                throw new InvalidDataException($"史诗收集目录模板无效：{id}");
            representatives.Add(item);
        }
        if (representatives.Count != 577)
            throw new InvalidDataException("史诗收集目录件数不符");

        foreach (var (level, count) in new (byte Level, int Count)[] { (85, 185), (90, 147), (95, 245) })
        {
            if (representatives.Count(item => item.MinimumLevel == level) != count)
                throw new InvalidDataException($"史诗收集目录分级件数不符：{level}");
            if (native is not null) continue;
            byte index = checked((byte)(3 - (level - 85) / 5));
            var box = boxes.Get(index);
            var rows = box.Slots.Where(slot => slot.ItemId > 0).ToArray();
            if (box.SlotsPerRow is not (2 or 4) || box.Rows != (count + box.SlotsPerRow - 1) / box.SlotsPerRow ||
                box.ResolveExpiration(null) is not null || !box.Extensions.IsEmpty || rows.Length != count ||
                rows.Any(slot => slot.Metadata != 204 - index) ||
                !rows.Select(slot => slot.ItemId).SequenceEqual(representatives.Where(item => item.MinimumLevel == level)
                    .OrderBy(item => item.Id).Select(item => item.Id)))
                throw new InvalidDataException($"史诗收集箱格位与发行目录不符：{index}");
        }
        EntryIds = representatives.OrderBy(item => item.MinimumLevel).ThenBy(item => item.Id).Select(item => item.Id).ToArray();
        OpeningRevision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join('\n', EntryIds.Select(id => FormattableString.Invariant($"{items.Get(id).MinimumLevel} {id}"))))));
        levels = representatives.ToFrozenDictionary(item => item.Id, item => item.MinimumLevel);
        byTemplate = representatives.ToFrozenDictionary(item => (item.MinimumLevel, item.Name), item => item.Id);
    }

    internal int Level(int id) => levels.GetValueOrDefault(id);

    internal int Resolve(int id)
    {
        if (levels.ContainsKey(id)) return id;
        return items.TryGet(id, out var item) && Eligible(item) ? byTemplate.GetValueOrDefault((item.MinimumLevel, item.Name)) : 0;
    }

    static bool Eligible(ItemTemplate item) => item.Kind == ItemKind.Equipment && item.Rarity == 4 &&
        item.MinimumLevel is 85 or 90 or 95 && item.EquipmentSlot is 12 or >= 14 and <= 25 &&
        !string.IsNullOrWhiteSpace(item.Name);
}
