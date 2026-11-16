// One hidden private Host, serial correlated requests, no credential diagnostics or command-line fields.
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Dfo95.Launcher;
public sealed class HostClient95
{
    private Process? _process;
    private readonly SemaphoreSlim _serial = new(1,1);
    private int _id;
    public bool IsRunning => _process is { HasExited: false };
    internal readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public void Start(string policy, string? clientRoot = null)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "Dfo95.Launcher.Host.exe");
        var info = new ProcessStartInfo(exe) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        info.ArgumentList.Add("--policy"); info.ArgumentList.Add(policy);
        if (clientRoot is not null) { info.ArgumentList.Add("--client-root"); info.ArgumentList.Add(clientRoot); }
        _process = Process.Start(info) ?? throw new IOException("后台未启动。");
        _ = DrainDiagnostics(_process);
    }
    private static async Task DrainDiagnostics(Process process) { try { while (await process.StandardError.ReadLineAsync() is not null) { } } catch (IOException) { } }
    public async Task<JsonElement> Call(string method, object? args = null)
    {
        await _serial.WaitAsync();
        try
        {
            if (_process is null || _process.HasExited) throw new IOException("后台已退出，请重新打开登录器。");
            var id = ++_id; await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { id, method, args }, Json)); await _process.StandardInput.FlushAsync();
            // Do not unlock an in-flight request on a timer: late replies must keep their original ID.
            var line = await _process.StandardOutput.ReadLineAsync() ?? throw new IOException("后台连接已断开。");
            using var response = JsonDocument.Parse(line); var root = response.RootElement;
            if (root.GetProperty("id").GetInt32() != id) throw new IOException("后台响应不匹配，请重开登录器。");
            if (!root.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(root.GetProperty("error").GetString() ?? "操作未完成。");
            return root.GetProperty("result").Clone();
        }
        finally { _serial.Release(); }
    }
    public async Task CloseIdle()
    {
        await Call("shutdown");
        if (_process is null) return;
        _process.StandardInput.Close(); await _process.WaitForExitAsync(); _process.Dispose(); _process = null;
    }
}
