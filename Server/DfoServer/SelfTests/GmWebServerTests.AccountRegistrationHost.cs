using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Auth;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    public static async Task RunAccountRegistrationHostAsync(string hostExecutable)
    {
        string root = Path.Combine(Path.GetTempPath(), "account-host-registration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var accounts = new AuthenticationService(new AuthenticationRepository(Path.Combine(root, "game.db")), 100000);
        int port = FreeWebPort();
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var entered = new CountdownEvent(2); using var release = new ManualResetEventSlim();
        var host = GmWebServer.RunWithRechargeAsync(0, port, new FakeData(Path.Combine(root, "audit.jsonl")), stop.Token,
            options: new ServerOptions { ListenAddress = "127.0.0.1" }, started: ready.SetResult,
            registerAccount: (account, digest) =>
            {
                if (account.StartsWith("busy", StringComparison.Ordinal)) { entered.Signal(); release.Wait(); }
                return accounts.RegisterNativeAccount(account, digest);
            });
        try
        {
            await AwaitWebStart(host, ready.Task);
            string policy = Path.Combine(root, "policy.json");
            File.WriteAllText(policy, JsonSerializer.Serialize(new { clientRoot = Path.Combine(root, "client"), workspaceId = "registration-host-test", binarySha256 = new Dictionary<string,string>(), displayNpks = Array.Empty<string>() }));
            var profile = new { clientDirectory = Path.Combine(root, "client"), gameHost = "127.0.0.1", directoryPort = 23100, nativePort = 23120, webPort = port, geometryUri = $"http://127.0.0.1:{port}/client/displaycompat-world" };
            const string password = "registration-fixture-private";
            var input = new[] {
                JsonSerializer.Serialize(new { id=1, method="register", args=new { profile, account="host_registered", password, confirmation=password } }),
                JsonSerializer.Serialize(new { id=2, method="register", args=new { profile, account="host_registered", password, confirmation=password } }),
                JsonSerializer.Serialize(new { id=3, method="state" }), JsonSerializer.Serialize(new { id=4, method="shutdown" }) };
            var start = new ProcessStartInfo(hostExecutable) { WorkingDirectory = Path.GetDirectoryName(hostExecutable)!, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            start.ArgumentList.Add("--policy"); start.ArgumentList.Add(policy);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(string.Join('\n', input)); await process.StandardInput.FlushAsync(); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            string text = await output, diagnostics = await errors;
            var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => JsonDocument.Parse(x)).ToArray();
            try
            {
                That(process.ExitCode == 0 && rows.Length == 4 && rows[0].RootElement.GetProperty("ok").GetBoolean() &&
                    rows[0].RootElement.GetProperty("result").GetProperty("created").GetBoolean() &&
                    rows[1].RootElement.GetProperty("errorCode").GetString() == "account_exists" &&
                    !rows[2].RootElement.GetProperty("result").GetProperty("hasOwnedSession").GetBoolean(),
                    "真实Host私有RPC到Kestrel/SQLite注册成功、重复恢复且不创建游戏会话");
                string digest = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
                That(!text.Contains(password) && !diagnostics.Contains(password) && !text.Contains(digest) && !diagnostics.Contains(digest) &&
                    Login(accounts, "host_registered", digest), "真实注册链凭据不回显，已存账号可沿原生登录验证");
            }
            finally { foreach (var row in rows) row.Dispose(); }

            using var client = WebClient("127.0.0.1", port);
            async Task<HttpResponseMessage> Busy(string account)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, GmWebServer.AccountRegistrationRoute)
                    { Content = JsonContent.Create(new { account, digest = "00000000000000000000000000000000" }) };
                request.Headers.Add("X-95-Account-Request", "1");
                // 显式固定长度，匹配生产Host对有界正文的合同。
                await request.Content.LoadIntoBufferAsync();
                return await client.SendAsync(request);
            }
            var first = Busy("busyfirst"); var second = Busy("busysecond");
            try
            {
                That(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))), "两个注册请求到达派生门禁");
                using var crowded = await Busy("third");
                That((int)crowded.StatusCode == 429 && new AuthenticationRepository(Path.Combine(root,"game.db")).Find("third") is null,
                    "两个在途注册时只拒绝当前超额请求，不写账号");
            }
            finally { release.Set(); using var firstReply = await first; using var secondReply = await second; }
            using var recovered = await Busy("third");
            That((int)recovered.StatusCode == 201, "注册繁忙恢复后同一账号可正常注册");
        }
        finally
        {
            release.Set(); stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); TestFiles.DeleteDirectory(root, true);
        }
        Console.WriteLine("PASS actual launcher Host + Kestrel + SQLite registration and busy recovery");
    }
}
