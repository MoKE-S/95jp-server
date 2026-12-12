using System.Collections.Immutable;
using DfoServer.Game.Guild;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Characters;

// 仅补查看者拿不到的来源；穿戴表和技能树仍由客户端派生。
internal sealed class PublicProfileStatBonus(VariousBuffCatalog buffs, ItemCatalog items,
    Func<int, ImmutableArray<CombatEffectRow>> effects)
{
    internal CharacterStats Apply(CharacterStats basis, Character target, ImmutableArray<GuildBenefit> guild, uint pcRoom, long now)
    {
        double strength = 0, vitality = 0, intelligence = 0, spirit = 0;
        void Add(string stat, double value)
        {
            switch (stat)
            {
                case "physical_attack" or "physical attack": strength += value; break;
                case "physical_defence" or "physical_defense" or "physical defense": vitality += value; break;
                case "magical_attack" or "magical attack": intelligence += value; break;
                case "magical_defence" or "magical_defense" or "magical defense": spirit += value; break;
            }
        }
        foreach (uint id in guild.Where(b => b.Active(now)).Select(b => b.Value).Append(pcRoom).Distinct())
        {
            if (id is 0 or > int.MaxValue || !buffs.Definitions.TryGetValue((int)id, out var buff)) continue;
            foreach (var row in buff.Effects)
                if (!row.Parameters.IsDefaultOrEmpty && row.Parameters[0] > 0) Add(row.Name, row.Parameters[0]);
        }
        if (target.Level >= 5)
        {
            var slot = target.Inventory.Items.Where(i => QuickSlotEquipmentRules.IsQuickSlot(i.Position) && i.Core.Kind == ItemKind.Equipment)
                .OrderBy(i => i.Position.Index).FirstOrDefault(i => items.TryGet(i.Core.ItemId, out var template) &&
                    template.Kind == ItemKind.Equipment && QuickSlotEquipmentRules.IsActive(i, template, now));
            if (slot is not null)
                foreach (var row in effects(slot.Core.ItemId))
                    if (row.Mode == "+" && row.AppliesToStandingScore(slot.Core.Upgrade) && double.IsFinite(row.Value))
                        Add(row.Stat, Math.Round(row.Value, MidpointRounding.AwayFromZero));
        }
        static short Fixed(short value, double delta) => (short)Math.Clamp(value + 10 * delta, short.MinValue, short.MaxValue);
        return basis with
        {
            PhysicalAttack = Fixed(basis.PhysicalAttack, strength), PhysicalDefense = Fixed(basis.PhysicalDefense, vitality),
            MagicalAttack = Fixed(basis.MagicalAttack, intelligence), MagicalDefense = Fixed(basis.MagicalDefense, spirit)
        };
    }
}
