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
        Console.WriteLine($"PASS {Count - before} native peer connection rules");
    }
}
