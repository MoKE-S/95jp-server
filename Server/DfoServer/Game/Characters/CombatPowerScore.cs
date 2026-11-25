using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Characters;

internal readonly record struct CombatPowerBreakdown(int YellowBp, int YellowExtraBp, int CritDamageBp,
    int CritExtraBp, int EquipmentBp, int SkillAttackBp);

internal sealed record CombatPowerRework(int EquipmentPoints, int TalismanPoints, int RunePoints,
    int FinalDamageBp, int ElementalWhiteBp, int Physical, int Magical, int Independent, int Strength,
    int Intelligence, int Element, int PhysicalCritBp, int MagicalCritBp, int AvatarPoints,
    int PhysicalRateBp, int MagicalRateBp, int IndependentRateBp, int StrengthRateBp, int IntelligenceRateBp);

internal sealed record CombatPowerSources(Func<int, TalismanDefinition?> Talisman, Func<int, RuneDefinition?> Rune,
    Func<ImmutableArray<CombatEffectRow>> CollectBoxEffects);
// 官方「我的战斗力值」乘区模型的本服实现（cp-official/v1）。规格与假设见 Docs/模块/官方战斗力.md。
// 战斗力 = 基础属性分 × (1+白字) × (1+黄字) × (1+爆伤) × (1+装备)。
internal sealed record CombatPowerResult(ushort CharacterId, long CharacterRevision, long ObservedAt, bool Partial,
    int Total, int BaseScore, int WhiteBp, int YellowBp, int CritDamageBp, int EquipmentBp, int Grade,
    int MainStat, int Attack, int CritRate, int Element, ImmutableArray<string> Notes)
{
    public string GradeName => CombatPowerScore.GradeNames[Grade];
    public CombatPowerBreakdown? Breakdown { get; init; }
    public string Profession { get; init; } = "";
    public CombatPowerRework? Rework { get; init; }
}

internal static class CombatPowerScore
{
    public const string Profile = "cp-official";
    public const string Version = "v1";
    // 段位：武炼及以下取公开资料中的单职业样本档（阿修罗，2017），极尊/绝世/斗皇取95版本统一门槛（2018测试服报道）。
    public static readonly ImmutableArray<string> GradeNames = ["探索", "开拓", "无畏", "征服", "战绝", "英杰", "武炼", "极尊", "绝世", "斗皇"];
    public static readonly ImmutableArray<int> GradeThresholds = [0, 3500, 9000, 23000, 40000, 65000, 85000, 500000, 750000, 1200000];
    static readonly ImmutableArray<int> ReworkGradeThresholds = [0, 3100, 8100, 23000, 52000, 65000, 130000, 1000000, 1800000, 2700000];
    // 装备自身分（百分点×100），按 PVF rarity：普通/高级/稀有/神器/史诗/勇者/传说。
    static readonly int[] RarityBp = [0, 50, 100, 150, 250, 150, 200];
    const int UpgradeBp = 10;        // 每级强化/增幅 +0.1%
    const int SetPieceBp = 100;      // 套装每激活件数 +1%
    const double BaseDivisor = 1.5;  // 将样本角色基础属性分校准到公开样例（8764）量级
    static readonly string[] Elements = ["fire", "water", "dark", "light"];

    public static int GradeOf(long total, bool reworked = false)
    {
        var thresholds = reworked ? ReworkGradeThresholds : GradeThresholds;
        int grade = 0;
        for (int i = 0; i < thresholds.Length; i++) if (total >= thresholds[i]) grade = i;
        return grade;
    }

    public static CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot, CharacterStats? levelStats,
        Func<int, ItemTemplate> template, Func<int, ImmutableArray<CombatEffectRow>> effects,
        Func<int, byte, ImmutableArray<CombatEffectRow>> enchant, Func<int, int?> set,
        Func<int, ImmutableArray<CombatSetTier>> setTiers, CombatPowerSources? rework = null)
    {
        var notes = ImmutableArray.CreateBuilder<string>();
        bool partial = levelStats is null;
        if (levelStats is null) notes.Add("level_stats_unavailable");
        long observed = snapshot.Equipment.ObservedAt;
        var permanent = snapshot.Permanent;
        double strength = ((levelStats?.PhysicalAttack ?? 0) + permanent.Strength) / 10d;
        double intelligence = ((levelStats?.MagicalAttack ?? 0) + permanent.Intelligence) / 10d;
        double physical = 0, magical = 0, separate = 0, physicalCrit = 0, magicalCrit = 0, allElement = 0;
        var element = Elements.ToDictionary(e => e, _ => 0d, StringComparer.Ordinal);
        double equipmentBp = 0, yellowMax = 0, yellowAdd = 0, critMax = 0, critAdd = 0, allAttack = 0;
        double skillAttack = 1;
        double strengthRate = 0, intelligenceRate = 0, physicalRate = 0, magicalRate = 0, separateRate = 0;
        var whiteRows = new List<(string Element, double Value)>();
        var highestWhiteGroups = new List<List<(string Element, double Value)>>();
        var conditionalWhiteGroups = new List<List<(string Element, double Value)>>();
        bool reworked = rework is not null;
        int equipmentPoints = 0, avatarPoints = 0, talismanPoints = 0, runePoints = 0;
        var talismanSockets = new Dictionary<short, TalismanSocketColors>();
        var talismanSkills = new HashSet<int>();

        void Apply(IEnumerable<CombatEffectRow> rows, bool epicBead = false, int upgrade = 0)
        {
            if (epicBead) rows = rows.Where(row => row.Mode == "%" && row.Value > 0);
            var highest = new Dictionary<int, List<(string Element, double Value)>>();
            var conditionalWhite = new Dictionary<int, List<(string Element, double Value)>>();
            var staticRows = rows.Where(row => row.AppliesToStaticScore(upgrade)).ToArray();
            var effective = reworked ? staticRows.Where(row => !row.Conditional || row.Standing ||
                    row.HighestElementWhiteGroup is not null || row.Stat == "add absolute damage buff")
                .Concat(staticRows.Where(row => row.Conditional && !row.Standing && row.HighestElementWhiteGroup is null &&
                    row.Stat != "add absolute damage buff").GroupBy(row => (row.Stat, row.Mode, row.Element))
                    .Select(group => group.MaxBy(row => row.Value)!)) :
                rows.Where(r => !r.Conditional && !r.RevisedOnly).Concat(rows.Where(r => r.Conditional && !r.RevisedOnly)
                .GroupBy(r => (r.Stat, r.Mode, r.Element)).Select(g => g.MaxBy(r => r.Value)!));
            foreach (var row in effective)
            {
                double value = row.Value;
                var (stat, mode, elem) = (row.Stat, row.Mode, row.Element);
                switch (stat)
                {
                    case "physical attack" when mode == "%" && (epicBead || reworked): strengthRate += value; break;
                    case "magical attack" when mode == "%" && (epicBead || reworked): intelligenceRate += value; break;
                    case "equipment physical attack" when mode == "%" && (epicBead || reworked): physicalRate += value; break;
                    case "equipment magical attack" when mode == "%" && (epicBead || reworked): magicalRate += value; break;
                    case "separate attack" when mode == "%" && (epicBead || reworked): separateRate += value; break;
                    case "physical attack" when mode == "+": strength += value; break;
                    case "magical attack" when mode == "+": intelligence += value; break;
                    case "equipment physical attack" when mode == "+": physical += value; break;
                    case "equipment magical attack" when mode == "+": magical += value; break;
                    case "separate attack" when mode == "+": separate += value; break;
                    case "physical critical hit" when mode == "+": physicalCrit += value; break;
                    case "magical critical hit" when mode == "+": magicalCrit += value; break;
                    case "all elemental attack" when mode == "+": allElement += value; break;
                    case "fire attack" or "water attack" or "dark attack" or "light attack" when mode == "+":
                        element[stat[..stat.IndexOf(' ')]] += value; break;
                    case "unique increase damage": yellowMax = Math.Max(yellowMax, value); break;
                    case "add increase damage": yellowAdd += value; break;
                    case "unique increase critical damage": critMax = Math.Max(critMax, value); break;
                    case "add increase critical damage": critAdd += value; break;
                    case "all attack bonus rate" when mode == "%": allAttack += value; break;
                    case "skill attack bonus rate" when mode == "%": skillAttack *= 1 + value / 100d; break;
                    case "add absolute damage buff":
                        if (reworked && row.HighestElementWhiteGroup is { } group)
                        {
                            if (!highest.TryGetValue(group, out var options)) highest.Add(group, options = []);
                            options.Add((elem, value));
                        }
                        else if (reworked && row.Conditional && !row.Standing)
                        {
                            if (!conditionalWhite.TryGetValue(row.WhiteSelector, out var options))
                                conditionalWhite.Add(row.WhiteSelector, options = []);
                            options.Add((elem, value));
                        }
                        else whiteRows.Add((elem, value));
                        break;
                }
            }
            highestWhiteGroups.AddRange(highest.Values);
            conditionalWhiteGroups.AddRange(conditionalWhite.Values);
        }

        var setPieces = new Dictionary<int, int>();
        var beadSetSlots = new Dictionary<int, HashSet<byte>>();
        foreach (var item in snapshot.Worn.Where(i => i.Position.List == InventoryListType.Equipment).OrderBy(i => i.Position.Index))
        {
            var core = item.Core;
            if (item.IsExpired(observed)) continue;
            if (core.Kind is not (ItemKind.Equipment or ItemKind.Creature or ItemKind.CreatureEquipment) &&
                !(reworked && core.Kind is ItemKind.Avatar or ItemKind.GuildMedal or ItemKind.Talisman)) continue;
            if (reworked && core.Kind == ItemKind.Creature && item.Position.Index == 33) continue;
            string source = $"equipment:{item.Position.Index}/item:{core.ItemId}";
            try
            {
                var t = template(core.ItemId);
                if (rework is not null)
                {
                    short slot = item.Position.Index;
                    if (!MatchesWornSlot(t, core.Kind, slot)) throw new InvalidDataException("战力装备槽位无效");
                    if (core.Kind == ItemKind.Talisman)
                    {
                        var definition = rework.Talisman(core.ItemId);
                        if (definition?.SkillIndex is not { } skill || !definition.AllowsUse(snapshot.Level, snapshot.Job, snapshot.GrowType) ||
                            talismanSkills.Contains(skill))
                            throw new InvalidDataException("战力护石装配无效");
                        var colors = TalismanSocketColors.Read(core);
                        colors.Validate();
                        talismanSkills.Add(skill);
                        talismanSockets.Add(slot, colors);
                        talismanPoints += EquipmentPoints(t);
                        continue;
                    }
                    if (core.Kind is ItemKind.Avatar or ItemKind.Equipment or ItemKind.GuildMedal)
                    {
                        int points = EquipmentPoints(t);
                        equipmentPoints += points;
                        if (core.Kind == ItemKind.Avatar) avatarPoints += points;
                    }
                    if (core.Kind == ItemKind.Avatar && set(core.ItemId) is { } avatarSet)
                        setPieces[avatarSet] = setPieces.GetValueOrDefault(avatarSet) + 1;
                }
                if (core.Kind == ItemKind.Equipment)
                {
                    equipmentBp += (t.Rarity is >= 0 and < 7 ? RarityBp[t.Rarity] : 0) + UpgradeBp * core.Upgrade;
                    switch (reworked ? core.AmplifyType : core.AmplifyType & 0x0f)
                    {
                        case 3 when core.AmplifyValue > 0: strength += core.AmplifyValue; break;
                        case 4 when core.AmplifyValue > 0: intelligence += core.AmplifyValue; break;
                    }
                    if (set(core.ItemId) is { } s)
                        setPieces[s] = setPieces.GetValueOrDefault(s) + 1;
                }
                Apply(effects(core.ItemId), upgrade: core.Upgrade);
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            {
                partial = true;
                notes.Add(source + "/unavailable");
                if (reworked) continue;
            }
            bool epicBead = EpicBeadCombatSources.ByCard.TryGetValue(core.EnchantCardId, out var bead);
            ImmutableArray<CombatEffectRow> cardEffects = [];
            if (core.EnchantCardId > 0)
            {
                try
                {
                    cardEffects = enchant(core.EnchantCardId, core.EnchantUpgrade);
                    if (!epicBead || reworked) Apply(cardEffects, upgrade: core.Upgrade);
                }
                catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
                { partial = true; notes.Add(source + "/enchant_unavailable"); }
            }
            if (!epicBead || core.Kind != ItemKind.Equipment || item.Position.Index != bead.Slot) continue;
            try
            {
                var equipmentEffects = effects(bead.EquipmentId);
                if (reworked)
                {
                    var keys = cardEffects.Where(row => row.AppliesToStaticScore(core.Upgrade)).Select(EffectKey).ToHashSet();
                    Apply(equipmentEffects.Where(row => !keys.Contains(EffectKey(row))), epicBead: true, upgrade: core.Upgrade);
                }
                else
                {
                    var keys = equipmentEffects.Select(EffectKey).ToHashSet();
                    Apply(equipmentEffects.Concat(cardEffects.Where(row => !keys.Contains(EffectKey(row)))), epicBead: true, upgrade: core.Upgrade);
                }
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            { partial = true; notes.Add(source + "/epic_bead_unavailable"); }
            if (bead.SetId != 0)
            {
                if (!beadSetSlots.TryGetValue(bead.SetId, out var slots)) beadSetSlots.Add(bead.SetId, slots = []);
                slots.Add(bead.Slot);
            }
        }
        foreach (var (id, count) in setPieces.OrderBy(p => p.Key))
        {
            try
            {
                foreach (var tier in setTiers(id).Where(t => t.Threshold <= count))
                {
                    equipmentBp += (double)SetPieceBp * tier.Threshold;
                    Apply(tier.Rows);
                }
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            { partial = true; notes.Add($"set:{id}/unavailable"); }
        }

        if (rework is not null)
        {
            foreach (var item in snapshot.Worn.Where(item => ItemSlotBoundService.IsEquippedRune(item.Position) && !item.IsExpired(observed)))
            {
                int socket = item.Position.Index - ItemSlotBoundService.EquippedRuneStart;
                short host = (short)(ItemSlotBoundService.TalismanEquipmentStart + socket / 3);
                if (!talismanSockets.TryGetValue(host, out var colors)) continue;
                try
                {
                    var rune = rework.Rune(item.Core.ItemId);
                    if (item.Core.Kind != ItemKind.Rune || item.Core.Count != 1 || rune is null ||
                        !rune.AllowsUse(snapshot.Level, snapshot.Job, snapshot.GrowType) || rune.SocketColor != colors[socket % 3])
                        throw new InvalidDataException("战力符文装配无效");
                    runePoints += 300 + 100 * rune.Grade;
                }
                catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
                { partial = true; notes.Add($"rune:{item.Position.Index}/unavailable"); }
            }
            try { Apply(rework.CollectBoxEffects()); }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            { partial = true; notes.Add("collect_box/unavailable"); }
        }

        foreach (var (id, slots) in beadSetSlots.OrderBy(pair => pair.Key))
        {
            int required = EpicBeadCombatSources.RequiredPieces[id];
            int equipped = setPieces.GetValueOrDefault(id);
            if (slots.Count != required || equipped >= required) continue;
            try
            {
                foreach (var tier in setTiers(id).Where(t => t.Threshold > equipped && t.Threshold <= required))
                    Apply(tier.Rows, epicBead: !reworked);
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            { partial = true; notes.Add($"epic_bead_set:{id}/unavailable"); }
        }

        double main = Math.Max(strength * (1 + strengthRate / 100), intelligence * (1 + intelligenceRate / 100));
        double attack = Math.Max(Math.Max(physical * (1 + physicalRate / 100), magical * (1 + magicalRate / 100)),
            separate * (1 + separateRate / 100));
        double crit = Math.Clamp(3 + Math.Max(physicalCrit, magicalCrit), 0, 100);
        double highestElement = Elements.Max(e => element[e]);
        double bestElement = allElement + highestElement;
        double ElementFactor(double strengthValue) => 1.05 + 0.0045 * strengthValue;
        double WhiteFactor(string elem) => elem == "all" ? 1 : reworked
            ? Math.Max(0, 1 + (elem == "highest" ? bestElement : allElement + element.GetValueOrDefault(elem)) / 220)
            : ElementFactor(allElement + element.GetValueOrDefault(elem));
        foreach (var group in highestWhiteGroups)
            foreach (var row in group)
                if (element.GetValueOrDefault(row.Element) == highestElement) { whiteRows.Add(row); break; }
        foreach (var group in conditionalWhiteGroups)
            whiteRows.Add(group.MaxBy(row => row.Value * WhiteFactor(row.Element)));
        double white = 0, elementalWhite = 0;
        foreach (var (elem, value) in whiteRows)
            if (elem == "all") white += value;
            else
            {
                elementalWhite += value * WhiteFactor(elem);
            }
        white += elementalWhite;
        double yellow = yellowMax + yellowAdd;
        double critDamage = critMax + critAdd;
        double equipment = ((1 + (equipmentBp / 100d + allAttack) / 100d) * skillAttack - 1) * 100;

        double baseScore = (attack + 1) * (1 + main / 250d) * ElementFactor(bestElement) * (1 + 0.5 * crit / 100d) / BaseDivisor;
        double total = baseScore * (1 + white / 100) * (1 + yellow / 100) * (1 + critDamage / 100) * (1 + equipment / 100);
        int Clamp(double value) => double.IsNaN(value) ? 0 : (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, int.MaxValue);
        double equipmentDetail = equipmentBp + allAttack * 100;
        CombatPowerRework? revised = null;
        if (reworked)
        {
            double str = Math.Max(0, strength * (1 + strengthRate / 100));
            double intel = Math.Max(0, intelligence * (1 + intelligenceRate / 100));
            double physicalAttack = physical * (1 + physicalRate / 100) * (1 + str / 250);
            double magicalAttack = magical * (1 + magicalRate / 100) * (1 + intel / 250);
            double independent = separate * (1 + separateRate / 100);
            double physicalCritical = Math.Clamp(3 + physicalCrit, 0, 100);
            double magicalCritical = Math.Clamp(3 + magicalCrit, 0, 100);
            double expected = ExpectedAttack(snapshot.Job, snapshot.GrowType, physicalAttack, magicalAttack, independent,
                str, intel, physicalCritical, magicalCritical);
            baseScore = Math.Max(0, expected) * Math.Max(0, 1 + bestElement / 300) * 0.15386;
            total = (baseScore + equipmentPoints) * (1 + white / 100) * (1 + yellow / 100) * (1 + critDamage / 100) *
                Math.Max(0, 1 + allAttack / 100) * Math.Max(0, skillAttack) + talismanPoints + runePoints;
            equipmentDetail = baseScore > 0 ? equipmentPoints / baseScore * 10000 : 0;
            equipment = equipmentDetail / 100;
            revised = new(equipmentPoints, talismanPoints, runePoints, Clamp(allAttack * 100), Clamp(elementalWhite * 100),
                Clamp(physicalAttack), Clamp(magicalAttack), Clamp(independent), Clamp(str), Clamp(intel), Clamp(bestElement),
                Clamp(physicalCritical * 100), Clamp(magicalCritical * 100), avatarPoints, Clamp(physicalRate * 100),
                Clamp(magicalRate * 100), Clamp(separateRate * 100), Clamp(strengthRate * 100), Clamp(intelligenceRate * 100));
        }
        int totalValue = Clamp(total);
        return new(snapshot.Equipment.CharacterId, snapshot.Equipment.CharacterRevision, observed, partial, totalValue,
            Clamp(baseScore), Clamp(white * 100), Clamp(yellow * 100), Clamp(critDamage * 100), Clamp(equipment * 100),
            GradeOf(totalValue, reworked), Clamp(main), Clamp(attack), Clamp(crit), Clamp(bestElement), notes.ToImmutable())
        {
            Breakdown = new(Clamp(yellowMax * 100), Clamp(yellowAdd * 100), Clamp(critMax * 100),
                Clamp(critAdd * 100), Clamp(equipmentDetail), Clamp((skillAttack - 1) * 10000)),
            Rework = revised
        };

        static (string Stat, string Mode, string Element, double Value) EffectKey(CombatEffectRow row) =>
            (row.Stat, row.Mode, row.Element, row.Value);
    }

    static int EquipmentPoints(ItemTemplate item) =>
        Math.Clamp((int)item.MinimumLevel, 0, 200) * 20 + Math.Clamp(item.Grade, 0, 200) * 5 + Math.Clamp(item.Rarity, 0, 10) * 100;

    static bool MatchesWornSlot(ItemTemplate item, ItemKind kind, short slot) =>
        item.Kind == kind && item.Id is not (>= 497900001 and <= 497900054) && kind switch
        {
            ItemKind.Avatar => slot is >= 0 and <= 11 && (slot == item.EquipmentSlot || slot == 11 && item.EquipmentSlot == 9),
            ItemKind.Equipment => (EquipmentInvestmentScore.Slots.Contains(slot) || slot is 13 or 24 or 30) &&
                (slot == item.EquipmentSlot || slot == 24 && item.EquipmentSlot == 12),
            ItemKind.Creature => slot == 26 && item.EquipmentSlot == 26,
            ItemKind.CreatureEquipment => slot is >= 27 and <= 29 && slot == item.EquipmentSlot,
            ItemKind.GuildMedal => slot == 32 && item.EquipmentSlot == 32,
            ItemKind.Talisman => slot is ItemSlotBoundService.TalismanEquipmentStart or ItemSlotBoundService.TalismanEquipmentEnd &&
                item.EquipmentSlot == ItemSlotBoundService.TalismanEquipmentStart,
            _ => false
        };

    static double ExpectedAttack(byte job, byte grow, double physical, double magical, double independent,
        double strength, double intelligence, double physicalCrit, double magicalCrit)
    {
        int profession = grow & 0xf;
        double Physical(double attack) => attack * (1 + physicalCrit / 200);
        double Magical(double attack) => attack * (1 + magicalCrit / 200);
        return (job, profession) switch
        {
            (0, 3) or (1, 4) or (12, 4) => Physical(independent * (1 + strength / 250)),
            (12, 2) or (3, 4) or (5, 4) or (8, 5) or (4 or 14, 1) or (10, _) =>
                Magical(independent * (1 + intelligence / 250)),
            _ => Math.Max(Physical(physical), Magical(magical))
        };
    }
}
