using DfoServer.GameWorld.Channels;

namespace DfoServer.Network.Builders;

internal static class ChannelFollowPackets
{
    internal static byte[] Failure(byte error) => [0, error];

    internal static byte[] Found(string name, ChannelIdentity channel)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write((byte)1);
        PacketEncoding.WriteString(writer, name);
        writer.Write(channel.ServerIndex);
        writer.Write(channel.Number); // ChannelIdentity两项本身均为byte，无截断转换。
        return stream.ToArray();
    }
}
