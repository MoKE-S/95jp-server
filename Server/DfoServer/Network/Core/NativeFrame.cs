using System.Buffers.Binary;
using System.IO.Compression;

namespace DfoServer.Network;

// Native 独立连接的外层；两个关联字段保持原始数值，不解释成角色或物件编号。
internal sealed record NativePacket(uint Association, uint Route, byte[] Body, int WireLength)
{
    public ushort Kind { get; init; } = 1;
    public bool CachedFragmentRecovered { get; init; }
}

internal static class NativeFrame
{
    const int HeaderLength = 13;
    const int MaximumBodyLength = ushort.MaxValue;
    static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(90);

    public static NativePacket Parse(ReadOnlySpan<byte> frame, uint? establishedSource = null)
    {
        if (frame.Length < HeaderLength || frame.Length > ushort.MaxValue ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame) > 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]) != frame.Length)
            throw new InvalidDataException("Invalid native frame bounds");
        if (establishedSource is { } source &&
            (BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]) != source || frame[12] > 1))
        {
            if (RecoverCachedFragment(frame, source) is { } recovered)
                return recovered;
            throw new InvalidDataException("Native association changed or invalid cached fragment");
        }
        if (frame[12] > 1)
            throw new InvalidDataException("Invalid native frame bounds");
        byte[] body;
        if (frame[12] == 0)
            body = frame[HeaderLength..].ToArray();
        else
        {
            var compressed = frame[HeaderLength..];
            if (compressed.Length < 6 || (compressed[0] & 15) != 8 || compressed[0] >> 4 > 7 ||
                ((compressed[0] << 8) | compressed[1]) % 31 != 0 || (compressed[1] & 32) != 0)
                throw new InvalidDataException("Invalid native zlib header");
            using var input = new MemoryStream(frame[HeaderLength..].ToArray(), false);
            using var decompressor = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] buffer = new byte[4096];
            int count;
            while ((count = decompressor.Read(buffer)) != 0)
            {
                if (output.Length + count > MaximumBodyLength)
                    throw new InvalidDataException("Native body exceeds bounds");
                output.Write(buffer, 0, count);
            }
            body = output.ToArray();
            uint a = 1, b = 0;
            foreach (byte value in body) { a = (a + value) % 65521; b = (b + a) % 65521; }
            if ((b << 16 | a) != BinaryPrimitives.ReadUInt32BigEndian(compressed[^4..]))
                throw new InvalidDataException("Invalid native zlib checksum");
        }
        uint association = BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
        uint route = BinaryPrimitives.ReadUInt32LittleEndian(frame[8..]);
        byte[]? appended = establishedSource == association ? RecoverAppendedFragment(body, association, route) : null;
        return new(association, route, appended ?? body, frame.Length)
        {
            Kind = BinaryPrimitives.ReadUInt16LittleEndian(frame),
            CachedFragmentRecovered = appended is not null
        };
    }

    static byte[]? RecoverAppendedFragment(byte[] body, uint source, uint route)
    {
        // 03DA0F60的缓存追加分支保留了旧13B头。只在已确认的记录边界核对同一source/route，
        // 且余下恰好一条完整分片时移除冗余头；不扫描正文、不删任何可靠记录或序列。
        int at = 0, records = 0;
        while (at < body.Length && records++ < 256)
        {
            var tail = body.AsSpan(at);
            if (tail.Length >= HeaderLength + 15 && BinaryPrimitives.ReadUInt16LittleEndian(tail) <= 1 &&
                BinaryPrimitives.ReadUInt32LittleEndian(tail[4..]) == source &&
                BinaryPrimitives.ReadUInt32LittleEndian(tail[8..]) == route && tail[12] == 0)
            {
                try
                {
                    int length = Parsers.NativeGameplayRecords.FragmentLength(tail[HeaderLength..]);
                    if (HeaderLength + length == tail.Length)
                    {
                        byte[] normalized = new byte[at + length];
                        body.AsSpan(0, at).CopyTo(normalized);
                        tail[HeaderLength..].CopyTo(normalized.AsSpan(at));
                        return normalized;
                    }
                }
                catch (InvalidDataException) { }
            }
            int next;
            if (tail.Length >= 8 && tail[0] == 0 && tail[1] <= 7)
                next = 8 + (tail[6] >> 3);
            else if (tail.Length >= 9 && tail[0] is 1 or 2 && tail[7] <= 7)
                next = 9 + BinaryPrimitives.ReadUInt16LittleEndian(tail[5..]);
            else if (tail.Length >= 15 && tail[0] == 8)
            {
                try { next = Parsers.NativeGameplayRecords.FragmentLength(tail); }
                catch (InvalidDataException) { return null; }
            }
            else return null;
            if (next > tail.Length) return null;
            at += next;
        }
        return null;
    }

    static NativePacket? RecoverCachedFragment(ReadOnlySpan<byte> frame, uint source)
    {
        // 03DA0B20先写确认位图再复制缓存整帧，03DA4630只重写外层0/2/8，造成原头移位。
        // 仅已绑定租约可恢复这一种kind8形状；不扫描猜边界，不借不完整确认前缀伪造ACK。
        if (source == 0 || frame.Length > Parsers.NativeGameplayRecords.MaximumLength + HeaderLength ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame) != 1 || frame[6] > 245)
            return null;
        int prefix = 8 + (frame[6] >> 3);
        int bodyOffset = prefix + HeaderLength;
        uint route = BinaryPrimitives.ReadUInt32LittleEndian(frame[8..]);
        if (route == 0 || bodyOffset >= frame.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(frame[(prefix + 4)..]) != source ||
            BinaryPrimitives.ReadUInt32LittleEndian(frame[(prefix + 8)..]) != route || frame[prefix + 12] != 0)
            return null;
        var body = frame[bodyOffset..];
        try
        {
            if (Parsers.NativeGameplayRecords.FragmentLength(body) != body.Length)
                return null;
        }
        catch (InvalidDataException) { return null; }
        // 缓存头前四字节在原发送函数中尚未完整赋值，不把栈残值解释成kind/长度。
        return new(source, route, body.ToArray(), frame.Length) { CachedFragmentRecovered = true };
    }

    public static byte[] Build(uint source, uint destination, ReadOnlySpan<byte> body)
    {
        if (source == 0 || destination == 0 || body.Length > ushort.MaxValue - HeaderLength)
            throw new InvalidDataException("Native reply bounds");
        var frame = new byte[HeaderLength + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), checked((ushort)frame.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), source);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), destination);
        body.CopyTo(frame.AsSpan(HeaderLength));
        return frame;
    }

    public static async Task<NativePacket> ReadAsync(Stream stream, CancellationToken stop,
        bool allowIdleBeforeFrame = false, TimeProvider? timeProvider = null, TimeSpan? readTimeout = null,
        uint? establishedSource = null)
    {
        byte[] head = new byte[HeaderLength];
        int read = 0;
        if (allowIdleBeforeFrame)
        {
            // 已关联连接两帧之间只等待连接取消；一旦收到数据，剩余头和正文共用一次期限。
            read = await stream.ReadAsync(head, stop);
            if (read == 0) throw new EndOfStreamException();
        }
        using var deadline = new CancellationTokenSource(readTimeout ?? ReadTimeout, timeProvider ?? TimeProvider.System);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop, deadline.Token);
        await stream.ReadExactlyAsync(head.AsMemory(read), timeout.Token);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(2));
        if (length < HeaderLength || BinaryPrimitives.ReadUInt16LittleEndian(head) > 1 || establishedSource is null && head[12] > 1)
            throw new InvalidDataException("Invalid native frame bounds");
        byte[] frame = new byte[length];
        head.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(HeaderLength), timeout.Token);
        return Parse(frame, establishedSource);
    }
}
