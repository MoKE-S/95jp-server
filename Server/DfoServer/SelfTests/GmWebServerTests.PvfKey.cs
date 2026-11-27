using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DfoServer.Application;
using DfoServer.Game.Auth;
using DfoServer.Network.Management;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    public static async Task RunPvfKeyAsync()
    {
        int before = TestCheck.Count;
        const string Address = "203.0.113.20";
        const string SaltEnv = "DFO_PVF_SERVER_SALT";
        const string FallbackEnv = "DFO_PVF_ALLOW_PLAINTEXT";
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string salt = Convert.ToHexString(key);
        string digest = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string other = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string? previousSalt = Environment.GetEnvironmentVariable(SaltEnv);
        string? previousFallback = Environment.GetEnvironmentVariable(FallbackEnv);

        ServerOptions Defaults(params string[] flags) =>
            ServerOptions.Load(ServerCommand.Parse(flags).Options) with { ListenAddress = "127.0.0.2" };
        ServerOptions Enabled(params string[] flags) =>
            Defaults(["--server-ip", Address, "--channel-port", "23100", "--pvf-server-salt", salt, .. flags]);
        using var release = new ManualResetEventSlim();
        var slotsHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<string>();
        int heldCount = 0;
        var body = JsonSerializer.Serialize(new { account = "existing", digest, clientNonce = nonce });
        try
        {
            Environment.SetEnvironmentVariable(SaltEnv, null);
            Environment.SetEnvironmentVariable(FallbackEnv, null);
            var disabled = Defaults();
            var defaults = Enabled();
            var gray = Enabled("--pvf-allow-plaintext", "On");
            That(disabled.GetPvfServerSalt() is null && !disabled.PvfAllowPlaintextFallback, "PVF配置默认关闭");
            That(defaults.GetPvfServerSalt() == salt.ToLowerInvariant() && !defaults.PvfAllowPlaintextFallback,
                "CLI密钥规范化且默认禁用明文回退");
            That(!defaults.ToString().Contains(salt, StringComparison.OrdinalIgnoreCase), "配置格式化不泄露密钥");
            RejectPvfOption(() => Enabled("--pvf-allow-plaintext", "invalid"), "非法CLI明文值被拒");
            RejectPvfOption(() => Defaults("--pvf-server-salt", new string('g', 64)), "非法CLI十六进制被拒");
            Environment.SetEnvironmentVariable(SaltEnv, "invalid");
            RejectPvfOption(() => Defaults(), "非法环境变量密钥被拒");
            That(Defaults("--pvf-server-salt", "").GetPvfServerSalt() is null, "显式空CLI覆盖环境并关闭密钥");
            Environment.SetEnvironmentVariable(FallbackEnv, "invalid");
            RejectPvfOption(() => Defaults("--pvf-server-salt", salt), "非法环境变量明文开关被拒");
            That(Enabled("--pvf-allow-plaintext", "Off") is { PvfAllowPlaintextFallback: false } overrides &&
                overrides.GetPvfServerSalt() == salt.ToLowerInvariant(), "两个CLI参数均优先于环境变量");
            Environment.SetEnvironmentVariable(SaltEnv, salt);
            foreach (string on in new[] { "1", "On", "true" })
            {
                Environment.SetEnvironmentVariable(FallbackEnv, on);
                var env = Defaults();
                That(env.GetPvfServerSalt() == salt.ToLowerInvariant() && env.PvfAllowPlaintextFallback,
                    "环境变量密钥与明文开关合法别名");
            }

            await WithHost(disabled, async (client, _, _) =>
            {
                using var response = await Post(client, "{", "text/plain");
                await AssertReply(response, 404, "not_configured");
            });
            await WithHost(gray, async (client, _, port) =>
            {
                using var response = await Post(client, body, host: $"{Address}:{port}");
                await AssertIssued(response, allowPlaintext: true);
            });
            await WithHost(defaults, async (client, management, port) =>
            {
                using (var response = await Post(management, body, host: "invalid.example"))
                    await AssertReply(response, 404, "not_found");
                foreach (var item in new (string Json, string Media, int Status, string Code)[]
                {
                    (body, "text/plain", 415, "content_type"),
                    (body, "application/vendor+json", 415, "content_type"),
                    ("", "application/json", 413, "body_length"),
                    (new string('x', 1025), "application/json", 413, "body_length"),
                    ("{", "application/json", 400, "invalid_input"),
                    ("{\"account\":\"existing\"}", "application/json", 400, "invalid_input"),
                    (body[..^1] + ",\"extra\":\"value\"}", "application/json", 400, "invalid_input"),
                    (body[..^1] + ",\"account\":\"duplicate\"}", "application/json", 400, "invalid_input"),
                    (JsonSerializer.Serialize(new { account = "existing", digest, clientNonce = 42 }), "application/json", 400, "invalid_input"),
                    (JsonSerializer.Serialize(new { account = "existing", digest, clientNonce = new string('z', 32) }), "application/json", 400, "invalid_input"),
                    (JsonSerializer.Serialize(new { account = "existing", digest, clientNonce = nonce[..31] }), "application/json", 400, "invalid_input"),
                    (JsonSerializer.Serialize(new { account = "bad name", digest, clientNonce = nonce }), "application/json", 400, "invalid_input"),
                    (JsonSerializer.Serialize(new { account = "existing", digest = "invalid", clientNonce = nonce }), "application/json", 400, "invalid_input"),
                    ("{\"account\":[[[[[\"nested\"]]]]]}", "application/json", 400, "invalid_input"),
                    (JsonSerializer.Serialize(new { account = "existing", digest = other, clientNonce = nonce }), "application/json", 401, "invalid_credentials"),
                    (JsonSerializer.Serialize(new { account = "disabled", digest, clientNonce = nonce }), "application/json", 403, "account_disabled"),
                    (JsonSerializer.Serialize(new { account = "storagefail", digest, clientNonce = nonce }), "application/json", 503, "unavailable"),
                })
                {
                    using var response = await Post(client, item.Json, item.Media);
                    await AssertReply(response, item.Status, item.Code);
                }
                using (var response = await Post(client, body, origin: "http://foreign.invalid"))
                    await AssertReply(response, 403, "forbidden");
                using (var response = await Post(client, body, host: "invalid.example"))
                    await AssertReply(response, 403, "forbidden");
                string atLimit = body.PadRight(1024);
                using (var success = await Post(client, atLimit, host: $"{Address}:{port}"))
                    await AssertIssued(success, allowPlaintext: false);

                using (var slow = new TcpClient())
                {
                    await slow.ConnectAsync(IPAddress.Parse("127.0.0.2"), port);
                    var stream = slow.GetStream();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"POST /client/pvf/key HTTP/1.1\r\nHost: 127.0.0.2:{port}\r\nContent-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{{"));
                    using var reader = new StreamReader(stream);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    string? line = await reader.ReadLineAsync(timeout.Token);
                    That(line?.StartsWith("HTTP/1.1 408 ", StringComparison.Ordinal) == true, "正文等待五秒后返回408");
                }

                string held = JsonSerializer.Serialize(new { account = "hold", digest, clientNonce = nonce });
                var first = Post(client, held);
                var second = Post(client, held);
                try
                {
                    await slotsHeld.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    using (var response = await Post(client, body)) await AssertReply(response, 429, "busy");
                    using var existing = new HttpRequestMessage(HttpMethod.Post, "/client/account/verify")
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { account = "existing", digest }), Encoding.UTF8, "application/json")
                    };
                    existing.Headers.Add("X-95-Account-Request", "1");
                    using var verified = await client.SendAsync(existing);
                    using var doc = JsonDocument.Parse(await verified.Content.ReadAsStringAsync());
                    That(verified.StatusCode == HttpStatusCode.OK &&
                        doc.RootElement.EnumerateObject().Count() == 2 &&
                        doc.RootElement.GetProperty("ok").GetBoolean() &&
                        doc.RootElement.GetProperty("code").GetString() == "verified", "PVF并发满时旧核验仍能正常回复两个字段");
                }
                finally
                {
                    release.Set();
                    using var response1 = await first;
                    using var response2 = await second;
                }
                using (var recovered = await Post(client, body)) await AssertIssued(recovered, allowPlaintext: false);
                That(failures.SequenceEqual(new[] { "IOException" }), "验密异常只记录失败类型且后续恢复");
            });

            await WithHost(defaults, async (client, _, _) =>
            {
                using var response = await Post(client, body);
                await AssertReply(response, 404, "not_found");
            }, sharedPort: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SaltEnv, previousSalt);
            Environment.SetEnvironmentVariable(FallbackEnv, previousFallback);
            CryptographicOperations.ZeroMemory(key);
        }

        Console.WriteLine($"PASS {TestCheck.Count - before} PVF key endpoint assertions");

        async Task AssertReply(HttpResponseMessage response, int status, string code)
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            That((int)response.StatusCode == status && root.EnumerateObject().Count() == 2 &&
                !root.GetProperty("ok").GetBoolean() && root.GetProperty("code").GetString() == code,
                $"PVF HTTP {status} {code}");
        }

        async Task AssertIssued(HttpResponseMessage response, bool allowPlaintext)
        {
            using var independent = new HMACSHA256(key);
            string expected = Convert.ToHexStringLower(independent.ComputeHash(
                Encoding.UTF8.GetBytes($"Dfo95-Server-Bind-v1|203.0.113.20:23100|{nonce.ToLowerInvariant()}")));
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            That(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true &&
                response.Headers.Pragma.Any(value => value.Name == "no-cache") &&
                root.EnumerateObject().Count() == 6 && root.GetProperty("ok").GetBoolean() &&
                root.GetProperty("code").GetString() == "issued" && root.GetProperty("keyVersion").GetInt32() == 1 &&
                root.GetProperty("serverSalt").GetString() == salt.ToLowerInvariant() &&
                root.GetProperty("allowPlaintextFallback").GetBoolean() == allowPlaintext &&
                root.GetProperty("serverBinding").GetString() == expected, "PVF成功六字段、缓存策略和独立HMAC");
        }

        async Task WithHost(ServerOptions options, Func<HttpClient, HttpClient, int, Task> check, bool sharedPort = false)
        {
            int clientPort = FreeWebPort(), managementPort = sharedPort ? clientPort : FreeWebPort();
            while (!sharedPort && managementPort == clientPort) managementPort = FreeWebPort();
            using var stop = new CancellationTokenSource();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = GmWebServer.RunWithRechargeAsync(managementPort, clientPort,
                new FakeData(Path.Combine(Path.GetTempPath(), $"pvf-key-{Guid.NewGuid():N}.jsonl")),
                stop.Token, options: options, started: ready.SetResult, verifyAccount: Verify,
                verificationFailure: failures.Add);
            try
            {
                await AwaitWebStart(host, ready.Task);
                That(await ready.Task, "测试客户端监听已绑定");
                using var client = WebClient("127.0.0.2", clientPort);
                using var management = WebClient("127.0.0.2", managementPort);
                await check(client, management, clientPort);
            }
            finally
            {
                stop.Cancel();
                await host.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        AuthenticationFailure Verify(string account, string value)
        {
            if (account == "storagefail") throw new IOException("fixture " + new string('x', 32));
            if (account == "hold")
            {
                if (Interlocked.Increment(ref heldCount) == 2) slotsHeld.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            if (account == "disabled") return AuthenticationFailure.AccountDisabled;
            return (account is "existing" or "hold") && value == digest
                ? AuthenticationFailure.None : AuthenticationFailure.InvalidCredentials;
        }
    }

    static async Task<HttpResponseMessage> Post(HttpClient client, string json, string media = "application/json",
        string? host = null, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/client/pvf/key")
        {
            Content = new StringContent(json, Encoding.UTF8, media)
        };
        if (host is not null) request.Headers.Host = host;
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await client.SendAsync(request);
    }

    static void RejectPvfOption(Func<ServerOptions> load, string label)
    {
        bool rejected = false;
        try { _ = load(); }
        catch (InvalidDataException error)
        {
            rejected = !error.Message.Contains("invalid", StringComparison.OrdinalIgnoreCase) &&
                !error.Message.Contains(new string('g', 64), StringComparison.Ordinal);
        }
        That(rejected, label);
    }
}
