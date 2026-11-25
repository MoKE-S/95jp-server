// 定级：一级（隔离MariaDB事务/请求身份与真实HTTP）。所有数据仅归显式本机合成schema。
using System.Collections.Immutable;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DfoServer.Development;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace DfoServer;
internal static class GmMailRewardTests
{
    sealed record Fixture(string Purpose, string ConnectionString, string Mode, string Root);
    internal static async Task RunAsync(string file)
    {
        var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(file)) ?? throw new InvalidDataException("Missing fixture");
        var settings = new MySqlConnectionStringBuilder(fixture.ConnectionString);
        if (fixture.Purpose != "isolated-gm95-stage1" || settings.Server != "127.0.0.1" || settings.Port < 20000 ||
            !settings.Database.StartsWith("r95_progress_gmstage1_", StringComparison.Ordinal) ||
            !Path.GetFullPath(fixture.Root).StartsWith("E:\\runtime\\gm95-stage1-20261125\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Explicit local isolated fixture required");
        Directory.CreateDirectory(fixture.Root);
        if (fixture.Mode == "prepare") { Prepare(settings); return; }
        if (fixture.Mode == "http-only") { await GmWebServerTests.RunAsync(); return; }
        var storage = new MariaDbAccountDatabase(fixture.ConnectionString, runtime: true);
        using var writer = storage.AcquireRuntimeWriterLease();
        var repository = new CharacterRepository(storage);
        var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000);
        var owners = new AccountOwners();
        if (new AuthenticationRepository(storage).Find("awardtest") is null) auth.Create("awardtest", "synthetic-test-only");
        ushort characterId;
        var found = new GmAccountDirectory(storage).ResolveCharacter(null, "awardtest", "AwardHero");
        if (found is not null) characterId = checked((ushort)found.Id);
        else using (var owner = owners.Acquire("awardtest", static () => { }))
            characterId = repository.Create(owner, new("AwardHero", new(1, 0, 10, 20), null) { Level = 95, Inventory = new([]) }).Id;
        using var pvf = PvfLib.PvfArchive.OpenBytes(PvfLib.Tests.ArchiveFixture.Create(false,
            ("equipment/one.equ", 3, System.Text.Encoding.Unicode.GetBytes("[usable first growtype]\n0\n[/usable first growtype]")),
            ("equipment/two.equ", 3, System.Text.Encoding.Unicode.GetBytes("[usable first growtype]\n0\n[/usable first growtype]"))));
        var items = new ItemCatalog(pvf, new Dictionary<int, string> { [51001] = "one.equ", [51002] = "two.equ" },
            new Dictionary<int, string> { [51000] = "material.stk" }, 0);
        items.PrefillTemplates(new Dictionary<int, ItemTemplate> {
            [51000] = new(51000, ItemKind.Material, 0, 1, 0, 999, 0, 2, 1, "[free]", 1, 0, "材料"),
            [51001] = new(51001, ItemKind.Equipment, 12, 1, 0, 1, 0, 2, 1, "[sealing]", 1, 0, "武器") { PartSetIds = [99] },
            [51002] = new(51002, ItemKind.Equipment, 0, 1, 0, 1, 0, 2, 1, "[free]", 1, 0, "帽子") { PartSetIds = [99] }
        });
        var limits = new GoldLimitCatalog("[gold limit from level]\n0 1000000000\n[/gold limit from level]");
        var mailbox = new MailboxService(repository, items, limits, new EpicPieceCatalog("[piece list]\n50000 50001\n[/piece list]"));
        MailRewardService MakeService() => new(repository, mailbox, request => DevelopmentGm.PrepareMailReward(request, mailbox, items, limits, DateTimeOffset.UtcNow));
        var service = MakeService();
        if (fixture.Mode == "serve") { await ServeFixture(fixture, service, characterId); return; }
        int checks = 0;
        void Check(bool value, string message) { checks++; TestCheck.That(value, message); }
        MailRewardRequest Request(string kind = "item") => new("gm", Guid.NewGuid().ToString("N"), "awardtest", "AwardHero", characterId,
            kind, ItemId: kind == "item" ? 51000 : 0, Count: kind == "item" ? 5 : 1, Gold: kind == "gold" ? 50 : 0);
        long Scalar(string sql)
        {
            using var db = storage.Open(); using var query = db.CreateCommand(); query.CommandText = sql;
            return Convert.ToInt64(query.ExecuteScalar());
        }
        void Reject(Action action, string message)
        {
            bool refused = false; try { action(); } catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or DbException) { refused = true; }
            Check(refused, message);
        }
        var request = Request(); var first = service.Deliver(request); var again = service.Deliver(request);
        Check(first.MailIds.Length == 1 && first.MailIds.SequenceEqual(again.MailIds) && again.Replayed && !first.Replayed, "同号同载荷重放原mailId");
        Check(Scalar("SELECT COUNT(*) FROM mailbox_messages") == 1 && Scalar("SELECT COUNT(*) FROM __r95_mail_rewards") == 1, "回放不增加邮件/回执");
        Reject(() => service.Deliver(request with { Count = 6 }), "同号异载荷拒绝");
        Reject(() => service.Deliver(request with { CharacterId = characterId + 1 }), "同号改目标拒绝");
        Reject(() => service.Deliver(request with { RequestId = Guid.NewGuid().ToString("N"), CharacterId = characterId + 1 }), "新号错目标零发放");
        var concurrent = Request();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => MakeService().Deliver(concurrent))));
        Check(results.Select(r => r.MailIds[0]).Distinct().Count() == 1 && results.Count(r => !r.Replayed) == 1, "八并发同号仅一次真实投递");
        Check(Scalar("SELECT COUNT(*) FROM mailbox_messages") == 2, "并发未增加第二封");
        var gold = service.Deliver(Request("gold")); Check(gold.MailIds.Length == 1, "金币邮件真实提交");
        var setRequest = Request("set") with { SetIndex = 99, Members = [51002, 51001] };
        var set = service.Deliver(setRequest); Check(service.Deliver(setRequest with { Members = [51001, 51002] }).MailIds.SequenceEqual(set.MailIds), "套装成员规范化重放");
        var enhanced = Request() with { ItemId = 51001, Count = 1, Upgrade = 12, Refine = 8, Amp = "amp:1:123", Quality = 100, Unseal = true };
        var equip = service.Deliver(enhanced);
        using (var owner = owners.Acquire("awardtest", static () => { }))
        {
            var actual = repository.LoadMailbox(owner, characterId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Entries.Single(m => m.Id == equip.MailIds[0]).Attachments[0].Item;
            Check(actual.Core.Upgrade == 12 && actual.Core.GenuineUpgrade == 8 && actual.Core.AmplifyValue == 123 && actual.Core.SealFlag == 0, "真实planner保留强化锻造增幅解封");
        }
        var failed = Request(); long mailsBefore = Scalar("SELECT COUNT(*) FROM mailbox_messages"), itemsBefore = Scalar("SELECT COUNT(*) FROM character_inventory_items");
        using (var db = storage.Open())
        {
            using var q = db.CreateCommand(); q.CommandText = "CREATE TRIGGER gmstage1_receipt_fail BEFORE UPDATE ON __r95_mail_rewards FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='isolated receipt failure'"; q.ExecuteNonQuery();
        }
        try { Reject(() => service.Deliver(failed), "回执末段故障整笔回滚"); }
        finally { using var db = storage.Open(); using var q = db.CreateCommand(); q.CommandText = "DROP TRIGGER gmstage1_receipt_fail"; q.ExecuteNonQuery(); }
        Check(Scalar("SELECT COUNT(*) FROM mailbox_messages") == mailsBefore && Scalar("SELECT COUNT(*) FROM character_inventory_items") == itemsBefore && service.Read("gm", failed.RequestId) is null,
            "晚期失败回滚邮件/托管UID/回执");
        Check(!service.Deliver(failed).Replayed, "普通拒绝恢复后同号可重新正常提交");
        var cdk = Request() with { Source = "cdk" };
        var planned = DevelopmentGm.PrepareMailReward(cdk.Normalize(), mailbox, items, limits, DateTimeOffset.UtcNow);
        using (var db = storage.Open())
        {
            using var tx = db.BeginTransaction();
            var receipt = CharacterRepository.CommitMailRewardInTransaction(db, tx, cdk, planned);
            Check(receipt.MailIds.Length == 1, "内嵌CDK入口参加调用方事务");
            tx.Rollback();
        }
        Check(service.Read("cdk", cdk.RequestId) is null, "调用方资格回滚同时撤回发奖");
        Check(service.Deliver(cdk).Source == "cdk", "内嵌来源域可独立提交");
        var noReplan = new MailRewardService(repository, mailbox, _ => throw new InvalidOperationException("Replay must not replan"));
        Check(noReplan.Deliver(request).MailIds.SequenceEqual(first.MailIds), "已提交重放不再生成随机属性或到期时间");
        var otherSource = service.Deliver(request with { Source = "cdk", Count = 7 });
        Check(otherSource.Source == "cdk" && !otherSource.MailIds.SequenceEqual(first.MailIds), "相同请求号在GM/CDK来源域独立");
        var reopened = new CharacterRepository(new MariaDbAccountDatabase(fixture.ConnectionString));
        Check(reopened.ReadMailReward("gm", request.RequestId)!.MailIds.SequenceEqual(first.MailIds), "新仓储/连接重开回执不丢");
        var commands = new GmStructuredCharacterManagement(repository, owners, null, TimeProvider.System);
        Reject(() => commands.Write("gold-card", "awardtest", "AwardHero", characterId + 1, 1), "窄用例在owner内复核角色ID");
        using (var owner = owners.Acquire("awardtest", static () => { }))
            Reject(() => commands.Write("gold-card", "awardtest", "AwardHero", characterId, 1), "窄用例不接管在线/在途账号owner");
        Check(commands.Write("gold-card", "awardtest", "AwardHero", characterId, 1) is not null, "释放owner后礼遇可恢复提交");
        Check(commands.Write("contract", "awardtest", "AwardHero", characterId, 0) is not null, "契约窄用例复用进度提交");
        await HttpContract(fixture, service, characterId, Check);
        Check(!Directory.EnumerateFiles(fixture.Root, "*.db", SearchOption.AllDirectories).Any(), "无玩家SQLite影子文件");
        Console.WriteLine(JsonSerializer.Serialize(new { state = "gm_mail_rewards_passed", checks, provider = "MariaDB", physical = storage.PhysicalRevision,
            schema = settings.Database, playerData = false }));
    }
    static void Prepare(MySqlConnectionStringBuilder settings)
    {
        string schema = settings.Database; settings.Database = "";
        using var db = new MySqlConnection(settings.ConnectionString); db.Open(); using var q = db.CreateCommand();
        q.CommandText = "CREATE DATABASE \x60" + schema + "\x60"; q.ExecuteNonQuery(); db.ChangeDatabase(schema);
        foreach (string ddl in GameSchema219.Tables.Where(s => s != MailRewardSchema.MariaDdl)) { q.CommandText = ddl; try { q.ExecuteNonQuery(); } catch (DbException error) { throw new InvalidDataException("Synthetic schema DDL failed: " + ddl, error); } }
        foreach (string ddl in new[] { AccountSchemaDefinition.CreateMetadata, AccountSchemaDefinition.CreateRuntimeFence }) { q.CommandText = ddl; q.ExecuteNonQuery(); }
        q.CommandText = "INSERT INTO __r95_runtime_writer VALUES(1)"; q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO __r95_account_schema VALUES(1,14,219,@scope,'progress_verified',@source,@mapping)";
        q.Parameters.AddWithValue("@scope", RemainingGameSchema.Scope); q.Parameters.AddWithValue("@source", new string('0', 64));
        q.Parameters.AddWithValue("@mapping", GameSchema219.PreviousMappingSha256); q.ExecuteNonQuery();
        Console.WriteLine(JsonSerializer.Serialize(new { state = "isolated_219_14_prepared", schema }));
    }
    static async Task ServeFixture(Fixture fixture, MailRewardService awards, ushort id)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var host = GmWebServer.RunAsync(port, new AwardData(awards, fixture.Root, id), stop.Token);
        string url = "http://127.0.0.1:" + port;
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "game-http.json"), JsonSerializer.Serialize(new { Purpose = "isolated-gm95-stage1", GameUrl = url }));
        Console.WriteLine(JsonSerializer.Serialize(new { state = "isolated_game_http", url }));
        try
        {
            while (!File.Exists(Path.Combine(fixture.Root, "stop-game")) && !stop.IsCancellationRequested)
                await Task.Delay(100, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Cancel(); await host; }
    }
    static async Task HttpContract(Fixture fixture, MailRewardService awards, ushort id, Action<bool, string> check)
    {
        // 真实HTTP路由+真实MariaDB发奖用例；其它玩家业务不在本夹具伪造成功。
        var data = new AwardData(awards, fixture.Root, id);
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:" + port);
        await using var hostApp = builder.Build();
        hostApp.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers["X-Fixture-Drop-Reply"] != "1") { await next(ctx); return; }
            var network = ctx.Response.Body;
            using var discarded = new MemoryStream(); ctx.Response.Body = discarded;
            try { await next(ctx); } finally { ctx.Response.Body = network; }
            // 整个HTTP回包在事务提交后丢弃并断开，客户端不能读取成功回执。
            ctx.Abort();
        });
        GmWebServer.Map(hostApp, data, port);
        await hostApp.StartAsync();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri("http://127.0.0.1:" + port) };
        http.DefaultRequestHeaders.Add("X-GM-Request", "1");
        for (int i = 0; ; i++) { try { using var ready = await http.GetAsync("/api/status"); if (ready.IsSuccessStatusCode) break; } catch (HttpRequestException) when (i < 100) { } if (i >= 100) throw new IOException("Local game HTTP did not start"); await Task.Delay(30); }
        try
        {
            string requestId = Guid.NewGuid().ToString("N");
            var body = new { account = "awardtest", name = "AwardHero", characterId = (int)id, requestId, itemId = 51000, count = 2, confirm = true };
            using var first = await http.PostAsJsonAsync("/api/mail/item", body); check(first.IsSuccessStatusCode, "真实HTTP item提交");
            var lost = await first.Content.ReadFromJsonAsync<JsonElement>(); uint mail = lost.GetProperty("data").GetProperty("mailIds")[0].GetUInt32();
            // 原请求回包已确认；另建一次真正断开响应的请求验证未知提交查询。
            var status = await http.GetFromJsonAsync<JsonElement>("/api/mail/requests/gm/" + requestId);
            check(status.GetProperty("data").GetProperty("mailIds")[0].GetUInt32() == mail, "响应丢失后查询已提交回执");
            using var replay = await http.PostAsJsonAsync("/api/mail/item", body);
            check((await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("replayed").GetBoolean(), "HTTP重放返回原回执");
            using var conflict = await http.PostAsJsonAsync("/api/mail/item", new { account = "awardtest", name = "AwardHero", characterId = (int)id, requestId, itemId = 51000, count = 3, confirm = true });
            check(conflict.StatusCode == HttpStatusCode.Conflict, "HTTP异载荷409");
            using var goldHttp = await http.PostAsJsonAsync("/api/mail/gold", new { account = "awardtest", name = "AwardHero", characterId = (int)id, requestId = Guid.NewGuid().ToString("N"), gold = 2, confirm = true });
            check(goldHttp.IsSuccessStatusCode, "金币HTTP使用同一请求用例");
            using var setHttp = await http.PostAsJsonAsync("/api/mail/set", new { account = "awardtest", name = "AwardHero", characterId = (int)id, requestId = Guid.NewGuid().ToString("N"), setIndex = 99, members = new[] {51001,51002}, confirm = true });
            check(setHttp.IsSuccessStatusCode, "套装HTTP使用同一请求用例");
            string lostId = Guid.NewGuid().ToString("N");
            using var dropped = new HttpRequestMessage(HttpMethod.Post, "/api/mail/gold") { Content = JsonContent.Create(new {
                account = "awardtest", name = "AwardHero", characterId = (int)id, requestId = lostId, gold = 3, confirm = true }) };
            dropped.Headers.Add("X-Fixture-Drop-Reply", "1"); bool disconnected = false;
            try { using var _ = await http.SendAsync(dropped); } catch (HttpRequestException) { disconnected = true; }
            check(disconnected, "提交后真实HTTP回包丢失/连接断开");
            var recovered = await http.GetFromJsonAsync<JsonElement>("/api/mail/requests/gm/" + lostId);
            check(recovered.GetProperty("data").GetProperty("state").GetString() == "committed", "断开响应后按原请求号恢复已提交状态");
            using var noIdentity = await http.PostAsJsonAsync("/api/mail/gold", new { account = "awardtest", name = "AwardHero", gold = 1, confirm = true });
            check(!noIdentity.IsSuccessStatusCode, "HTTP缺请求号/角色ID拒绝");
            using var cdk = await http.PostAsJsonAsync("/api/mail/gold", new { account = "awardtest", name = "AwardHero", characterId = (int)id, requestId = Guid.NewGuid().ToString("N"), source = "cdk", gold = 1, confirm = true });
            check(!cdk.IsSuccessStatusCode, "外部GM不能占CDK来源域");
        }
        finally { await hostApp.StopAsync(); }
    }
    sealed class AwardData(MailRewardService awards, string root, ushort id) : IGmWebData
    {
        public GmAudit Audit { get; } = new(Path.Combine(root, "gm-audit.jsonl"), true);
        public GmWebStatus Status() => new(Environment.ProcessId, DateTimeOffset.UtcNow, 0, 0, 0, 0, "", root, 0);
        public OnlineCharacterView[] Online() => [];
        public GmWebAccount[] Accounts() => [new("awardtest", false, 1, 1)];
        public GmWebCharacter[]? Characters(string account) => account == "awardtest" ? [new(id, 0, "AwardHero", 0, 0, 95, 0, 1)] : null;
        public GmWebCharacterIdentity? ResolveCharacter(ushort? number, string? account, string? name) =>
            (number is null || number == id) && (account is null || account == "awardtest") && (name is null || name == "AwardHero") ? new(id, "awardtest", "AwardHero") : null;
        public string Command(string line) => "ERR This fixture does not implement unrelated commands";
        public Task<bool> ForceReturnAsync(string account, string? name) => Task.FromResult(false);
        public string DeliverGoldMail(string account, string name, uint gold, string text) => throw new NotSupportedException();
        public void NotifyMailArrived(string account, string name) { }
        public MailRewardReceipt DeliverMailReward(MailRewardRequest request) => awards.Deliver(request);
        public MailRewardReceipt? ReadMailReward(string source, string requestId) => awards.Read(source, requestId);
        public string ReadQuickItems() => "[]";
        public void WriteQuickItems(string json) => throw new NotSupportedException();
        public string ReadRaidWindows() => "{}";
        public void WriteRaidWindows(string json) => throw new NotSupportedException();
    }
}
