using System.Buffers.Binary;
using System.Text;
using DfoServer.Game.Characters;

namespace DfoServer.Network.Parsers;

internal readonly record struct ChannelFollowRequest(byte Server, string Name);

internal static class ChannelFollowRequests
{
    internal static bool TryRead(ReadOnlySpan<byte> body, out ChannelFollowRequest request)
    {
        request = default;
        if (body.Length < 6) return false;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(body[1..]);
        if (length is < 1 or > 255 || body.Length != 5 + length) return false;
        try
        {
            request = new(body[0], CharacterName.Encoding.GetString(body[5..]));
            return true;
        }
        catch (DecoderFallbackException) { return false; }
    }
}
