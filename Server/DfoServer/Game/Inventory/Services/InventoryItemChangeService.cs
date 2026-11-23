using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Inventory.Services;

internal sealed class InventoryItemChangeService(ItemCatalog items, GoldLimitCatalog gold, EpicPieceCatalog pieces,
    TimeProvider? time = null, Func<long, long>? draw = null)
{
    internal const ushort Rejection = 19;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Func<long, long> roll = draw ?? Random.Shared.NextInt64;

    internal InventoryResult Plan(Character character, ItemChangeRequest request, out InventorySlot product)
    {
        product = default;
        var before = character.Inventory;
        var now = clock.GetUtcNow();
        long seconds = now.ToUnixTimeSeconds();
        if (request.Source.List != InventoryListType.Main || !ItemChangeRequest.SupportsList(request.Target.List) ||
            request.Source == request.Target) return Reject("invalid_slots");
        if (before.Find(request.Source) is not { Core.Kind: ItemKind.Consumable } source || !CanConsume(source))
            return Reject("invalid_source");
        if (before.Find(request.Target) is not { } target || target.Core.ItemId != request.TargetItemId || !CanConsume(target))
            return Reject("invalid_target");

        try
        {
            if (items.ItemChange(source.Core.ItemId) is not { } definition ||
                items.ActionConsumable(source.Core.ItemId) is not { Label: ItemChangeDefinition.Label } activation)
                return Reject("invalid_conversion_tool");
            if (definition.Resolve(target.Core.ItemId) is not { } pool ||
                !items.TryGet(target.Core.ItemId, out var targetTemplate) ||
                !InventoryKindCompatibility.AcceptsKind(target.Core.Kind, targetTemplate))
                return Reject("target_not_in_group");
            if (pool.Items.Any(id => !items.TryGet(id, out var template) || !CanGrant(template, target.Core.DisjointForbidden)))
                return Reject("invalid_conversion_output");
            if (InventoryActionConsumableService.Plan(character, request.Source, activation, "[village]", clock, now).Plan is not { } spent ||
                InventoryDeleteService.Plan(spent.After, request.Target, target.Core.ItemId, 1).Plan is not { } consumed)
                return Reject("source_or_target_consume_rejected");

            var selected = items.Get(pool.Select(roll(pool.TotalWeight)));
            var core = InventoryRewardGrantService.Create(selected, 1, now, 0, 0);
            long expiry = target.ExpireTime > 0 && (core.ExpireTime == 0 || target.ExpireTime < core.ExpireTime)
                ? target.ExpireTime : core.ExpireTime;
            var reward = InventoryRewardGrantService.CreateItem(selected, new(ItemSlotBoundService.List(selected.Kind), 0),
                core with
                {
                    ExpireTime = checked((int)expiry), TradeRestriction = target.Core.TradeRestriction,
                    DisjointForbidden = target.Core.DisjointForbidden, DestructionSoulForbidden = target.Core.DestructionSoulForbidden
                });
            var grant = InventoryRewardGrantService.TryGrantItems(character with { Inventory = consumed.After }, [reward],
                items, gold, pieces, now);
            if (grant.Plan is not { ChangedSlots: [var position] } awarded)
                return Reject("product_not_placed", grant.Error == 0 ? Rejection : grant.Error);

            long? deadline = spent.CharacterPrecondition?.QualificationExpiresAt;
            if (expiry > 0) deadline = Math.Min(deadline ?? long.MaxValue, expiry);
            product = position;
            return new(true, 0, new(before, awarded.After, "item_change", new(character, deadline, clock, requirePosition: true))
            { UsedItems = spent.UsedItems });
        }
        catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or KeyNotFoundException)
        {
            return Reject("invalid_conversion_resource");
        }

        bool CanConsume(InventoryItem item) => item.Uid > 0 && item.Core.Count > 0 &&
            item.Core.EquipmentLockId == 0 && !item.Core.IsRental && !item.IsExpired(seconds) &&
            ItemSlotBoundService.Allows(before, item.Position, item.Core.Kind);
    }

    bool CanGrant(ItemTemplate template, bool disjointForbidden) =>
        ItemChangeRequest.SupportsList(ItemSlotBoundService.List(template.Kind)) && !template.AccountCommonItem &&
        template.AccountMaterial is null && !template.HasAcquisitionEffect && CurrencyWallet.RewardKind(template.Id) is null &&
        !pieces.ByPiece.ContainsKey(template.Id) && (!disjointForbidden || template.Kind == ItemKind.Equipment) &&
        InventoryRewardGrantService.GrantDefinitionError(template, new(template.Id, 1)) is null;

    internal static InventoryResult Reject(string reason, ushort error = Rejection) =>
        InventoryResult.Reject(error) with { RejectReason = reason };
}
