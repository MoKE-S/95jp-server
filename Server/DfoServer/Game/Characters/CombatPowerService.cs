using System.Collections.Immutable;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Characters;

// 共享只读目录；按冻结快照计算官方风格战斗力，不持有角色、不访问网络/数据库。
internal sealed class CombatPowerService(ItemCatalog items, CharacterInvestmentMetadataCatalog metadata,
    CharacterStatComputer? stats, CharacterCatalog characters, CollectBoxCatalog boxes, EpicCollectionCatalog? epic)
{
    public CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot) => Calculate(snapshot, false);
    public CombatPowerResult CalculateReworked(CharacterInvestmentSnapshot snapshot) => Calculate(snapshot, true);

    CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot, bool reworked)
    {
        CharacterStats? level = null;
        try { level = stats?.ComputeLevelBaseStats(snapshot.Job, snapshot.GrowType, snapshot.Level); }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or ArgumentOutOfRangeException or OverflowException)
        { level = null; }
        string profession;
        try { profession = characters.Get(snapshot.Job).GrowthOptions.DisplayName(snapshot.GrowType); }
        catch (InvalidDataException) { profession = ""; }
        var sources = reworked ? new CombatPowerSources(items.Talisman, items.Rune, () => ReadCollectBox(snapshot)) : null;
        return CombatPowerScore.Calculate(snapshot, level, items.Get, metadata.ReadCombatEffects,
            metadata.ReadCombatEnchant, metadata.ReadCombatSetId, metadata.ReadCombatSetTiers, sources) with { Profession = profession };
    }

    ImmutableArray<CombatEffectRow> ReadCollectBox(CharacterInvestmentSnapshot snapshot)
    {
        var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
        if (epic?.NativeBox is { } native)
        {
            var counts = snapshot.EpicCollection.GroupBy(epic.Level).ToDictionary(group => group.Key, group => group.Count());
            foreach (var slot in native.Slots)
            {
                int bit = slot.Metadata - 101;
                if ((counts.GetValueOrDefault(85 + 5 * (bit / 8)) & (1 << (bit % 8))) != 0)
                    rows.AddRange(metadata.ReadCombatCollectBox(slot.Metadata));
            }
        }
        else if (epic is not null)
        {
            foreach (var slot in boxes.Entries.SelectMany(box => box.Slots))
                if (slot.ItemId > 0 && snapshot.EpicCollection.Contains(slot.ItemId))
                    rows.AddRange(metadata.ReadCombatCollectBox(slot.Metadata));
        }
        else
        {
            byte selected = snapshot.CollectBox.SelectedBox == 0 ? boxes.Entries[0].Index : snapshot.CollectBox.SelectedBox;
            var box = boxes.Get(selected);
            if (box.ResolveExpiration(snapshot.CollectBox.Expiration(selected)) <= snapshot.Equipment.ObservedAt)
                return [];
            foreach (var item in snapshot.CollectBox.Items)
                if (item.Box == selected && box.TrySlot(item.ItemId, out var slot))
                    rows.AddRange(metadata.ReadCombatCollectBox(slot.Metadata));
        }
        return rows.ToImmutable();
    }
}
