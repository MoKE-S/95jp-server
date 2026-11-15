using DfoServer.Network.Parsers;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class NativePeerConnectionTests
{
    public static void RunCore()
    {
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
        Console.WriteLine($"PASS {Count - before} native peer connection rules");
    }
}
