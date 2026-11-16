using System.Net;
using System.Text;
using DfoServer.Game.Auth;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    public static async Task RunAccountAdministrationRegistrationAsync()
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "gm-account-registration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string digest = "e10adc3949ba59abbe56e057f20f883e";
        var repository = new AuthenticationRepository(Path.Combine(root, "game.db"));
        var accounts = new AuthenticationService(repository, 100000);
        int port = FreeWebPort(), clientPort = FreeWebPort();
        while (clientPort == port) clientPort = FreeWebPort();
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string audit = Path.Combine(root, "audit.jsonl");
        var data = new FakeData(audit) { AccountManagement = new Infrastructure.GmAccountManagement(repository, new Game.Accounts.AccountOwners()) };
        var host = GmWebServer.RunWithRechargeAsync(port, clientPort, data, stop.Token,
            options: new ServerOptions { ListenAddress = "127.0.0.1" }, started: ready.SetResult,
            registerAccount: (account, value) => account == "storagefail" ? throw new IOException("synthetic failure")
                : accounts.RegisterNativeAccount(account, value));
        try
        {
            await AwaitWebStart(host, ready.Task);
            using var management = WebClient("127.0.0.1", port);
            using var client = WebClient("127.0.0.1", clientPort);
            async Task<int> Post(HttpClient http, string body, bool header = true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/accounts/register")
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                if (header) request.Headers.Add("X-GM-Request", "1");
                using var response = await http.SendAsync(request);
                string reply = await response.Content.ReadAsStringAsync();
                That(!reply.Contains(digest, StringComparison.OrdinalIgnoreCase), "管理注册响应不回显原生凭据");
                return (int)response.StatusCode;
            }
            string Payload(string name, string value = digest) => $"{{\"account\":\"{name}\",\"digest\":\"{value}\",\"confirm\":true}}";
            That(await Post(management, Payload("gm_admin"), false) == 403 && repository.Find("gm_admin") is null, "缺管理请求头拒绝");
            That(await Post(client, Payload("gm_admin")) == 403 && repository.Find("gm_admin") is null, "公开客户端监听不授予管理注册");
            That(await Post(management, "{\"account\":\"gm_admin\",\"digest\":\"" + digest + "\",\"confirm\":false}") == 400, "缺少确认拒绝");
            That(await Post(management, "{\"account\":\"a\",\"account\":\"b\",\"digest\":\"" + digest + "\",\"confirm\":true}") == 400, "重复字段拒绝");
            That(await Post(management, Payload("gm_admin")) == 201 && Login(accounts, "gm_admin", digest), "管理注册提交后能沿原生认证验证");
            var current = repository.Find("gm_admin")!;
            That(await Post(management, Payload("GM_ADMIN", new string('0', 32))) == 409 &&
                repository.Find("gm_admin")!.Revision == current.Revision && Login(accounts, "gm_admin", digest), "同名不覆盖胜出凭据");
            That(await Post(management, Payload("storagefail")) == 503 && repository.Find("storagefail") is null, "存储异常不伪装成功");
            That(await Post(management, Payload("after_failure")) == 201, "普通失败后仍可注册");
            string password = new('密', 256);
            string plain = System.Text.Json.JsonSerializer.Serialize(new { account = "plain_gm", password, revision = 0, disabled = (bool?)null, confirm = true });
            string expectedDigest = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
            That(Encoding.UTF8.GetByteCount(plain) > 1024 && await Post(management, plain) == 200 && Login(accounts, "plain_gm", expectedDigest),
                "原生注册路由仍允许独立工具合法256字符密码，不被摘要请求的1KiB边界截断");
            string mixed = System.Text.Json.JsonSerializer.Serialize(new { account = "mixed_gm", password = "123456", digest, confirm = true });
            That(await Post(management, mixed) == 400 && repository.Find("mixed_gm") is null,
                "混合密码和摘要不能绕过原摘要格式的严格字段校验");
            That(!File.ReadAllText(audit).Contains(digest, StringComparison.OrdinalIgnoreCase), "管理审计不保存原生凭据");
        }
        finally
        {
            stop.Cancel();
            await host.WaitAsync(TimeSpan.FromSeconds(5));
            TestFiles.DeleteDirectory(root, true);
        }
        Console.WriteLine($"PASS management account registration ({Count - before} checks)");
    }
}
