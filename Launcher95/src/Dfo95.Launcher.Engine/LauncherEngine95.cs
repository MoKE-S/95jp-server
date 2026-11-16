// Level 1: prepared resource ownership + actual Windows adapter. No automatic game invocation.
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dfo95.Contracts;
using Dfo95.Runtime.Core;
using Dfo95.Runtime.Windows;

namespace Dfo95.Launcher.Engine;
public sealed partial class LauncherEngine95(WorkspacePolicy policy)
{
    private readonly Preparation95 _preparation = new(policy);
    private SessionCoordinator95? _session;
    private string _message = "请先准备客户端并检查服务连接。";
    public PluginSelectionReport95 Plugins(LauncherProfile profile) => _preparation.Plugins(profile);
    internal Func<LauncherProfile,Task<ServiceReport>>? ProbeForTests { get; set; }
    internal Func<LauncherProfile,GameLaunchArguments95,IProcessBoundary95>? BoundaryForTests { get; set; }
    public bool HasOwnedSession => _session?.State is not (null or SessionState95.Idle or SessionState95.RecordCleanupPending);
    public LauncherState State()
    {
        _session?.Reconcile();
        return new(_session?.State.ToString() ?? "Idle", HasOwnedSession, _message);
    }
    private void ReconcileExisting(LauncherProfile profile)
    {
        _session ??= new(new FileSessionStore95(policy.ClientRoot), new WindowsProcessBoundary95(Path.Combine(policy.ClientRoot, "ARAD.exe"), policy.ClientRoot, [], profile.WebPort),
            WindowsProcessBoundary95.CurrentIdentity(), Path.Combine(policy.ClientRoot, "ARAD.exe"));
        _session.Reconcile();
    }
    public PreparationReport Prepare(LauncherProfile profile)
    {
        ReconcileExisting(profile);
        if (HasOwnedSession) throw new LauncherFailure("client_in_use", "本登录器仍有游戏实例，请先停止后再准备。");
        var report = _preparation.Prepare(profile); _message = report.Message; return report;
    }
    public async Task<ServiceReport> ProbeAsync(LauncherProfile profile)
    {
        if (profile.Validate() is { } validation) throw new LauncherFailure("invalid_profile", validation);
        if (ProbeForTests is not null) return await ProbeForTests(profile);
        static async Task<bool> Tcp(string host, int port)
        {
            try { using var client = new TcpClient(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await client.ConnectAsync(host, port, timeout.Token); return true; }
            catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
        }
        var directory = Tcp(profile.GameHost, profile.DirectoryPort); var native = Tcp(profile.GameHost, profile.NativePort);
        bool geometry = false; string? version = null;
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
            using var response = await http.GetAsync(profile.GeometryUri.TrimEnd('/') + "/version", HttpCompletionOption.ResponseHeadersRead);
            using var stream = await response.Content.ReadAsStreamAsync(); var body = new byte[33]; var count = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (count < body.Length) { var read = await stream.ReadAsync(body.AsMemory(count), timeout.Token); if (read == 0) break; count += read; }
            geometry = response.StatusCode == HttpStatusCode.OK && count == 32 && response.Content.Headers.ContentType?.MediaType == "application/octet-stream" &&
                response.Headers.TryGetValues("X-95JP-Process-Id", out var pids) && pids.Count() == 1 && int.TryParse(pids.Single(), out var pid) && pid > 0 &&
                response.Headers.TryGetValues("X-95JP-Process-Start-Utc", out var starts) && starts.Count() == 1 && DateTimeOffset.TryParse(starts.Single(), out _);
            if (geometry) version = Convert.ToHexString(body.AsSpan(0, 32));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { }
        var a = await directory; var b = await native;
        var message = !a ? "频道入口暂不可达，请检查服务器连接。" : !b ? "原生连接入口暂不可达。" : !geometry ? "网页／地图配置服务未就绪（23104），请完成服务端发布后重试。" : "频道、原生入口和地图配置服务可达。";
        _message = message; return new(a && b && geometry, a, b, geometry, message, version);
    }
    public async Task<LauncherState> LaunchAsync(LauncherProfile profile, string account, string password)
    {
        if (!AccountRules95.TryCheckAccount(account, out var error)) throw new LauncherFailure("invalid_account", error!);
        if (string.IsNullOrEmpty(password) || password.Length > 128) throw new LauncherFailure("invalid_password", "请输入1至128字符的密码。");
        ReconcileExisting(profile);
        if (HasOwnedSession) throw new LauncherFailure("client_in_use", "已有受管游戏实例。");
        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
        await VerifyCredentialsAsync(profile, account, digest);
        var network = await ProbeAsync(profile);
        if (!network.Ready) throw new LauncherFailure("service_not_ready", network.Message);
        var lease = _preparation.Acquire(profile);
        try
        {
            // Legacy native credential adapter; credentials stay in this private pipe/process memory.
            if (!GameLaunchArguments95.TryCreate(account, digest, profile.GameHost, profile.DirectoryPort, out var arguments, out error))
                throw new LauncherFailure("invalid_arguments", error!);
            var executable = Path.Combine(policy.ClientRoot, "ARAD.exe");
            var boundary = BoundaryForTests?.Invoke(profile, arguments!) ?? new WindowsProcessBoundary95(executable, policy.ClientRoot, [arguments!.Payload], profile.WebPort);
            _session = new(new FileSessionStore95(policy.ClientRoot), boundary, WindowsProcessBoundary95.CurrentIdentity(), executable);
            var result = _session.Start(lease); // transfers ownership, including any unknown in-flight child
            if (!result.Ok) { _message = (boundary as WindowsProcessBoundary95)?.LastReceipt?.Win32Error == 740 ? "当前客户端需要管理员权限，请关闭登录器并右键以管理员身份运行后重试。" : "游戏未启动：" + Explain(result.Code); return State(); }
            _message = "游戏主线程已恢复，等待窗口；登录和进城结果请在游戏内确认。";
            return State();
        }
        catch { if (!HasOwnedSession) lease.Dispose(); throw; }
    }
    public async Task<RegistrationReport> RegisterAsync(LauncherProfile profile, string account, string password, string confirmation)
    {
        if (profile.Validate() is { } validation) throw new LauncherFailure("invalid_profile", validation);
        if (!AccountRules95.TryCheckAccount(account, out var error)) throw new LauncherFailure("invalid_account", error!);
        if (string.IsNullOrEmpty(password) || password.Length > 128) throw new LauncherFailure("invalid_password", "请输入1至128字符的密码。");
        if (!string.Equals(password, confirmation, StringComparison.Ordinal)) throw new LauncherFailure("password_mismatch", "两次密码输入不一致。");
        string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var endpoint = new UriBuilder("http", profile.GameHost, profile.WebPort, "/client/account/register").Uri;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(Json95.Serialize(new { account, digest }), Encoding.UTF8, "application/json") };
            request.Headers.Add("X-95-Account-Request", "1");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new LauncherFailure("registration_unavailable", "当前服务器尚未提供注册入口，请更新服务后重试。");
            using var stream = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[4097]; var length = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (length < buffer.Length) { int read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token); if (read == 0) break; length += read; }
            if (length == 0 || length > 4096 || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new LauncherFailure("registration_reply_invalid", "注册结果未确认，请稍后重试或尝试登录。");
            using var body = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (!body.RootElement.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String)
                throw new LauncherFailure("registration_reply_invalid", "注册结果未确认，请稍后重试或尝试登录。");
            if (response.StatusCode == HttpStatusCode.Created && code.GetString() == "created" &&
                body.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                _message = "注册成功，请使用此账号登录游戏。";
                return new(true, "created", _message);
            }
            throw new LauncherFailure(code.GetString() == "account_exists" && response.StatusCode == HttpStatusCode.Conflict ? "account_exists" : "registration_rejected",
                code.GetString() == "account_exists" && response.StatusCode == HttpStatusCode.Conflict ? "该账号已存在，请更换账号或直接登录。" : "注册未完成，请检查输入或稍后重试；若结果不明可先尝试登录。");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            throw new LauncherFailure("registration_unavailable", "注册连接或结果未确认，请稍后重试；不要将此提示当作已注册成功。");
        }
    }
    private static string Explain(string code) => code switch { "claim_not_confirmed" => "会话记录未确认，已执行本次清理。", "exit_unconfirmed_retain_lease" => "退出尚未确认，保留当前实例，请刷新状态或重试停止。", "create_failed_no_child" => "Windows创建失败，请检查桌面环境和程序依赖。", _ => "请查看客户端启动日志并重试（"+code+"）。" };
    public LauncherState Stop()
    {
        var result = _session?.Stop(); _message = result is null || result.Ok ? "受管游戏实例已退出。" : "尚未确认退出，当前会话和资源仍保留，请刷新或重试停止。"; return State();
    }
}
