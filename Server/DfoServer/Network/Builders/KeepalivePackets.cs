namespace DfoServer.Network.Builders;

// 定级：一级（固定95客户端PING回复协议，影响原生请求许可）。
// 2901f3d: 17-byte request; timeGetTime DWORD at offset 13.
// 28f82a0 consumes success; 2344ea0 then consumes only the 4-byte timestamp.
internal static class KeepalivePackets
{
    public const int PingRequestLength = 17;
    public const int PingTimestampOffset = 13;

    public static byte[] SuccessAck() => [1];

    public static byte[] PingAck(ReadOnlySpan<byte> body)
    {
        if (body.Length != PingRequestLength)
            throw new InvalidDataException("PING request must contain 17 bytes for this client");
        byte[] response = new byte[5];
        response[0] = 1;
        body.Slice(PingTimestampOffset, 4).CopyTo(response.AsSpan(1));
        return response;
    }
}
