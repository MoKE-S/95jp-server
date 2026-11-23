using System.Collections.Frozen;

namespace DfoServer.GameWorld.Items;

internal sealed class EpicCollectionCatalog
{
    readonly ItemCatalog items;
    readonly FrozenSet<int> ids;
    readonly FrozenDictionary<(byte Level, string Name), int> byTemplate;

    internal static bool IsDisplayBox(CollectBoxEntry box) =>
        box.Index is >= 1 and <= 3 && box.Slots.Any(slot => slot.Metadata is >= 201 and <= 203);

    internal static EpicCollectionCatalog? Load(CollectBoxCatalog boxes, ItemCatalog items)
    {
        if (!boxes.Entries.Any(IsDisplayBox)) return null;
        if (boxes.Entries.Length != 3 || boxes.Entries.Any(box => !IsDisplayBox(box)))
            throw new InvalidDataException("史诗收集箱必须配置三个展示箱");
        return new(boxes, items);
    }

    EpicCollectionCatalog(CollectBoxCatalog boxes, ItemCatalog items)
    {
        this.items = items;
        using var stream = typeof(EpicCollectionCatalog).Assembly.GetManifestResourceStream("DfoServer.Resources.epic-collection.txt")
            ?? throw new InvalidDataException("史诗收集目录缺失");
        using var reader = new StreamReader(stream);
        var representatives = new List<ItemTemplate>(540);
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
        if (representatives.Count != 540)
            throw new InvalidDataException("史诗收集目录件数不符");

        foreach (var (level, count) in new (byte Level, int Count)[] { (85, 185), (90, 110), (95, 245) })
        {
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
        ids = representatives.Select(item => item.Id).ToFrozenSet();
        byTemplate = representatives.ToFrozenDictionary(item => (item.MinimumLevel, item.Name), item => item.Id);
    }

    internal int Resolve(int id)
    {
        if (ids.Contains(id)) return id;
        return items.TryGet(id, out var item) && Eligible(item) ? byTemplate.GetValueOrDefault((item.MinimumLevel, item.Name)) : 0;
    }

    static bool Eligible(ItemTemplate item) => item.Kind == ItemKind.Equipment && item.Rarity == 4 &&
        item.MinimumLevel is 85 or 90 or 95 && item.EquipmentSlot is 12 or >= 14 and <= 25 &&
        !string.IsNullOrWhiteSpace(item.Name);
}
