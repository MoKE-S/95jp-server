using System.Net;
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
    public static async Task RunPlayerPasswordAsync()
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "player-password-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string first = "11111111111111111111111111111111", next = "22222222222222222222222222222222";
        var repository = new AuthenticationRepository(Path.Combine(root, "game.db"));
        var store = new PasswordStore(repository);
        var accounts = new AuthenticationService(store, 100000);
        var owners = new AccountOwners();
        try
        {
            accounts.RegisterNativeAccount("player", first);
            var original = repository.Find("player")!;
            That(accounts.ChangeNativePassword(owners, "player", next, next) == PlayerPasswordChangeStatus.InvalidCredentials &&
                repository.Find("player")!.Revision == original.Revision, "错误原密码不提交");
            That(accounts.ChangeNativePassword(owners, "missing", first, next) == PlayerPasswordChangeStatus.InvalidCredentials &&
                repository.Find("missing") is null, "改密不创建未知账号");
            That(accounts.ChangeNativePassword(owners, "bad name", first, next) == PlayerPasswordChangeStatus.InvalidCredentials &&
                accounts.ChangeNativePassword(owners, "player", first, "plain") == PlayerPasswordChangeStatus.InvalidCredentials, "非法改密输入不提交");
            int disconnects = 0;
            using (var owner = owners.Acquire("player", () => disconnects++))
                That(accounts.ChangeNativePassword(owners, "player", first, next) == PlayerPasswordChangeStatus.Online &&
                    owner.Execute(() => true) && disconnects == 0, "在线拒绝不接管或踢掉原owner");
            accounts.Disable("player");
            That(accounts.ChangeNativePassword(owners, "player", first, next) == PlayerPasswordChangeStatus.Disabled, "改密不解除禁用");
            accounts.Enable("player");
            var current = repository.Find("player")!;
            That(accounts.ChangeNativePassword(owners, "PLAYER", first.ToUpperInvariant(), next.ToUpperInvariant()) == PlayerPasswordChangeStatus.Changed &&
                repository.Find("player")!.Revision == current.Revision + 1 &&
                accounts.VerifyNativeCredentials("player", first) == AuthenticationFailure.InvalidCredentials &&
                accounts.VerifyNativeCredentials("player", next) == AuthenticationFailure.None, "正确改密提交一次且新旧凭据立即切换");
            accounts.RegisterNativeAccount("cas", first); accounts.RegisterNativeAccount("winner", next);
            store.BeforeUpdate = () => repository.ChangePassword("cas", repository.Find("winner")!.Password);
            That(accounts.ChangeNativePassword(owners, "cas", first, first) == PlayerPasswordChangeStatus.Conflict &&
                accounts.VerifyNativeCredentials("cas", next) == AuthenticationFailure.None, "旧快照不能覆盖后来者密码");
            store.BeforeUpdate = () => throw new IOException("synthetic storage failure");
            bool rejected = false;
            try { accounts.ChangeNativePassword(owners, "player", next, first); } catch (IOException) { rejected = true; }
            That(rejected && accounts.VerifyNativeCredentials("player", next) == AuthenticationFailure.None, "存储失败不伪造改密成功");
            That(accounts.ChangeNativePassword(owners, "player", next, first) == PlayerPasswordChangeStatus.Changed, "存储恢复后可再次改密");
            accounts.RegisterNativeAccount("race", first);
            using (var barrier = new Barrier(2))
            {
                store.AfterRead = () => barrier.SignalAndWait(TimeSpan.FromSeconds(8));
                var racing = await Task.WhenAll(Task.Run(() => accounts.ChangeNativePassword(owners, "race", first, next)),
                    Task.Run(() => accounts.ChangeNativePassword(owners, "race", first, first)));
                store.AfterRead = null;
                That(racing.Count(x => x == PlayerPasswordChangeStatus.Changed) == 1 &&
                    racing.All(x => x is PlayerPasswordChangeStatus.Changed or PlayerPasswordChangeStatus.Online or PlayerPasswordChangeStatus.Conflict),
                    "同原快照并发改密只提交一个结果");
            }
            int port = FreeWebPort();
            using var stop = new CancellationTokenSource();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failures = new List<string>();
            var host = GmWebServer.RunWithRechargeAsync(0, port, new FakeData(Path.Combine(root, "audit.jsonl")), stop.Token,
                options: new ServerOptions { ListenAddress = "127.0.0.2", AdvertisedAddress = "203.0.113.20" }, started: ready.SetResult,
                changePassword: (account, old, value) => accounts.ChangeNativePassword(owners, account, old, value),
                passwordChangeFailure: failures.Add);
            try
            {
                await AwaitWebStart(host, ready.Task);
                using var http = WebClient("127.0.0.2", port);
                async Task<(int Status, string Code)> Post(string old, string value, bool header = true, string? raw = null)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, GmWebServer.PlayerPasswordRoute);
                    request.Headers.Host = "203.0.113.20:" + port;
                    if (header) request.Headers.Add("X-95-Account-Request", "1");
                    request.Content = new StringContent(raw ?? JsonSerializer.Serialize(new { account = "player", currentDigest = old, newDigest = value }), Encoding.UTF8, "application/json");
                    using var response = await http.SendAsync(request);
                    string body = await response.Content.ReadAsStringAsync();
                    That(!body.Contains(first) && !body.Contains(next), "改密响应不回显任何凭据");
                    if (response.Content.Headers.ContentType?.MediaType != "application/json") return ((int)response.StatusCode, "");
                    using var doc = JsonDocument.Parse(body); return ((int)response.StatusCode, doc.RootElement.GetProperty("code").GetString()!);
                }
                That(await Post(first, next, header: false) == (403, "") && (await Post(first, next, raw: "{}")).Status == 400, "玩家改密保留公开头与字段边界");
                That(await Post(next, first) == (401, "invalid_credentials"), "HTTP原密码错误明确拒绝");
                using (var owner = owners.Acquire("player", () => { }))
                    That(await Post(first, next) == (409, "account_online") && owner.Execute(() => true), "HTTP在线改密拒绝且owner保持");
                store.BeforeUpdate = () => throw new IOException("synthetic");
                That(await Post(first, next) == (503, "result_unconfirmed") && failures.SequenceEqual(new[] { "IOException" }), "HTTP存储异常只记录类型");
                That(await Post(first, next) == (200, "password_changed") && await Post(first, next) == (401, "invalid_credentials") &&
                    accounts.VerifyNativeCredentials("player", next) == AuthenticationFailure.None, "HTTP成功改密后旧密码失效且可用新密码");
            }
            finally { stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine($"PASS {TestCheck.Count - before} player password-change assertions");
    }

    private sealed class PasswordStore(IAccountCredentialStore inner) : IAccountCredentialStore
    {
        public Action? BeforeUpdate;
        public Action? AfterRead;
        public AccountCredential? Find(string account) { var value = inner.Find(account); AfterRead?.Invoke(); return value; }
        public bool TryCreate(string account, PasswordCredential password) => inner.TryCreate(account, password);
        public bool ChangePassword(string account, PasswordCredential password) => inner.ChangePassword(account, password);
        public bool SetDisabled(string account, bool disabled) => inner.SetDisabled(account, disabled);
        public AccountCredentialState? TryUpdate(string account, long revision, PasswordCredential? password, bool? disabled)
        {
            var hook = BeforeUpdate; BeforeUpdate = null; hook?.Invoke();
            return inner.TryUpdate(account, revision, password, disabled);
        }
    }
}
