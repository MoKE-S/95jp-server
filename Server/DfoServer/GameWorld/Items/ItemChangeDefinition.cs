using System.Collections.Frozen;
using PvfLib;

namespace DfoServer.GameWorld.Items;

internal sealed class ItemChangeDefinition(FrozenDictionary<int, ItemChangePool> inputs)
{
    internal const string Label = "[item change]";
    internal ItemChangePool? Resolve(int itemId) => inputs.GetValueOrDefault(itemId);

    internal static ItemChangeDefinition Parse(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve)
    {
        var doc = new PvfTokenDocument(tokens, resolve);
        var inputs = new Dictionary<int, int>();
        var outputs = new Dictionary<int, List<(int Id, int Weight)>>();
        foreach (var section in doc.Sections.Where(section => section.Name is "transformation input" or "transformation output"))
        {
            var values = section.Values;
            if (!section.IsBlock || !section.Children.IsEmpty || values.Length < 2 ||
                values[0].Value < 0 || values.Any(token => token.Type > 1))
                throw Invalid();
            int group = values[0].Value;
            if (section.Name == "transformation input")
            {
                foreach (var token in values.Skip(1))
                    if (token.Value <= 0 || !inputs.TryAdd(token.Value, group) && inputs[token.Value] != group)
                        throw Invalid();
                continue;
            }
            if (values.Length % 2 != 1) throw Invalid();
            if (!outputs.TryGetValue(group, out var pool)) outputs.Add(group, pool = []);
            for (int i = 1; i < values.Length; i += 2)
            {
                int id = values[i].Value, weight = values[i + 1].Value;
                if (id <= 0 || weight < 0) throw Invalid();
                if (weight > 0) pool.Add((id, weight));
            }
        }
        if (inputs.Count == 0 || !inputs.Values.ToHashSet().SetEquals(outputs.Keys) ||
            outputs.Values.Any(rows => rows.Count == 0) || doc.Diagnostics.Any(message =>
                message.EndsWith("transformation input", StringComparison.Ordinal) ||
                message.EndsWith("transformation output", StringComparison.Ordinal)))
            throw Invalid();
        var pools = outputs.ToDictionary(pair => pair.Key, pair => new ItemChangePool(pair.Value));
        return new(inputs.ToFrozenDictionary(pair => pair.Key, pair => pools[pair.Value]));

        static InvalidDataException Invalid() => new("无效的道具转换输入或输出组");
    }
}

internal sealed class ItemChangePool(List<(int Id, int Weight)> rows)
{
    public IEnumerable<int> Items => rows.Select(row => row.Id);
    public long TotalWeight { get; } = rows.Sum(row => (long)row.Weight);

    public int Select(long roll)
    {
        if (roll < 0 || roll >= TotalWeight) throw new ArgumentOutOfRangeException(nameof(roll));
        foreach (var (id, weight) in rows)
        {
            if (roll < weight) return id;
            roll -= weight;
        }
        throw new InvalidOperationException("道具转换权重与奖池不一致");
    }
}
