using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Skills;

internal sealed record DungeonSkillSwitchInput(ushort CharacterId, Guid InstanceId, ushort SkillId, byte Job,
    byte GrowType, byte Level, byte ActiveSkillContext, byte EquipmentSlotFlags, long ExpertContractExpiresAt,
    long EnteredAt, ImmutableArray<CharacterSkill> LearnedSkills, ImmutableArray<InventoryItem> WornEquipment,
    ImmutableArray<LocatedSkillSwitchItem> RegisteredEquipment, ImmutableArray<InventoryItem> QuickSlotEquipment,
    ImmutableArray<InventoryItem> EquippedRunes)
{
    public static DungeonSkillSwitchInput? Capture(Character character, Guid instanceId, long enteredAt)
    {
        var state = character.SkillSwitchInventory;
        if (state.SkillId == 0) return null;
        var worn = character.Inventory.Items.Where(item => item.Position.List == InventoryListType.Equipment &&
                item.Position.Index is >= 0 and <= 35 and not 30 && !item.IsExpired(enteredAt))
            .OrderBy(item => item.Position.Index).ToImmutableArray();
        var registered = state.Locate(character.Inventory).Where(entry => !entry.Item.IsExpired(enteredAt) &&
            (CanRestore(entry) || entry.Item.Position.List == InventoryListType.Equipment &&
                (entry.Binding.EquipmentPart, entry.Slot) is (9, 11) or (12, 24) or (26, 33))).ToImmutableArray();
        var learning = character.Learning;
        var learned = learning.Initialized
            ? learning.Trees.Single(tree => tree.Context == learning.ActiveContext).Skills
                .Select(skill => new CharacterSkill(skill.Id, skill.Level)).ToImmutableArray()
            : character.Skills.ToImmutableArray();
        var quick = character.Inventory.Items.Where(item => item.Core.Kind == ItemKind.Equipment &&
                QuickSlotEquipmentRules.IsQuickSlot(item.Position) && !item.IsExpired(enteredAt))
            .OrderBy(item => item.Position.Index).ToImmutableArray();
        var runes = character.Inventory.Items.Where(item => ItemSlotBoundService.IsEquippedRune(item.Position) &&
                !item.IsExpired(enteredAt) && worn.Any(parent => parent.Core.Kind == ItemKind.Talisman &&
                    parent.Position.Index == 34 + (item.Position.Index - 210) / 3))
            .OrderBy(item => item.Position.Index).ToImmutableArray();
        return new(character.Id, instanceId, state.SkillId, character.Job, character.GrowType, character.Level,
            learning.ActiveContext, character.EquipmentSlotFlags, learning.ExpertContractExpiresAt, enteredAt,
            learned, worn, registered, quick, runes);
    }

    static bool CanRestore(LocatedSkillSwitchItem entry) => entry.ListType switch
    {
        0 => true,
        1 => entry.Binding.EquipmentPart <= 11 && entry.Item.Avatar is not null,
        3 => entry.Slot == entry.Binding.EquipmentPart && (entry.Binding.EquipmentPart > 11 || entry.Item.Avatar is not null),
        7 => entry.Binding.EquipmentPart is >= 26 and <= 29,
        38 => entry.Binding.EquipmentPart == 32,
        _ => false
    };
}
