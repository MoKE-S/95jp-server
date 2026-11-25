using System.Buffers.Binary;
using DfoServer.Game.Skills;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class DungeonHandler
{
    static async Task<CommandResult> ReadSkillSwitchEntryAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 14 || !request.Body.AsSpan(0, 4).SequenceEqual("DSW1"u8)) return CommandResult.Handled;
        ushort characterId = BinaryPrimitives.ReadUInt16LittleEndian(request.Body.AsSpan(4));
        ulong nonce = BinaryPrimitives.ReadUInt64LittleEndian(request.Body.AsSpan(6));
        if (nonce == 0) return CommandResult.Handled;
        var inputs = context.Session.ReadDungeonSkillSwitchInputs(characterId);
        if (inputs.Primary is { } primary) await Publish(primary, false);
        if (inputs.Standby is { } standby) await Publish(standby, true);
        return CommandResult.Handled;

        Task Publish(DungeonSkillSwitchInput input, bool standby) => context.Sender.Send(0, 32757,
            SkillSwitchInventoryPackets.DungeonEntry(input, nonce), "dungeon_skill_switch_entry", () =>
            {
                var current = context.Session.ReadDungeonSkillSwitchInputs(characterId);
                return ReferenceEquals(standby ? current.Standby : current.Primary, input);
            });
    }
}
