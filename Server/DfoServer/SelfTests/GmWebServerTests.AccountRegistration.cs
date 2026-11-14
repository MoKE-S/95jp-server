using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DfoServer.Game.Auth;
using DfoServer.Persistence;
using DfoServer.Network.Management;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    public static async Task RunAccountRegistrationAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "account-registration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string database = Path.Combine(root, "game.db");
        const string firstDigest = "e10adc3949ba59abbe56e057f20f883e";
        const string otherDigest = "00000000000000000000000000000000";
        var repository = new AuthenticationRepository(database);
        var accounts = new AuthenticationService(repository, 100000);
        try
        {
            That(accounts.RegisterNativeAccount("bad name", firstDigest) == AccountRegistrationResult.InvalidCredentials &&
                repository.Find("bad name") is null, "非法注册不产生账号");
            That(accounts.RegisterNativeAccount("Mixed_Case", firstDigest.ToUpperInvariant()) == AccountRegistrationResult.Created,
                "显式注册使用原生账号和摘要归一化");
            var stored = repository.Find("mixed_case")!;
            That(accounts.RegisterNativeAccount("MIXED_CASE", otherDigest) == AccountRegistrationResult.AlreadyExists &&
                repository.Find("mixed_case")!.Revision == stored.Revision &&
                repository.Find("mixed_case")!.Password.Hash.AsSpan().SequenceEqual(stored.Password.Hash.AsSpan()),
                "同名注册不覆盖已存凭据或revision");
            That(Login(accounts, "Mixed_Case", firstDigest) && !Login(accounts, "mixed_case", otherDigest),
                "注册后原生登录只接受已提交的同一凭据");
            accounts.Disable("mixed_case");
            That(accounts.RegisterNativeAccount("mixed_case", firstDigest) == AccountRegistrationResult.AlreadyExists &&
                repository.Find("mixed_case")!.Disabled && !Login(accounts, "mixed_case", firstDigest),
                "注册不解除禁用也不取得在线owner");
            var contenders = await Task.WhenAll(Task.Run(() => accounts.RegisterNativeAccount("race", firstDigest)),
                Task.Run(() => new AuthenticationService(new AuthenticationRepository(database), 100000).RegisterNativeAccount("RACE", otherDigest)));
            That(contenders.Count(x => x == AccountRegistrationResult.Created) == 1 &&
                contenders.Count(x => x == AccountRegistrationResult.AlreadyExists) == 1 &&
                Login(accounts, "race", firstDigest) != Login(accounts, "race", otherDigest),
                "并发不同凭据注册只有持久化的胜出者能登录");

            int port = FreeWebPort();
            using var stop = new CancellationTokenSource();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = GmWebServer.RunWithRechargeAsync(0, port, new FakeData(Path.Combine(root, "audit.jsonl")), stop.Token,
                options: new ServerOptions { ListenAddress = "127.0.0.2", AdvertisedAddress = "203.0.113.20" },
                started: ready.SetResult, registerAccount: (account, digest) => account == "storagefail"
                    ? throw new IOException("synthetic storage failure") : accounts.RegisterNativeAccount(account, digest));
            try
            {
                await AwaitWebStart(host, ready.Task);
                using var http = WebClient("127.0.0.2", port);
                async Task<int> Post(string body, bool header = true, string contentType = "application/json", string? origin = null)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, GmWebServer.AccountRegistrationRoute);
                    request.Headers.Host = "203.0.113.20:" + port;
                    if (header) request.Headers.Add("X-95-Account-Request", "1");
                    if (origin is not null) request.Headers.Add("Origin", origin);
                    request.Content = new StringContent(body, Encoding.UTF8); request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                    using var response = await http.SendAsync(request);
                    string reply = await response.Content.ReadAsStringAsync();
                    That(!reply.Contains(firstDigest, StringComparison.OrdinalIgnoreCase) && !reply.Contains(otherDigest), "注册响应不回显凭据");
                    return (int)response.StatusCode;
                }
                string Payload(string account) => "{\"account\":\"" + account + "\",\"digest\":\"" + firstDigest + "\"}";
                That(await Post(Payload("webaccount"), header: false) == 403 &&
                    await Post(Payload("webaccount"), origin: "http://evil.invalid") == 403 && repository.Find("webaccount") is null,
                    "缺请求头和异源注册不进入存储");
                That(await Post(Payload("webaccount"), contentType: "text/plain") == 415 &&
                    await Post("{\"account\":\"a\",\"account\":\"b\"}") == 400 &&
                    await Post(Payload("bad name")) == 400, "媒体/重复字段/账号非法按本次请求拒绝");
                That(await Post(Payload("webaccount")) == 201 && await Post(Payload("WEBACCOUNT")) == 409 && Login(accounts,"webaccount",firstDigest),
                    "真实HTTP注册201、重复409且原生登录兼容");
                That(await Post(Payload("storagefail")) == 503 && repository.Find("storagefail") is null &&
                    await Post(Payload("afterfailure")) == 201, "存储失败不报成功，后续正常请求可恢复");
                using var management = await http.GetAsync("/api/accounts");
                That(management.StatusCode == HttpStatusCode.NotFound, "注册入口不开放管理API");
            }
            finally { stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine("PASS explicit native account registration and HTTP boundary");
    }

    static bool Login(AuthenticationService accounts, string account, string digest) =>
        accounts.VerifyOrCreateLogin(account, digest, IPAddress.Loopback, "registration-fixture", TimeSpan.FromMinutes(1)).Succeeded;
}
