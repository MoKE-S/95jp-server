using System.Data.Common;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class StackableActionHandler
{
    async Task<CommandResult> UseLostLandCapsuleAsync(GameConnectionContext context, StackableActionUseRequest request)
    {
        var session = context.Session;
        var before = context.Owner.Execute(() => (session.Selected, session.SelectionEpoch, session.Phase));
        (InventoryResult Inventory, FormalDungeonReceipt? Move) result = (InventoryResult.Reject(19), null);
        var source = new InventorySlot(InventoryListType.Main, unchecked((short)request.Slot));
        if (request.List == (byte)InventoryListType.Main && request.Slot <= short.MaxValue &&
            request.Reserved == 0 && request.FirstArgument <= byte.MaxValue && request.SecondArgument <= byte.MaxValue &&
            !context.BlocksTownActions && inventoryProjection is not null)
        {
            try { result = session.UseLostLandCapsule(source, new((int)request.FirstArgument, (int)request.SecondArgument), items); }
            catch (Exception error) when (error is DbException or InvalidDataException or KeyNotFoundException)
            {
                log.Write("lost_land_capsule_commit_failed", new { Connection = context.Id, request.Slot, Error = error.GetType().Name });
            }
        }
        bool Current() => result.Move is { } moved ? session.CanPublishFormalDungeon(moved) :
            context.Owner.Execute(() => ReferenceEquals(session.Selected, before.Selected) &&
                session.SelectionEpoch == before.SelectionEpoch && session.Phase == before.Phase);
        await context.Reply(CmdPacketType.USE_STACKABLE_ACTION, result.Inventory.Accepted
            ? StackableActionPackets.Used(request) : StackableActionPackets.Rejected(request, 0),
            result.Inventory.Accepted ? "lost_land_capsule_used" : "lost_land_capsule_rejected", Current);
        if (result.Move is { } scene)
        {
            await inventoryProjection!.RefreshAsync(context, result.Inventory, new HashSet<InventorySlot> { source }, refreshEquipment: false);
            await MonsterAiProjection.SendAsync(context, scene, "formal_monster_ai", Current);
            await context.Notify(NotiPacketType.START_MAP, DungeonPackets.StartMap(scene.Entry, scene.Monsters, scene.MapSeed,
                scene.Snapshot.MapOperation, scene.Snapshot.MapPayload, scene.PassiveItems), "formal_lost_land_capsule_map", Current);
        }
        return CommandResult.Handled;
    }
}
