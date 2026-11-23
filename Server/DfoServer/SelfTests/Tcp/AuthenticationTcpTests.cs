using DfoServer.Game.Auth;
using DfoServer.Game.Accounts;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class AuthenticationTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "authentication"), resources: resources);
        await fixture.StartAsync();
        var credentials = new AuthenticationRepository(fixture.Database);
        var auth = new AuthenticationService(credentials);
        var owners = new AccountOwners();
        var management = new GmAccountManagement(credentials, owners);
        const string retired = "retire-test";
        auth.Create(retired, NativeLoginWire.Digest);
        var pending = auth.Verify(retired, NativeLoginWire.Digest, System.Net.IPAddress.Loopback, "test", TimeSpan.FromMinutes(1)).Identity!;
        That(auth.StillValid(pending), "账号当前的认证代次仍有效");
        using (owners.Acquire(retired, () => { }))
            Reject<InvalidOperationException>(() => management.Write("delete", retired, null, pending.AuthGeneration, null), "拒绝注销在线账号");
        Reject<InvalidOperationException>(() => management.Write("delete", retired, null, pending.AuthGeneration + 1, null), "拒绝过时的注销请求");
        management.Write("delete", retired, null, pending.AuthGeneration, null);
        That(!auth.StillValid(pending) && credentials.Find(retired) is { Disabled: true } &&
            !credentials.SetDisabled(retired, false) && !credentials.ChangePassword(retired, auth.CreateCredential(NativeLoginWire.Digest)),
            "已注销身份使暂存认证失效且禁止恢复或更改凭据");
        That(!credentials.TryCreate(retired, auth.CreateCredential(NativeLoginWire.Digest)) &&
            new GmAccountDirectory(fixture.Database).ListAccounts().All(row => row.Account != retired),
            "注销后身份保留且不出现在活动账号目录");
        using (var rejected = new TcpPeer(fixture.Options.GamePort))
        {
            rejected.Expect(0, 1);
            rejected.Send(1562, NativeLoginWire.Precheck(retired));
            rejected.Expect(1, 1562, [1]);
            rejected.Send(1, NativeLoginWire.Login(retired, NativeLoginWire.Digest));
            rejected.Closed();
        }
        foreach (ushort opcode in new ushort[] { 171, 1, 4 })
        {
            using var rejected = new TcpPeer(fixture.Options.GamePort);
            rejected.Expect(0, 1);
            rejected.Send(opcode, new byte[39]);
            rejected.Closed();
        }
        using (var rejected = new TcpPeer(fixture.Options.GamePort))
        {
            rejected.Expect(0, 1);
            rejected.Send(1562, NativeLoginWire.Precheck("10000"));
            rejected.Expect(1, 1562, [1]);
            rejected.Send(1, NativeLoginWire.Login("10000", NativeLoginWire.WrongDigest));
            rejected.Closed();
        }
        using (var developer = TcpPeer.Open(fixture))
        {
            developer.Create("开发账号");
            developer.Select();
            developer.Barrier();
            That(fixture.Snapshot("SELECT DISTINCT account FROM characters") == "[[\"10000\"]]", "development characters belong to authenticated account 10000");
            developer.Send(3, [1]);
            developer.Expect(1, 3, [1]);
            developer.Closed();
        }
        using (var resumed = TcpPeer.Open(fixture))
        {
            resumed.Select();
            resumed.Barrier();
        }
        var development = credentials.Find(LoginCredentials.DevelopmentAccount)!;
        Reject<InvalidOperationException>(() => management.Write("delete", LoginCredentials.DevelopmentAccount, null,
            development.Revision, null), "有角色的离线账号禁止注销");
        await fixture.StopAsync();
        await fixture.StartAsync("restarted");
        using (var restarted = TcpPeer.Open(fixture, "10000", LoginCredentials.DevelopmentDigest))
        {
            restarted.Select();
            restarted.Barrier();
        }
        Console.WriteLine("PASS native-only authentication, development credentials, reconnect and restart");
    }
}
