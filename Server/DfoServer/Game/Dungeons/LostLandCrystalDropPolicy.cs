using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

// 区域与概率沿95JP 2.2.7的服务端规则。掉落仍由当前实例在权威击杀时生成。
internal sealed class LostLandCrystalDropPolicy(Func<int, ItemTemplate> resolveItem)
{
    const int RainbowCrystal = 10092849;
    static readonly (string MapPrefix, int CrystalId)[] Regions =
    [
        ("map/forgotten_land/", 10092844),
        ("map/forgotten_land_hiden/", 10092844),
        ("map/lost_land/distraction_forest/", 10092845),
        ("map/lost_land/snowflower_mountain/", 10092846),
        ("map/lost_land/disappeared_town/", 10092847),
        ("map/forgotten_land_jungle/", 10092848),
        ("map/forgotten_land_jungle_h/", 10092848),
        ("map/lost_land/lasttemple/", RainbowCrystal)
    ];

    internal enum MonsterTier { Normal, Named, Boss }

    public static (int CrystalId, MonsterTier Tier) RewardFor(DungeonEntryPlan entry, DungeonPlannedMonster monster)
    {
        if (entry.LostLand is null || entry.IsPractice || entry.IsQuestReplay || entry.DisableItemDrops ||
            monster.SourceMap is not { } map || monster.Source is not { } source ||
            !PandemoniumRegionalDropPolicy.CanReward(monster) || monster.ObjectKey == entry.CharacterId)
            return default;

        string path = map.Path.Replace('\\', '/');
        foreach (var region in Regions)
        {
            if (!path.StartsWith(region.MapPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var tier = monster.IsBoss ? MonsterTier.Boss :
                monster.SpawnType is 1 or 2 || string.Equals(source.RankKind, "[named]", StringComparison.OrdinalIgnoreCase)
                    ? MonsterTier.Named : MonsterTier.Normal;
            return (region.CrystalId, tier);
        }
        return default;
    }

    public DungeonDropGenerationPlan Extend(DungeonDropGenerationPlan plan, int crystalId, MonsterTier tier)
    {
        var (rate, minimum, maximum) = tier switch
        {
            MonsterTier.Boss => (1000, 5, 8),
            MonsterTier.Named => (650, 2, 4),
            _ => (350, 1, 2)
        };
        var trials = plan.Trials.Add(Trial(crystalId, rate, minimum, maximum));
        if (tier == MonsterTier.Boss && crystalId != RainbowCrystal)
            trials = trials.Add(Trial(RainbowCrystal, 300, 1, 2));
        return new(plan.ResourceSource + ";lost-land-crystal-local-v1", trials, plan.ReferenceQuality, plan.Amplification, plan.Sarpoza)
        {
            OrdinaryLukeDailySource = plan.OrdinaryLukeDailySource
        };
    }

    DungeonDropTrial Trial(int itemId, int rate, int minimum, int maximum)
    {
        var template = resolveItem(itemId);
        if (template.Id != itemId || template.Kind != ItemKind.Material ||
            template.StackLimit < 1 || !template.Expiration.SupportsCreation)
            throw new InvalidDataException("遗忘之地转移晶石模板必须是可创建的材料");
        return new(rate, new DungeonItemDropPool([new DungeonWeightedDropItem(template, 1)]), minimum, maximum,
            ProbabilityDenominator: 1000, Category: DungeonDropCategory.Materials);
    }
}
