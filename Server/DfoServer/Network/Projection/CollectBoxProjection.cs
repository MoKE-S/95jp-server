using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.CollectBox;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class CollectBoxProjection(CollectBoxCatalog boxes, TimeProvider? clock = null, bool epicDisplay = false)
{
    readonly TimeProvider timer = clock ?? TimeProvider.System;
    public bool HasEpicDisplayBoxes => epicDisplay;

    public async Task InitializeAsync(GameConnectionContext context)
    {
        if (HasEpicDisplayBoxes)
        {
            await RefreshEpicAsync(context, initializing: true);
            return;
        }
        var character = context.Session.Selected ?? throw new InvalidOperationException("宝珠收集箱初始化缺少角色");
        byte selected = Selected(character);
        long now = timer.GetUtcNow().ToUnixTimeSeconds();
        foreach (var box in boxes.Entries)
            await context.Notify(NotiPacketType.COLLECT_BOX,
                CollectBoxPackets.State(box, character.CollectBox, selected, now), "collectbox_initialize");
    }

    public async Task RefreshEpicAsync(GameConnectionContext context, bool initializing = false)
    {
        if (!HasEpicDisplayBoxes || !initializing && !context.Session.Ready || context.Session.Selected is not { } character) return;
        long epoch = context.Session.SelectionEpoch;
        var owned = character.Inventory.EpicCollection;
        if (!initializing && context.EpicCollectionDisplay == (epoch, owned.Count)) return;
        long now = timer.GetUtcNow().ToUnixTimeSeconds();
        bool SameSelection() => context.Owner.IsCurrent && context.Session.SelectionEpoch == epoch &&
            context.Session.Selected?.Id == character.Id;
        bool CanPublish() => SameSelection() && context.Session.Selected!.Inventory.EpicCollection.SetEquals(owned);
        foreach (var box in boxes.Entries.Reverse())
            await context.Notify(NotiPacketType.COLLECT_BOX, Display(box, owned, initializing ? (byte)3 : (byte)0, now),
                "epic_collection_box", CanPublish);
        if (CanPublish()) context.EpicCollectionDisplay = (epoch, owned.Count);
    }

    public async Task BrowseEpicAsync(GameConnectionContext context, byte selected)
    {
        long epoch = context.Session.SelectionEpoch;
        ushort characterId = context.Session.Selected?.Id ?? 0;
        if (!Current() || !boxes.TryGet(selected, out var entry))
        {
            await context.Reply(CmdPacketType.SELECT_COLLECTBOX, CollectBoxPackets.Mutation(CollectBoxResult.Reject(95)), "epic_collection_browse_rejected");
            return;
        }
        var owned = context.Session.Selected!.Inventory.EpicCollection;
        bool CanPublish() => Current() && context.Session.Selected!.Inventory.EpicCollection.SetEquals(owned);
        await context.Reply(CmdPacketType.SELECT_COLLECTBOX, [selected, selected], "epic_collection_browse", CanPublish);
        await context.Notify(NotiPacketType.COLLECT_BOX, Display(entry, owned, 0, timer.GetUtcNow().ToUnixTimeSeconds()),
            "epic_collection_browse_refresh", CanPublish);

        bool Current() => context.Owner.IsCurrent && context.Session.Ready && context.Session.Phase == SessionPhase.Town &&
            context.Session.SelectionEpoch == epoch && context.Session.Selected?.Id == characterId;
    }

    static byte[] Display(CollectBoxEntry box, ImmutableSortedSet<int> owned, byte selected, long now)
    {
        var items = box.Slots.Where(slot => owned.Contains(slot.ItemId))
            .Select(slot => new CollectedBoxItem(box.Index, slot.PhysicalSlot, slot.ItemId)).ToImmutableArray();
        return CollectBoxPackets.State(box, new(selected, items, []), selected, now);
    }

    public Task RefreshAsync(GameConnectionContext context, CollectBoxCommitReceipt receipt, byte box)
    {
        if (!boxes.TryGet(box, out var entry))
            throw new InvalidOperationException("提交结果引用未配置宝珠收集箱");
        byte selected = Selected(receipt.Character);
        return context.Notify(NotiPacketType.COLLECT_BOX,
            CollectBoxPackets.State(entry, receipt.Character.CollectBox, selected, timer.GetUtcNow().ToUnixTimeSeconds()),
            "collectbox_refresh", () => context.Session.CanPublishCollectBox(receipt));
    }

    byte Selected(Character character) => boxes.TryGet(character.CollectBox.SelectedBox, out _)
        ? character.CollectBox.SelectedBox : boxes.Entries[0].Index;
}
