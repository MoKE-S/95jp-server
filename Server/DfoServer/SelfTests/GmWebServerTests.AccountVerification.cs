using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    public static async Task RunAccountVerificationAsync()
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "account-verification-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var repository = new AuthenticationRepository(Path.Combine(root, "game.db"));
        var accounts = new AuthenticationService(repository, 100000);
        const string digest = "e10adc3949ba59abbe56e057f20f883e";
        const string wrong = "00000000000000000000000000000000";
        accounts.RegisterNativeAccount("existing", digest);
        var stored = repository.Find("existing")!;
        var owners = new AccountOwners();
        int disconnected = 0;
        using var owner = owners.Acquire("existing", () => disconnected++);
        using var release = new ManualResetEventSlim();
        int held = 0;
        var failures = new List<string>();
        try
        {
            That(accounts.VerifyNativeCredentials("EXISTING", digest.ToUpperInvariant()) == AuthenticationFailure.None,
                "预核验复用原生账号和摘要归一化");
            That(accounts.VerifyNativeCredentials("existing", wrong) == AuthenticationFailure.InvalidCredentials &&
                accounts.VerifyNativeCredentials("missing", digest) == AuthenticationFailure.InvalidCredentials &&
                repository.Find("missing") is null, "错误或不存在账号不创建凭据");
            That(accounts.VerifyNativeCredentials("bad name", digest) == AuthenticationFailure.InvalidCredentials &&
                accounts.VerifyNativeCredentials("existing", "plain-password") == AuthenticationFailure.InvalidCredentials,
                "非法原生凭据在读取前拒绝");
            int clientPort = FreeWebPort(), managementPort = FreeWebPort();
            using var stop = new CancellationTokenSource();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = GmWebServer.RunWithRechargeAsync(managementPort, clientPort,
                new FakeData(Path.Combine(root, "audit.jsonl")), stop.Token,
                options: new ServerOptions { ListenAddress = "127.0.0.2", AdvertisedAddress = "203.0.113.20" },
                started: ready.SetResult,
                verifyAccount: (account, value) =>
                {
                    if (account == "storagefail") throw new IOException("synthetic " + value);
                    if (account == "hold") { Interlocked.Increment(ref held); release.Wait(TimeSpan.FromSeconds(10)); }
                    return accounts.VerifyNativeCredentials(account, value);
                },
                verificationFailure: failures.Add);
            try
            {
                await AwaitWebStart(host, ready.Task);
                using var http = WebClient("127.0.0.2", clientPort);
                async Task<(int Status, string Code)> Post(string account, string value = digest, bool header = true,
                    string? origin = null, string? raw = null, string media = "application/json")
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, GmWebServer.AccountVerificationRoute);
                    request.Headers.Host = "203.0.113.20:" + clientPort;
                    if (header) request.Headers.Add("X-95-Account-Request", "1");
                    if (origin is not null) request.Headers.Add("Origin", origin);
                    request.Content = new StringContent(raw ?? JsonSerializer.Serialize(new { account, digest = value }), Encoding.UTF8, media);
                    using var response = await http.SendAsync(request);
                    string body = await response.Content.ReadAsStringAsync();
                    That(!body.Contains(digest, StringComparison.OrdinalIgnoreCase) && !body.Contains(wrong), "核验响应不回显凭据");
                    if (response.Content.Headers.ContentType?.MediaType != "application/json") return ((int)response.StatusCode, "");
                    using var doc = JsonDocument.Parse(body);
                    return ((int)response.StatusCode, doc.RootElement.GetProperty("code").GetString()!);
                }
                That(await Post("existing") == (200, "verified"), "真实HTTP正确凭据返回唯一成功合同");
                That(await Post("existing", wrong) == (401, "invalid_credentials") &&
                    await Post("missing") == (401, "invalid_credentials"), "错误和未知账号统一拒绝");
                That(await Post("existing", header: false) == (403, "") &&
                    await Post("existing", origin: "http://evil.invalid") == (403, ""), "公开核验保留请求头及来源边界");
                That((await Post("existing", media: "text/plain")).Status == 415 &&
                    (await Post("existing", raw: "{")).Status == 400 &&
                    (await Post("existing", raw: "{\"account\":\"a\",\"account\":\"b\"}")).Status == 400 &&
                    (await Post("existing", raw: new string('x', 1025))).Status == 413, "媒体格式重复字段和请求长度有界");
                using (var slow = new TcpClient())
                {
                    await slow.ConnectAsync(IPAddress.Parse("127.0.0.2"), clientPort);
                    var stream = slow.GetStream();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST {GmWebServer.AccountVerificationRoute} HTTP/1.1\r\nHost: 203.0.113.20:{clientPort}\r\nX-95-Account-Request: 1\r\nContent-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{{"));
                    var response = new byte[4096];
                    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    int read = await stream.ReadAsync(response, wait.Token);
                    That(read > 0 && Encoding.ASCII.GetString(response, 0, read).StartsWith("HTTP/1.1 408", StringComparison.Ordinal),
                        "请求正文超时拒绝本次并释放配额");
                }
                That(await Post("existing") == (200, "verified"), "慢正文失败后核验可恢复");
                accounts.Disable("existing");
                That(await Post("existing") == (403, "account_disabled"), "禁用账号不放行");
                accounts.Enable("existing");
                var current = repository.Find("existing")!;
                That(await Post("existing") == (200, "verified"), "解除禁用后正常恢复");
                That(await Post("storagefail") == (503, "unavailable") && await Post("existing") == (200, "verified") &&
                    failures.SequenceEqual(new[] { "IOException" }), "存储异常仅记类型且后续请求恢复");
                var a = Post("hold"); var b = Post("hold");
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (Volatile.Read(ref held) < 2 && DateTime.UtcNow < deadline) await Task.Delay(10);
                That(Volatile.Read(ref held) == 2, "两请求占用有界派生配额");
                That(await Post("existing") == (429, "busy"), "并发繁忙只拒绝当前请求");
                release.Set(); await Task.WhenAll(a, b);
                That(await Post("existing") == (200, "verified"), "配额释放后可再次校验");
                using var management = WebClient("127.0.0.2", managementPort);
                using var onManagement = new HttpRequestMessage(HttpMethod.Post, GmWebServer.AccountVerificationRoute)
                { Content = JsonContent.Create(new { account = "existing", digest }) };
                onManagement.Headers.Add("X-95-Account-Request", "1");
                using var rejected = await management.SendAsync(onManagement);
                That(rejected.StatusCode == HttpStatusCode.NotFound, "核验不在私有管理端口生效");
                var after = repository.Find("existing")!;
                That(after.Revision == current.Revision && after.Password.Hash.AsSpan().SequenceEqual(stored.Password.Hash.AsSpan()) &&
                    repository.Find("hold") is null && repository.Find("missing") is null, "校验不改凭据revision或首次建号");
                That(owner.Execute(() => true) && disconnected == 0, "校验不认领替换或踢掉已有owner");
            }
            finally { release.Set(); stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine($"PASS {TestCheck.Count - before} startup credential verification assertions");
    }
}
