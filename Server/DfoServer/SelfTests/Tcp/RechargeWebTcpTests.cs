using System.Text;
using System.Text.Json;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// 同一隔离游戏夹具闭合帧、内置HTTP、GM用例和真实SQLite；不需要Python或实际玩家库。
internal static class RechargeWebTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source,
            Path.Combine(root, "recharge-web"), resources: resources);
        using (var occupied = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, fixture.Options.RechargeWebPort))
        {
            occupied.Start();
            await fixture.StartAsync();
            using (var login = Open(fixture, "web-port-busy"))
            {
                login.Send(3, [1]);
                login.Expect(1, 3, [1]);
            }
            using var ready = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Options.LogDirectory, "ready.json")));
            That(ready.RootElement.GetProperty("RechargeWebPort").GetInt32() == 0 &&
                ready.RootElement.GetProperty("ConfiguredRechargeWebPort").GetInt32() == fixture.Options.RechargeWebPort,
                "HTTP端口占用时游戏仍完成就绪和真实登录，ready不虚报网页已监听");
            await fixture.StopAsync();
            That(File.ReadAllText(Path.Combine(fixture.Options.LogDirectory, "server.jsonl")).Contains("client_web_failed"),
                "HTTP端口占用留下明确告警，停服后核对完整日志");
        }
        await fixture.StartAsync("web-available");
        using var peer = Open(fixture, "pay-native");
        peer.Create("PayFirst");
        peer.Create("PayHero");
        peer.Select(1);
        var ticket = Ticket();
        int port = fixture.Options.RechargeWebPort;
        That(fixture.Options.GmPort == 0 && fixture.Options.GmWebPort == 0, "关闭GM仍保留客户端HTTP，不恢复公开加值");
        using (var http = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) })
        {
            const string page = "/comm-htdocs/pay/client/dnf/";
            using (var welcome = await http.GetAsync("/client/includeImg.htm"))
                That(welcome.IsSuccessStatusCode && welcome.Headers.Location is null &&
                    (await welcome.Content.ReadAsStringAsync()).Contains("banner_top.jpg"), "停用充值不影响客户端宣传页");
            foreach (string path in new[] { page, page + "index.html", page + "diamond/", page + "diamond/index.html" })
                using (var response = await http.GetAsync(path))
                    That(response.StatusCode == System.Net.HttpStatusCode.NotFound, "原点券和黑钻页面均已退出：" + path);
            string before = fixture.Snapshot();
            foreach (var (path, body) in new (string, object)[]
            {
                ("status", new { ticket = ticket.Token, ticketKey = ticket.Key }),
                ("recharge", new { ticket = ticket.Token, ticketKey = ticket.Key, kind = "cera", amount = 1000 }),
                ("recharge", new { ticket = ticket.Token, ticketKey = ticket.Key, kind = "black-diamond", amount = 30 }),
                ("recharge", new { account = "10000", kind = "cera", amount = 1000 })
            })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, page + "api/" + path)
                { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
                request.Headers.Add("X-Recharge-Request", "1");
                request.Headers.Add("X-GM-Request", "1");
                using var response = await http.SendAsync(request);
                That(response.StatusCode == System.Net.HttpStatusCode.NotFound,
                    "有效票据和两类请求头也不能恢复公开点券/黑钻入口：" + path);
            }
            peer.Send(63);
            peer.Expect(0, 53, [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            peer.Barrier();
            That(fixture.Snapshot() == before, "公开加值拒绝及原生关窗余额读取不修改钱包、黑钻或其它存档");
            peer.Send(7); peer.Batch((1, 7), (0, 2));
            That(fixture.Query("PRAGMA integrity_check") is [["ok"]], "退出旧网页后主连接仍可返回选角，数据库完整");
        }
        (string Token, uint Key) Ticket()
        {
            peer.Send(65);
            byte[] body = peer.Expect(1, 65).Body;
            int length = checked((int)U32(body, 1));
            That(body[0] == 1 && length is > 0 and < 64 && body.Length == 9 + length,
                "真实CMD65回复完整帧及长度合同，不使用通用成功字节");
            return (Encoding.ASCII.GetString(body, 5, length), U32(body, 5 + length));
        }

    }
}
