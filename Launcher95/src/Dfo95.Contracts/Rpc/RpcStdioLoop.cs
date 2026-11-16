using System.Text.Json;

namespace Dfo95.Contracts.Rpc;

/// <summary>
/// 逐行 NDJSON 串行循环：一行请求 → 一行响应。
/// stdout 只写响应 JSON；诊断写独立 writer（Host 用 stderr），两者不混流。
/// </summary>
public static class RpcStdioLoop95
{
    public static int Run(TextReader input, TextWriter output, TextWriter diagnostics, RpcSession? session = null)
    {
        session ??= new RpcSession(diagnostics);
        while (input.ReadLine() is { } line)
        {
            var response = session.Handle(line);
            if (response is null) continue;
            output.WriteLine(JsonSerializer.Serialize(response, Dfo95Json.Default.RpcResponse));
            output.Flush();
        }

        return 0;
    }
}
