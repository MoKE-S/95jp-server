using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Infrastructure;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers.Inventory;

internal sealed class ItemChangeHandler(InventoryItemChangeService service, InventoryProjection inventory, ServerLog log) : IGameCommandModule
{
    sealed class Attempt
    {
        public Character? Character;
        public InventoryResult? Plan;
        public InventoryResult? Result;
        public InventorySlot Product;
    }

    readonly ConditionalWeakTable<Packet, Attempt> attempts = new();

    public void Register(GameCommandRegistry commands) =>
        commands.Register(CmdPacketType.TRANSFORMATION_ITEM, ChangeAsync, nameof(ItemChangeHandler));

    async Task<CommandResult> ChangeAsync(GameConnectionContext context, Packet packet)
    {
        var session = context.Session;
        var capture = context.Owner.Execute(() => (session.SelectionEpoch, session.Phase));
        if (!TryRead(packet.Body, out var request))
        {
            await ReplyRejected(InventoryItemChangeService.Rejection);
            return CommandResult.Handled;
        }

        var attempt = attempts.GetOrCreateValue(packet);
        attempt.Result ??= context.BlocksTownActions
            ? InventoryItemChangeService.Reject("blocked_town_action")
            : session.PlanAndCommitInventory(Plan, InventoryItemChangeService.Rejection, usedItem: request.Source, useTarget: request.Target);
        var result = attempt.Result;
        if (result.Accepted)
        {
            var receipt = result.Receipt ?? throw new InvalidOperationException("道具转换缺少库存回执");
            var output = receipt.Index.Find(attempt.Product) ?? throw new InvalidOperationException("道具转换产物未落位");
            var body = new byte[] { 1, (byte)output.Position.List, 0, 0 };
            BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(2), output.Position.Index);
            await inventory.RefreshAsync(context, result);
            await context.Reply(CmdPacketType.TRANSFORMATION_ITEM, body, "item_change_committed", () => session.CanPublishInventory(receipt));
        }
        else await ReplyRejected(result.Error);

        log.Write("item_change", new { Connection = context.Id, request.TargetItemId, result.Accepted, result.Error, result.RejectReason });
        attempts.Remove(packet);
        return CommandResult.Handled;

        InventoryResult Plan(Character character)
        {
            if (attempt.Plan is null)
            {
                attempt.Character = character;
                attempt.Plan = service.Plan(character, request, out attempt.Product);
            }
            return ReferenceEquals(attempt.Character, character) ? attempt.Plan :
                InventoryItemChangeService.Reject("inventory_changed");
        }

        Task ReplyRejected(ushort error)
        {
            var body = new byte[3];
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), error);
            return context.Reply(CmdPacketType.TRANSFORMATION_ITEM, body, "item_change_rejected",
                () => session.SelectionEpoch == capture.SelectionEpoch && session.Phase == capture.Phase);
        }
    }

    static bool TryRead(ReadOnlySpan<byte> body, out ItemChangeRequest request)
    {
        request = default;
        if (body.Length != 9) return false;
        var list = (InventoryListType)body[0];
        short target = BinaryPrimitives.ReadInt16LittleEndian(body[1..]);
        int id = BinaryPrimitives.ReadInt32LittleEndian(body[3..]);
        short source = BinaryPrimitives.ReadInt16LittleEndian(body[7..]);
        if (!ItemChangeRequest.SupportsList(list) || target < 0 || id <= 0 || source < 0) return false;
        request = new(new(InventoryListType.Main, source), new(list, target), id);
        return true;
    }
}
