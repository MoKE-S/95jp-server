using DfoServer.Network.Parsers;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer;

internal static class NativePeerConnectionTests
{
    public static void RunCore()
    {
        NativeFragmentTests.RunCore();
        int before = Count;
        // 匹配客户端产生的双向UDP0记录；无关联token、地址或玩家凭据。
        byte[] first = Convert.FromHexString("02c20000000c000000000000c9c74b84cdad8d4dcd");
        byte[] second = Convert.FromHexString("02c50000000c000100000000d4827d92edcd8dadcd");
        var a = NativeGameplayRecords.Read(first).Single();
        var b = NativeGameplayRecords.Read(second).Single();
        That(NativeGameplayRecords.IsPeerConnection(a, 0, 4) && NativeGameplayRecords.IsPeerConnection(b, 1, 3),
            "真实双向CHECK_CONNECT向量保留5B正文、CRC、传输类型与角色身份");
        That(!NativeGameplayRecords.IsPeerConnection(a, 1, 4) && !NativeGameplayRecords.IsPeerConnection(a, 0, 3),
            "来源槽或角色身份不符不能借用另一个角色的握手");
        foreach (int offset in new[] { 9, 10, 12, 16, 20 })
        {
            byte[] bad = first.ToArray(); bad[offset] ^= 0x80;
            That(!NativeGameplayRecords.IsPeerConnection(a with { Wire = bad }, 0, 4), "错误包种、opcode、CRC或正文拒绝");
        }
        That(!NativeGameplayRecords.IsPeerConnection(a with { Kind = 1 }, 0, 4) &&
            !NativeGameplayRecords.IsPeerConnection(a with { Wire = first[..^1] }, 0, 4), "可靠战斗记录及截断不能冒充城镇握手");
        That(NativeGameplayRecords.IsPeerConnection(a, 0, 4), "拒绝坏帧后合法握手可继续，未设置永久失败状态");
        // 实包可靠序列0：CHECK_CONNECT stage2后附同批觉醒模式同步；脱敏后不含关联值。
        byte[] finalStep = Convert.FromHexString("0100000000180001000c0000000060fd038bed8d8d4dcd0800009500c22331dced");
        That(NativeGameplayRecords.IsPeerConnection(NativeGameplayRecords.Read(finalStep).Single(), 1, 4),
            "真实可靠批次中的最终握手与城镇同步不能被无序记录限定丢弃");
        var reliable = NativeGameplayRecords.Read(finalStep).Single();
        That(!NativeGameplayRecords.IsPeerConnection(reliable, 0, 4) &&
            !NativeGameplayRecords.IsPeerConnection(reliable, 1, 3), "可靠批次仍验证来源槽和握手角色");
        foreach (int offset in new[] { 5, 9, 11, 12, 14, 20, 23, 26, 28, 32 })
        {
            byte[] bad = finalStep.ToArray(); bad[offset] ^= 0x80;
            That(!NativeGameplayRecords.IsPeerConnection(reliable with { Wire = bad }, 1, 4),
                "可靠长度、子包边界、类型、校验及混入战斗记录均整批拒绝");
        }
        byte[] battle = finalStep.ToArray(); battle[26] = 19;
        That(!NativeGameplayRecords.IsPeerConnection(reliable with { Wire = battle }, 1, 4),
            "同CRC的一字节战斗消息不能借同批握手透传");
        byte[] confirmation = Convert.FromHexString("0001000000000080");
        var ack = NativeGameplayRecords.Read(confirmation).Single();
        That(NativeGameplayRecords.IsPeerConnection(ack, 1, 4) &&
            !NativeGameplayRecords.IsPeerConnection(ack, 0, 4), "确认位图沿当前发送者槽透传，不能假冒另一队员");
        That(NativeGameplayRecords.IsPeerConnection(reliable, 1, 4), "可靠坏批次拒绝后合法输入仍能恢复");
        var response = NativeGameplayRecords.Read(TownControlRecord(0, 0, (150, 2), (149, 1))).Single();
        That(NativeGameplayRecords.IsPeerConnection(response, 0, 3),
            "可靠序列0中的觉醒模式回应须在城镇交付，不能等进图后才补齐队首");
        foreach (int effectLength in new[] { 15, 19 })
        {
            var transition = NativeGameplayRecords.Read(TownControlRecord(0, 1,
                (2, 55), (3, 10), (26, effectLength), (47, 4), (116, 4), (117, 4), (119, 4), (124, 16),
                (131, 12), (135, 4), (149, 1), (150, 2), (166, 5), (175, 2), (179, 10), (193, 4))).Single();
            That(NativeGameplayRecords.IsPeerConnection(transition, 0, 3),
                "城镇到选图实包中的同步类型与两种职业效果宽度整批交付，不留可靠序列缺口");
            That(!NativeGameplayRecords.IsPeerConnection(transition, 1, 3), "同步批次仍绑定原发送者槽");
            byte[] bad = transition.Wire.ToArray(); bad[^1] ^= 1;
            That(!NativeGameplayRecords.IsPeerConnection(transition with { Wire = bad }, 0, 3), "同步批次最后一条CRC错误仍整批拒绝");
        }
        var damaging = NativeGameplayRecords.Read(TownControlRecord(0, 1, (150, 2), (19, 4))).Single();
        That(!NativeGameplayRecords.IsPeerConnection(damaging, 0, 3), "城镇预同步不能混入HIT_OBJECT等战斗指令");
        Console.WriteLine($"PASS {Count - before} native peer connection rules");
    }

    // 按实包消息宽度构造无玩家数据的独立向量；CRC及旋转不调用生产实现。
    internal static byte[] TownControlRecord(byte slot, uint serial, params (ushort Opcode, int Length)[] messages)
    {
        byte[] payload = Build(w =>
        {
            foreach (var message in messages)
            {
                byte[] plain = new byte[message.Length];
                uint crc = uint.MaxValue;
                foreach (byte value in plain)
                {
                    crc ^= value;
                    for (int bit = 0; bit < 8; bit++) crc = crc >> 1 ^ ((crc & 1) != 0 ? 0x4DB89129u : 0);
                }
                w.Write(checked((ushort)(7 + plain.Length))); w.Write((byte)1); w.Write(message.Opcode); w.Write(~crc);
                foreach (byte value in plain)
                {
                    int encoded = value ^ 0x6E;
                    w.Write((byte)(encoded >> 3 | encoded << 5));
                }
            }
        });
        return Build(w => { w.Write((byte)1); w.Write(serial); w.Write((ushort)payload.Length);
            w.Write(slot); w.Write((byte)0); w.Write(payload); });
    }
}
