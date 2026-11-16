// 定级：一级（一次点击、配置代次与旧回包）；不改变 Host 请求或进程生命周期。
using System.Text.Json;

namespace Dfo95.Launcher;

public sealed class LoginAttempt95(Func<string, object?, Task<JsonElement>> call)
{
    private int _running;
    public bool IsLaunching { get; private set; }

    public async Task<JsonElement?> RunAsync(JsonElement profile, string account, string password,
        Func<bool> current, Action<string> status)
    {
        // 同时只接受一次点击；只拒绝当前输入，finally 允许后续再次尝试。
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return null;
        var phase = "检查客户端";
        void CheckCurrent()
        {
            // 配置变更或关闭可使在途检查失效；先读取原回包，再走普通取消，不按时间解锁管道。
            if (!current()) throw new OperationCanceledException("本次登录已取消，请确认配置后重试。");
        }
        try
        {
            CheckCurrent();
            status("检查客户端…");
            var prepared = await call("prepare", new { profile });
            CheckCurrent();
            if (!prepared.GetProperty("ready").GetBoolean())
                throw new InvalidOperationException("客户端准备未完成，请检查目录和插件后重试。");
            status("连接服务器…");
            phase = "连接服务器";
            var service = await call("probe", new { profile });
            CheckCurrent();
            if (!service.GetProperty("ready").GetBoolean())
                throw new InvalidOperationException(service.TryGetProperty("message", out var message)
                    ? message.GetString() : "服务器暂不可达，请稍后重试。");
            status("校验账号并启动…");
            phase = "校验账号或启动游戏";
            CheckCurrent();
            IsLaunching = true;
            // 原 Host 再核资源/网络并保留进程归属、Job 和原生行为。
            // 启动一旦发出就等待原结果，不把取消当作子进程退出。
            return await call("launch", new { profile, account, password });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { throw new InvalidOperationException(phase + "未完成：" + ex.Message, ex); }
        finally { IsLaunching = false; Volatile.Write(ref _running, 0); }
    }
}
