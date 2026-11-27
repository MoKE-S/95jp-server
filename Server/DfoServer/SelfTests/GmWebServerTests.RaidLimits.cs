using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DfoServer.Game.Raids;
using DfoServer.Infrastructure;
using DfoServer.Network.Management;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    internal static async Task RunRaidLimitsAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var settings = new RaidLimitSettings();
        var configuration = new RaidLimitConfiguration(directory, settings, true); configuration.Reload();
        var data = new FakeData(Path.Combine(directory, "gm-audit.jsonl")) { RaidLimits = configuration };
        int port; using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        using var stop = new CancellationTokenSource();
        var server = GmWebServer.RunAsync(port, data, stop.Token, options: new ServerOptions { GmWebPort = port });
        try
        {
            using var http = new HttpClient { BaseAddress = new($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) };
            JsonElement initial = default;
            for (int retry = 0; retry < 30; retry++)
            {
                try { initial = await http.GetFromJsonAsync<JsonElement>("/api/configurations/raid-limits"); break; }
                catch (HttpRequestException) { await Task.Delay(30); }
            }
            var state = initial.GetProperty("data");
            That(initial.GetProperty("ok").GetBoolean() && state.GetProperty("configuration").GetProperty("EvildomWar").GetBoolean(),
                "真实HTTP读取保留六项DTO字段大小写及魔界启动回退");
            async Task<HttpStatusCode> Save(long expected)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/configurations/raid-limits")
                { Content = JsonContent.Create(new { expectedRevision = expected, configuration = JsonSerializer.SerializeToElement(new RaidLimitSnapshot(Anton: true)), confirm = true }) };
                request.Headers.Add("X-GM-Request", "1"); using var response = await http.SendAsync(request);
                return response.StatusCode;
            }
            long revision = state.GetProperty("revision").GetInt64();
            That(await Save(revision) == HttpStatusCode.OK && settings.Current == new RaidLimitSnapshot(Anton: true), "真实HTTP保存后立即热发布");
            That(await Save(revision) == HttpStatusCode.Conflict, "真实HTTP旧CAS返回409");
            var audit = data.Audit.Recent(10);
            That(audit.Length == 2 && audit.Count(v => v.Ok) == 1 && audit.All(v => v.Action == "configuration" && v.Target == "raid-limits"),
                "真实HTTP成功和CAS失败均写原gm-audit规范");
        }
        finally { stop.Cancel(); await server; }
    }
}
