using System.Buffers.Binary;
using DfoServer.Network;
using DfoServer.Network.Parsers;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer;

internal static class NativeFragmentTests
{
    internal static byte[] Fragment(byte slot = 0, byte index = 0) => Build(w =>
    {
        // 实包固定头：总消息650B，2片分别384B、266B；正文用合成值替代玩家数据。
        w.Write((byte)8); w.Write(259u); w.Write((ushort)650); w.Write(slot); w.Write((byte)0);
        w.Write((byte)2); w.Write(index); w.Write((ushort)(index == 0 ? 0 : 384));
        w.Write((ushort)(index == 0 ? 384 : 266)); w.Write(new byte[index == 0 ? 384 : 266]);
    });

    internal static void RunCore()
    {
        var first = Fragment(); var second = Fragment(index: 1);
        var records = NativeGameplayRecords.Read([.. first, .. second]);
        That(records.Length == 2 && records.All(r => r.Kind == 8 && r.Sequence == 259 && r.SourceSlot == 0),
            "可靠分片按每片长度读取，不能把总消息650字节当成本片长度");
        Bytes(records[0].Wire.Span, first, "分片完整保留15B头、原序列和正文");
        Bytes(records[1].Wire.Span, second, "最后一片保留原offset及266B正文");
        var retransmits = NativeGameplayRecords.Read([.. second, .. first, .. second, 0, 0, 3, 0, 0, 0, 0, 0]);
        That(retransmits.Length == 4 && retransmits[0].Sequence == retransmits[2].Sequence && retransmits[^1].Kind == 0,
            "乱序、重复及其后确认保持原序列，不在服务端另建重组状态");
        foreach (var (offset, value) in new[] { (7, 8), (9, 0), (10, 2), (11, 1), (13, 255), (14, 255) })
        {
            byte[] bad = first.ToArray(); bad[offset] = (byte)value;
            Reject<InvalidDataException>(() => NativeGameplayRecords.Read(bad), "错误分片槽、计数、索引、offset及片长不能越过边界");
        }
        byte[] allocationWrap = first.ToArray(); allocationWrap[5] = allocationWrap[6] = 255;
        Reject<InvalidDataException>(() => NativeGameplayRecords.Read(allocationWrap), "完整消息加2不得发生原生u16分配回绕");
        Reject<InvalidDataException>(() => NativeGameplayRecords.Read(second[..^1]), "最后分片截断不接受");
        var town = NativeGameplayRecords.Read(first).Single();
        That(!NativeGameplayRecords.IsPeerConnection(town, 0, 4), "可靠分片不借城镇握手规则开放战斗");
    }

    internal static async Task FrameAsync()
    {
        const uint source = 0x12345678, target = 0x90abcdef;
        foreach (byte bits in new byte[] { 0, 8, 16, 24, 32, 245 })
        foreach (byte index in new byte[] { 0, 1 })
        {
            byte[] fragment = Fragment(index: index);
            byte[] wire = Cached(source, target, fragment, bits);
            var recovered = NativeFrame.Parse(wire, source);
            That(recovered.CachedFragmentRecovered && recovered.Association == source && recovered.Route == target &&
                recovered.WireLength == wire.Length, "已绑定原source与重复route精确识别变长确认前缀后的缓存分片");
            Bytes(recovered.Body, fragment, "恢复只保留完整原分片，不制造损坏前缀的ACK");
            using var stream = new MemoryStream([.. wire, .. NativeFrame.Build(source, target, [0, 0, 3, 0, 0, 0, 0, 0])]);
            Bytes((await NativeFrame.ReadAsync(stream, CancellationToken.None, establishedSource: source)).Body, fragment,
                "缓存重传与后续正常帧连读边界准确");
            That(!(await NativeFrame.ReadAsync(stream, CancellationToken.None, establishedSource: source)).CachedFragmentRecovered,
                "后续正常帧仍按原头读取");
        }
        byte[] example = Cached(source, target, Fragment());
        Reject<InvalidDataException>(() => NativeFrame.Parse(example), "首次未绑定连接不能恢复缓存分片");
        Reject<InvalidDataException>(() => NativeFrame.Parse(example, source + 1), "不同已绑定source不能借缓存头接管路由");
        foreach (int offset in new[] { 8, 12, 16, 20, 28, 31 })
        {
            byte[] bad = example.ToArray(); bad[offset] ^= 0x80;
            Reject<InvalidDataException>(() => NativeFrame.Parse(bad, source), "重复路由、原source、压缩、源槽及分片边界错误仍拒绝");
        }
        byte[] truncated = example[..^1]; BinaryPrimitives.WriteUInt16LittleEndian(truncated.AsSpan(2), (ushort)truncated.Length);
        Reject<InvalidDataException>(() => NativeFrame.Parse(truncated, source), "合法外长不能掩盖截断分片");
        byte[] unknown = example.ToArray(); unknown[21] = 1;
        Reject<InvalidDataException>(() => NativeFrame.Parse(unknown, source), "不将未知缓存结构或普通可靠包猜作分片恢复");
        byte[] fragmentTail = Fragment(index: 1);
        byte[] cached = Build(w =>
        {
            w.Write((ushort)1); w.Write((ushort)412); // 实包缓存中仍留上一片长度，当前片头以实际fragmentLength为准。
            w.Write(source); w.Write(target); w.Write((byte)0); w.Write(fragmentTail);
        });
        byte[] preceding = [0, 0, 3, 0, 0, 0, 0, 0, 1, 5, 0, 0, 0, 1, 0, 0, 0, 0xff];
        byte[] envelope = NativeFrame.Build(source, target, [.. preceding, .. cached]);
        var appended = NativeFrame.Parse(envelope, source);
        Bytes(appended.Body, [.. preceding, .. fragmentTail], "缓存追加分支只去冗余外头，保留前置确认/可靠记录和原分片");
        That(appended.CachedFragmentRecovered && NativeGameplayRecords.Read(appended.Body).Length == 3,
            "正常外帧内的缓存片同样可保持可靠顺序");
        foreach (int offset in new[] { 4, 8, 12 })
        {
            byte[] bad = cached.ToArray(); bad[offset] ^= 0x80;
            var refused = NativeFrame.Parse(NativeFrame.Build(source, target, [.. preceding, .. bad]), source);
            That(!refused.CachedFragmentRecovered, "嵌套缓存头源、目标或压缩不符不能被恢复");
            Reject<InvalidDataException>(() => NativeGameplayRecords.Read(refused.Body), "未知嵌套结构仍由原记录边界拒绝");
        }
    }

    internal static byte[] Cached(uint source, uint target, byte[] fragment, byte bits = 0)
    {
        int prefix = 8 + (bits >> 3);
        byte[] frame = new byte[prefix + 13 + fragment.Length];
        // 对照03DA0B20：确认位图→缓存整帧；03DA4630又写固定0/2/8位置。
        frame[6] = bits; frame[7] = 0x7f;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(prefix + 4), source);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(prefix + 8), target);
        fragment.CopyTo(frame, prefix + 13);
        BinaryPrimitives.WriteUInt16LittleEndian(frame, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)frame.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), target);
        return frame;
    }
}
