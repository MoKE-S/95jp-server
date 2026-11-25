using System.Collections.Concurrent;
using System.Collections.Immutable;
using PvfLib;

namespace DfoServer.GameWorld.Items;

// 官方风格战斗力（cp-official/v1）只读取装备脚本中的静态数值与伤害词条；不执行条件脚本，不读客户端面板。
// Stat 为规范化名称；Mode 为 `+`/`%`；Element 仅白字使用，`all` 表示无属性白字。Conditional 区分条件阶梯与普通叠加。
internal sealed record CombatEffectRow(string Stat, string Mode, string Element, double Value, bool Conditional = false)
{
    public bool Standing { get; init; }
    public bool RevisedOnly { get; init; }
    public bool ExcludedFromRework { get; init; }
    public int? HighestElementWhiteGroup { get; init; }
    public int WhiteSelector { get; init; } = -1;
    public int? MinimumUpgrade { get; init; }
    public int MaximumUpgrade { get; init; }

    public bool StaticAttribute => Mode is "+" or "%" && Stat is "physical attack" or "magical attack" or
        "equipment physical attack" or "equipment magical attack" or "separate attack" or "physical critical hit" or
        "magical critical hit" or "all elemental attack" or "fire attack" or "water attack" or "dark attack" or
        "light attack" or "unique increase damage" or "add increase damage" or "unique increase critical damage" or
        "add increase critical damage" or "all attack bonus rate" or "skill attack bonus rate" or "add absolute damage buff";

    public bool AppliesToStaticScore(int upgrade) => !ExcludedFromRework &&
        (MinimumUpgrade is not { } minimum || upgrade >= minimum && upgrade <= MaximumUpgrade) &&
        (!Conditional || Standing || MinimumUpgrade is not null || StaticAttribute && Value > 0);

    public bool AppliesToStandingScore(int upgrade) => !ExcludedFromRework &&
        (!Conditional || Standing || MinimumUpgrade is { } minimum && upgrade >= minimum && upgrade <= MaximumUpgrade);
}
internal sealed record CombatSetTier(int Threshold, ImmutableArray<CombatEffectRow> Rows);

internal sealed partial class CharacterInvestmentMetadataCatalog
{
    readonly ConcurrentDictionary<int, Lazy<ImmutableArray<CombatEffectRow>>> combatItems = new();
    readonly ConcurrentDictionary<int, Lazy<ImmutableArray<CombatSetTier>>> combatSets = new();
    readonly ConcurrentDictionary<int, Lazy<ImmutableArray<CombatEffectRow>>> combatCollectBoxes = new();

    // 根级数值（力量/智力/三攻/暴击/属强）只取根声明；伤害词条（白字/黄字/爆伤/黄追/爆追/技攻/所攻）
    // 可能位于 [if]/[then] 等条件块内，按“装备常驻面板口径”递归收集。
    static readonly ImmutableHashSet<string> RootStats = ImmutableHashSet.Create(StringComparer.Ordinal,
        "physical attack", "magical attack", "equipment physical attack", "equipment magical attack", "separate attack",
        "physical critical hit", "magical critical hit", "all elemental attack", "fire attack", "water attack",
        "dark attack", "light attack");
    static readonly ImmutableHashSet<string> StatBlockStats = ImmutableHashSet.Create(StringComparer.Ordinal,
        "physical attack", "magical attack", "equipment physical attack", "equipment magical attack", "separate attack",
        "physical critical hit", "magical critical hit", "all elemental attack", "fire attack", "water attack",
        "dark attack", "light attack", "skill attack bonus rate", "all attack bonus rate", "add increase damage",
        "add increase critical damage");

    // 仅供资源自测普查；运行时按已穿戴物品逐件查询。
    internal IEnumerable<int> CombatEquipmentIds => equipment.Keys;

    public ImmutableArray<CombatEffectRow> ReadCombatEffects(int itemId)
    {
        if (!equipment.TryGetValue(itemId, out var path))
            throw new InvalidDataException("战斗力装备模板不存在");
        return combatItems.GetOrAdd(itemId, _ => new(() =>
        {
            var chain = EquipmentChain(Path("equipment", path));
            var names = chain.SelectMany(document => document.Sections.Select(row => row.Name)).Distinct(StringComparer.Ordinal);
            var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
            var effective = names.Where(name => name != "piece set ability")
                .ToDictionary(name => name, name => CombatEffective(chain, name), StringComparer.Ordinal);
            foreach (var document in chain)
                CollectRows(document.Sections, rows, root: true, included: row =>
                    effective.TryGetValue(row.Name, out var candidates) && candidates.Any(candidate => ReferenceEquals(candidate, row)));
            return rows.ToImmutable();
        })).Value;
    }

    // 战斗力只需成员归属：取子层优先的首个正整数套装编号；不复用建设分的严格阶梯校验（真实资源大量空阶梯/重复件数）。
    public int? ReadCombatSetId(int itemId)
    {
        if (!equipment.TryGetValue(itemId, out var path))
            throw new InvalidDataException("战斗力装备模板不存在");
        var declaration = CombatEffective(EquipmentChain(Path("equipment", path)), "part set index");
        foreach (var row in declaration)
            if (!row.IsBlock && row.Values.FirstOrDefault(t => t.Type == 0).Value is > 0 and var id) return id;
        return null;
    }

    public ImmutableArray<CombatSetTier> ReadCombatSetTiers(int setId)
    {
        return combatSets.GetOrAdd(setId, id => new(() =>
        {
            var tiers = CombatEffective(EquipmentChain(SetPath(id)), "piece set ability");
            // 同件数重复声明合并词条（子层已优先），空效果阶梯仍计件数分；件数头非法才拒绝。
            var merged = new SortedDictionary<int, ImmutableArray<CombatEffectRow>.Builder>();
            foreach (var tier in tiers)
            {
                if (!tier.IsBlock || tier.Values.Length != 1 || tier.Values[0].Type != 0 || tier.Values[0].Value <= 0)
                    throw new InvalidDataException("战斗力套装阶梯无效");
                if (!merged.TryGetValue(tier.Values[0].Value, out var rows))
                    merged.Add(tier.Values[0].Value, rows = ImmutableArray.CreateBuilder<CombatEffectRow>());
                CollectRows(tier.Children, rows, root: true);
            }
            return merged.Select(pair => new CombatSetTier(pair.Key, pair.Value.ToImmutable())).ToImmutableArray();
        })).Value;
    }

    public ImmutableArray<CombatEffectRow> ReadCombatEnchant(int cardId, byte index)
    {
        if (cardId <= 0 || !stackable.TryGetValue(cardId, out var path))
            throw new InvalidDataException("战斗力附魔卡不存在");
        var document = Document(Path("stackable", path));
        var table = One(document, "enchant table");
        if (table is null || !table.IsBlock) throw new InvalidDataException("战斗力附魔表缺失");
        var entry = table.Children.FirstOrDefault(row => row.Name == "enchant index" && row.Values.Length == 1 &&
            row.Values[0].Type == 0 && row.Values[0].Value == index);
        if (entry is null) throw new InvalidDataException("战斗力附魔索引缺失");
        var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
        CollectRows(entry.Children, rows, root: true);
        return rows.ToImmutable();
    }

    public ImmutableArray<CombatEffectRow> ReadCombatCollectBox(int rewardId) =>
        combatCollectBoxes.GetOrAdd(rewardId, id => new(() =>
        {
            var matches = Document("localization/collectbox/collectboxbuffinfo.etc").Sections
                .Where(row => row.Name == "enchant info" && row.IsBlock &&
                    row.Values is [{ Type: 0, Value: var value }] && value == id).ToArray();
            if (matches is not [var section])
                throw new InvalidDataException("战斗力收集箱奖励不存在或重复");
            var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
            CollectRows(section.Children, rows, root: true);
            return rows.ToImmutable();
        })).Value;

    void CollectRows(ImmutableArray<PvfTokenSection> sections, ImmutableArray<CombatEffectRow>.Builder rows,
        bool root, bool conditional = false, Func<PvfTokenSection, bool>? included = null)
    {
        PvfTokenSection? previous = null;
        foreach (var section in sections)
        {
            if (included is not null && !included(section))
            {
                previous = null;
                continue;
            }
            if (section.Name == "then" && previous is { IsBlock: true } condition)
            {
                int start = rows.Count;
                Collect(section, rows, root, conditional);
                bool highest = HighestElementWhiteCondition(condition, section, out int group);
                bool standing = StandingCondition(condition, section, out int? minimum, out int maximum);
                for (int at = start; at < rows.Count; at++)
                    if (highest) rows[at] = rows[at] with { Standing = true, HighestElementWhiteGroup = group };
                    else if (standing) rows[at] = rows[at] with { Standing = minimum is null, MinimumUpgrade = minimum, MaximumUpgrade = maximum };
            }
            else Collect(section, rows, root, conditional);
            previous = section.Name == "if" && !conditional ? section : null;
        }
    }

    bool HighestElementWhiteCondition(PvfTokenSection condition, PvfTokenSection action, out int group)
    {
        group = 0;
        if (!condition.IsBlock || !action.IsBlock || !condition.Values.IsEmpty || !action.Values.IsEmpty ||
            condition.Children.Length != 2 || action.Children.Length != 3) return false;
        var times = condition.Children.Where(row => row.Name == "time").ToArray();
        var compares = condition.Children.Where(row => row.Name == "compare stat").ToArray();
        if (times is not [var time] || compares is not [var compare] || time.IsBlock || !time.Children.IsEmpty ||
            time.Values.Length != 3 || Number(time.Values[0]) is not (> 0 and <= 5000) || Number(time.Values[1]) != 1 ||
            Number(time.Values[2]) != 0 && Number(time.Values[2]) != Number(time.Values[0]) ||
            !compare.IsBlock || !compare.Values.IsEmpty || compare.Children is not [var targetStat] ||
            targetStat.Name != "compare target stat" || targetStat.IsBlock || !targetStat.Children.IsEmpty ||
            targetStat.Values.Length != 2 || Text(targetStat.Values[1]) != "maximum") return false;
        string? element = Text(targetStat.Values[0]) switch
        { "fire attack" => "fire", "water attack" => "water", "light attack" => "light", "dark attack" => "dark", _ => null };
        var targets = action.Children.Where(row => row.Name == "target").ToArray();
        var durations = action.Children.Where(row => row.Name == "equipment duration").ToArray();
        var whites = action.Children.Where(row => row.Name == "add absolute damage buff").ToArray();
        if (element is null || targets is not [var target] || durations is not [var duration] || whites is not [var white] ||
            target.IsBlock || !target.Children.IsEmpty || target.Values.Length != 2 || Text(target.Values[0]) != "myself" ||
            Number(target.Values[1]) != -1 || duration.IsBlock || !duration.Children.IsEmpty || duration.Values.Length != 1 ||
            Number(duration.Values[0]) is not { } seconds || seconds != 0 && seconds < Number(time.Values[0]) ||
            white.IsBlock || !white.Children.IsEmpty || white.Values.Length != 4 || white.Values[0].Type != 0 ||
            Text(white.Values[1]) != element || Text(white.Values[2]) != "%" || Number(white.Values[3]) is not > 0) return false;
        group = white.Values[0].Value;
        return true;
    }

    bool StandingCondition(PvfTokenSection condition, PvfTokenSection action, out int? minimum, out int maximum)
    {
        minimum = null;
        maximum = 31;
        if (!condition.Values.IsEmpty || !action.Values.IsEmpty) return false;
        double interval = 0;
        foreach (var child in condition.Children)
        {
            var values = child.Values;
            if (!child.Children.IsEmpty) return false;
            if (child.Name == "stat change" && !child.IsBlock && values.Length == 4 &&
                Text(values[0]) == "hp" && Text(values[1]) == ">" && Text(values[2]) == "%" && Number(values[3]) == 0)
                continue;
            if (child.Name == "equipment upgrade" && values.Length == 8 &&
                Text(values[0]) == "upgrade" && Text(values[4]) == "amplify" &&
                Text(values[1]) is "=" or ">=" && Text(values[1]) == Text(values[5]) &&
                Number(values[3]) == 0 && Number(values[7]) == 0 &&
                values[2] is { Type: 0, Value: >= 0 and <= 31 } lower && lower == values[6])
            {
                minimum = lower.Value;
                if (Text(values[1]) == "=") maximum = lower.Value;
                continue;
            }
            if (child.Name == "module" && child.IsBlock &&
                values.Any(token => Text(token) is "[dungeon]" or "[dungeon type]") &&
                values.All(token => Text(token) is "[dungeon]" or "[dungeon type]" or "[assault]" or
                    "[blood system]" or "[dead tower]" or "[tournament dungeon]" or "[war room]"))
                continue;
            if (child.Name == "time" && !child.IsBlock && interval == 0 && values.Length == 3 &&
                Number(values[0]) is > 0 and <= 5000 and var time && Number(values[1]) == 1 &&
                (Number(values[2]) == 0 || Number(values[2]) == time))
            {
                interval = time;
                continue;
            }
            return false;
        }
        return interval > 0 && action.Children.Count(row => row.Name == "target") == 1 &&
            action.Children.Count(row => row.Name == "equipment duration") == 1 &&
            action.Children.All(row => !row.IsBlock && row.Name switch
            {
                "target" => row.Values.Length == 2 && Text(row.Values[0]) == "myself" && Number(row.Values[1]) == -1,
                "equipment duration" => row.Values.Length == 1 &&
                    (Number(row.Values[0]) == 0 || Number(row.Values[0]) >= interval),
                "stat" or "stat by condition" or "unique stat by condition" or "unique increase damage" or
                    "unique increase critical damage" or "add absolute damage buff" => true,
                _ => false
            });
    }

    void Collect(PvfTokenSection row, ImmutableArray<CombatEffectRow>.Builder rows, bool root, bool conditional = false)
    {
        conditional |= row.Name is "stat by condition" or "if" or "then" or "else" or "condition";
        InvalidDataException Invalid() => new("战斗力词条无效: " + row.Name);
        double Amount(int index)
        {
            if (index >= row.Values.Length || Number(row.Values[index]) is not { } value)
                throw Invalid();
            return value;
        }
        switch (row.Name)
        {
            case "pvp":
                int start = rows.Count;
                CollectRows(row.Children, rows, root: false, conditional);
                for (int at = start; at < rows.Count; at++)
                    rows[at] = rows[at] with { ExcludedFromRework = true };
                return;
            case "add physical critical hit" or "add magical critical hit" when root:
                if (row.IsBlock || row.Values.Length != 1) throw Invalid();
                rows.Add(new(row.Name[4..], "+", "", Amount(0), conditional) { RevisedOnly = true });
                return;
            case "add physical attack" or "add magical attack" or "add separate attack" or
                "add equipment physical attack" or "add equipment magical attack" when root:
                if (row.IsBlock || row.Values.IsEmpty || row.Values.Any(token => Number(token) is null)) throw Invalid();
                rows.Add(new(row.Name[4..], "+", "", Amount(0), conditional) { RevisedOnly = true });
                return;
            case var name when root && RootStats.Contains(name):
                if (row.IsBlock || row.Values.IsEmpty) throw Invalid();
                // 根属性允许资源中的数值向量，但不能越过坏字段寻找后续数值。
                if (row.Values.Any(t => Number(t) is null)) throw Invalid();
                rows.Add(new(name, "+", "", Amount(0), conditional));
                return;
            case "stat":
            case "stat by condition":
            case "unique stat by condition":
                int first = row.Name == "unique stat by condition" ? 1 : 0;
                if (row.Values.Length <= first || Text(row.Values[first]) is not { } stat) throw Invalid();
                if (!StatBlockStats.Contains(stat)) break;
                if (row.Values.Length < first + 3 || Text(row.Values[first + 1]) is not ("+" or "%")) throw Invalid();
                rows.Add(new(stat, Text(row.Values[first + 1])!, "", Amount(first + 2), conditional) { RevisedOnly = first != 0 });
                break;
            case "unique increase damage":
            case "unique increase critical damage":
                if (row.Values.Length < 3 || row.Values[0].Type != 0 || Text(row.Values[1]) != "%") throw Invalid();
                rows.Add(new(row.Name, "%", "", Amount(2), conditional));
                break;
            case "add absolute damage buff":
                if (row.Values.Length < 4 || row.Values[0].Type != 0 ||
                    Text(row.Values[1]) is not ("all" or "fire" or "water" or "dark" or "light") ||
                    Text(row.Values[2]) is not ("+" or "%")) throw Invalid();
                double white = Amount(3);
                // 合法的 + 为固定追加伤害，不属于百分比白字乘区；仍验证结构与数值。
                if (Text(row.Values[2]) == "%")
                    rows.Add(new(row.Name, "%", Text(row.Values[1])!, white, conditional) { WhiteSelector = row.Values[0].Value });
                break;
        }
        CollectRows(row.Children, rows, root: false, conditional);
    }

    // 与 Effective 同为子层优先，但允许同名字段同时出现在条件块内（伤害词条常见）。
    static PvfTokenSection[] CombatEffective(IEnumerable<PvfTokenDocument> chain, string name)
    {
        foreach (var document in chain)
        {
            var rows = document.Sections.Where(row => row.Name == name).ToArray();
            if (rows.Length != 0) return rows;
        }
        return [];
    }

    string? Text(PvfToken token) => token.Type is 6 or 7 ? resolve(token.Value) : null;
    static double? Number(PvfToken token)
    {
        double value = token.Type switch
        {
            0 => token.Value,
            2 => BitConverter.Int32BitsToSingle(token.Value),
            _ => double.NaN
        };
        return double.IsFinite(value) ? value : null;
    }
}
