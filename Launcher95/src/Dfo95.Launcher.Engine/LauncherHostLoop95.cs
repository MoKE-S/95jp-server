// Level 1: private serial transport. A lost UI pipe never means a live owned child has exited.
using System.Text.Json;

namespace Dfo95.Launcher.Engine;
public static class LauncherHostLoop95
{
    private static async Task HoldUntilExit(LauncherEngine95 engine)
    {
        while (engine.HasOwnedSession) { engine.State(); await Task.Delay(200); }
    }
    public static async Task<int> RunAsync(LauncherEngine95 engine, TextReader input, TextWriter output, TextWriter diagnostics)
    {
        while (true)
        {
            string? line;
            try { line = await input.ReadLineAsync(); }
            catch (IOException) { await HoldUntilExit(engine); return 0; }
            if (line is null) { await HoldUntilExit(engine); return 0; }
            if (string.IsNullOrWhiteSpace(line)) continue;
            var id = 0; object? data = null; string? error = null, code = null; var stop = false;
            try
            {
                if (line.Length > 16384) throw new LauncherFailure("bad_request", "请求过大。");
                using var doc = JsonDocument.Parse(line); var request = doc.RootElement;
                id = request.GetProperty("id").GetInt32(); if (id < 0) throw new LauncherFailure("bad_request", "请求编号无效。");
                var method = request.GetProperty("method").GetString(); var args = request.TryGetProperty("args", out var value) ? value : default;
                LauncherProfile Profile() => Json95.Read<LauncherProfile>(args.GetProperty("profile").GetRawText());
                switch (method)
                {
                    case "initialize": data = new { product = "DNF95", mode = "launcher-candidate", automaticGameLaunch = false }; break;
                    case "capabilities": data = new { methods = new[] { "initialize", "state", "plugins", "prepare", "probe", "register", "changePassword", "launch", "stop", "shutdown" }, gameVerified = false }; break;
                    case "state": data = engine.State(); break;
                    case "plugins": data = engine.Plugins(Profile()); break;
                    case "prepare": data = engine.Prepare(Profile()); break;
                    case "probe": data = await engine.ProbeAsync(Profile()); break;
                    case "launch": data = await engine.LaunchAsync(Profile(), args.GetProperty("account").GetString() ?? "", args.GetProperty("password").GetString() ?? ""); break;
                    case "register": data = await engine.RegisterAsync(Profile(), args.GetProperty("account").GetString() ?? "", args.GetProperty("password").GetString() ?? "", args.GetProperty("confirmation").GetString() ?? ""); break;
                    case "changePassword": data = await engine.ChangePasswordAsync(Profile(), args.GetProperty("account").GetString() ?? "",
                        args.GetProperty("currentPassword").GetString() ?? "", args.GetProperty("newPassword").GetString() ?? "",
                        args.GetProperty("confirmation").GetString() ?? ""); break;
                    case "stop": data = engine.Stop(); break;
                    case "shutdown": if (engine.HasOwnedSession) throw new LauncherFailure("session_in_progress", "游戏仍在运行，请先停止或等待退出。"); data = new { closed = true }; stop = true; break;
                    default: throw new LauncherFailure("method_not_supported", "未接入的操作。");
                }
            }
            catch (LauncherFailure e) { error = e.Message; code = e.Code; }
            catch (Exception e) when (e is not OutOfMemoryException) { error = "操作未完成，请检查资源、权限或输入后重试。"; code = "operation_failed"; }
            try { await output.WriteLineAsync(Json95.Serialize(new { id, ok = error is null, error, errorCode = code, result = data })); await output.FlushAsync(); }
            catch (IOException) { await HoldUntilExit(engine); return 0; }
            try { await diagnostics.WriteLineAsync($"rpc id={id} ok={error is null} code={code ?? "-"}"); }
            catch (IOException) { /* closed diagnostics is not a session failure */ }
            if (stop) return 0;
        }
    }
}
