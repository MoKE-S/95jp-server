using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    public DazzlementTowerNotice? CaptureDazzlementTower(bool onlyForSelection = false) => owner.Execute(() =>
    {
        if (Selected is not { } character) return null;
        if (onlyForSelection && (!towns.Areas.TryGetValue((character.Position.Town, character.Position.Area), out var area) ||
            area.DungeonWorldMap is not { } world || !towns.DungeonMaps.TryGetValue(world, out var map) ||
            !map.Options.Any(option => option.DungeonId == 7601))) return null;
        var period = DazzlementTowerAdmission.At(IncountNow());
        var (state, progress) = repository.LoadDazzlementTowerSnapshot(owner, character.Id);
        if (state.Week > period.Week || progress.Week > period.Week) return null;
        return new DazzlementTowerNotice(owner.Generation, SelectionEpoch, character,
            new(period, state.Week == period.Week ? state.Bindings : []), state.UsedToday(character.Id, period),
            progress.ForPeriod(period.Week));
    });

    public bool CanPublishDazzlementTower(DazzlementTowerNotice notice) => owner.Execute(() =>
        owner.Generation == notice.Generation && SelectionEpoch == notice.Epoch && ReferenceEquals(Selected, notice.Character) &&
        notice.Binding.Period == DazzlementTowerAdmission.At(IncountNow()));

    internal InventoryResult ClaimDazzlementRewards(DazzlementTowerCatalog catalog,
        IReadOnlyList<DazzlementRewardSelection> selections, ItemCatalog items, GoldLimitCatalog gold, EpicPieceCatalog pieces)
        => owner.Execute(() =>
        {
            if (!Ready || Phase is not (SessionPhase.Town or SessionPhase.MapSelect) || formalDungeon is not null ||
                Selected is not { } before) return InventoryResult.Reject(19);
            var now = IncountNow();
            var result = repository.ClaimDazzlementRewards(owner, before, DazzlementTowerAdmission.At(now),
                catalog, selections, items, gold, pieces, now);
            if (result.Error != 0) return InventoryResult.Reject(result.Error);
            Selected = result.Character;
            return new InventoryResult(true, 0, result.Inventory)
            {
                Receipt = new(result.Character, owner.Generation, SelectionEpoch)
                {
                    Phase = Phase, PreviousSkillSwitchInventory = before.SkillSwitchInventory
                }
            };
        });
}
