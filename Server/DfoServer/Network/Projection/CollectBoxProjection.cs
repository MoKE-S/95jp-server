using System.Collections.Immutable;
using System.Buffers.Binary;
using System.Text;
using DfoServer.Game.Characters;
using DfoServer.Game.CollectBox;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class CollectBoxProjection(CollectBoxCatalog boxes, TimeProvider? clock = null, EpicCollectionCatalog? epic = null)
{
    readonly TimeProvider timer = clock ?? TimeProvider.System;
    public bool HasEpicDisplayBoxes => epic is { NativeBox: null };
    public byte NativeBoxIndex => epic?.NativeBox?.Index ?? 0;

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
        {
            if (box.Index == NativeBoxIndex) continue;
            await context.Notify(NotiPacketType.COLLECT_BOX,
                CollectBoxPackets.State(box, character.CollectBox, selected, now), "collectbox_initialize");
        }
        if (NativeBoxIndex != 0) await RefreshEpicAsync(context, initializing: true);
    }

    public async Task RefreshEpicAsync(GameConnectionContext context, bool initializing = false)
    {
        if (epic is null || !initializing && !context.Session.Ready || context.Session.Selected is not { } character) return;
        long epoch = context.Session.SelectionEpoch;
        var owned = character.Inventory.EpicCollection;
        long now = timer.GetUtcNow().ToUnixTimeSeconds();
        bool SameSelection() => context.Owner.IsCurrent && context.Session.SelectionEpoch == epoch &&
            context.Session.Selected?.Id == character.Id;
        bool CanPublish() => SameSelection() && context.Session.Selected!.Inventory.EpicCollection.SetEquals(owned);
        if (initializing || context.EpicCollectionDisplay != (epoch, owned.Count))
        {
            if (epic.NativeBox is { } native)
                await context.Notify(NotiPacketType.COLLECT_BOX, NativeState(epic, native, owned, now),
                    "epic_collection_native_effects", CanPublish);
            else
                foreach (var box in boxes.Entries.Reverse())
                    await context.Notify(NotiPacketType.COLLECT_BOX, Display(box, owned, initializing ? (byte)3 : (byte)0, now),
                        "epic_collection_box", CanPublish);
            if (CanPublish()) context.EpicCollectionDisplay = (epoch, owned.Count);
        }
        if (epic.NativeBox is null || context.EpicCollectionSubscription is not { } subscription || subscription.Epoch != epoch)
            return;
        if (context.EpicCollectionGalleryDisplay is { } sent && sent.Epoch == epoch &&
            sent.Nonce == subscription.Nonce && sent.Owned.SetEquals(owned)) return;
        bool CurrentGallery() => CanPublish() && context.EpicCollectionSubscription == subscription;
        int parts = (epic.EntryIds.Count + 89) / 90;
        for (int part = 0; part < parts && CurrentGallery(); part++)
        {
            byte[] entries = new byte[Math.Min(90, epic.EntryIds.Count - part * 90) * 4];
            for (int row = 0; row < entries.Length / 4; row++)
            {
                int itemId = epic.EntryIds[part * 90 + row];
                uint value = (uint)itemId | (owned.Contains(itemId) ? 0x80000000u : 0u);
                BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(row * 4), value);
            }
            string payload = FormattableString.Invariant($"{subscription.Nonce}|{character.Id}|{epoch}|{owned.Count}|{part}|{parts}|{Convert.ToBase64String(entries)}");
            byte[] body = ServerNoticePackets.Build("EPIC_BOX/1", payload, out bool truncated);
            if (truncated) throw new InvalidDataException("史诗收录目录消息超限");
            await context.Notify(NotiPacketType.AAS_TIPS, body, "epic_collection_gallery", CurrentGallery);
        }
        if (CurrentGallery()) context.EpicCollectionGalleryDisplay = (epoch, subscription.Nonce, owned);
    }

    internal Task SubscribeAsync(GameConnectionContext context, ReadOnlySpan<byte> body)
    {
        if (NativeBoxIndex == 0 || body.Length is < 45 or > 49 || !context.Session.Ready ||
            context.Session.Selected is not { } character ||
            Encoding.ASCII.GetString(body).Split(' ') is not ["EPIC_BOX/1", var nonce, var id] ||
            !HelperRequests.Identity(nonce, id, out ushort requested) || requested != character.Id)
            return Task.CompletedTask;
        long epoch = context.Session.SelectionEpoch;
        long now = timer.GetTimestamp();
        if (context.EpicCollectionSubscription is { } previous && previous.Epoch == epoch &&
            timer.GetElapsedTime(previous.RequestedAt, now) < TimeSpan.FromMilliseconds(250))
            return Task.CompletedTask;
        context.EpicCollectionSubscription = (epoch, nonce, now);
        return RefreshEpicAsync(context);
    }

    static byte[] NativeState(EpicCollectionCatalog catalog, CollectBoxEntry box, ImmutableSortedSet<int> owned, long now)
    {
        Span<int> counts = stackalloc int[3];
        counts.Clear();
        foreach (int itemId in owned)
        {
            int level = catalog.Level(itemId);
            if (level != 0) counts[(level - 85) / 5]++;
        }
        var items = ImmutableArray.CreateBuilder<CollectedBoxItem>();
        foreach (var slot in box.Slots)
        {
            int bit = slot.Metadata - 101;
            if ((counts[bit / 8] & (1 << (bit % 8))) != 0)
                items.Add(new(box.Index, slot.PhysicalSlot, slot.ItemId));
        }
        return CollectBoxPackets.State(box, new(box.Index, items.ToImmutable(), []), box.Index, now);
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
