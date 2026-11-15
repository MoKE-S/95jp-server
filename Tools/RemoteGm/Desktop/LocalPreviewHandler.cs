// 定级：一级（展示请求与当前连接的归属、取消和资源释放）；不处理管理写入。
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using GmTool95CN;
using GmTool95CN.S5A9;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Dfo95.RemoteGm;

internal sealed record LocalResourceProfile(string ClientDirectory)
{
    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "local-resources.json");

    public static string? FindClient()
    {
        if (File.Exists(FilePath))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<LocalResourceProfile>(File.ReadAllText(FilePath));
                if (saved is not null)
                    return Path.GetFullPath(saved.ClientDirectory, AppContext.BaseDirectory);
            }
            catch (Exception e) when (e is IOException or JsonException or ArgumentException)
            {
                RuntimeLog.Warn("Local resource configuration ignored: " + e.GetType().Name);
            }
        }
        foreach (string candidate in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "..", "魔界大战95客户端") })
        {
            string path = Path.GetFullPath(candidate);
            if (File.Exists(Path.Combine(path, "Script.pvf")) && Directory.Exists(Path.Combine(path, "ImagePacks2")))
                return path;
        }
        return null;
    }

    public static void Save(string client)
    {
        if (!File.Exists(Path.Combine(client, "Script.pvf")) || !Directory.Exists(Path.Combine(client, "ImagePacks2")))
            throw new IOException("请选择同时包含 Script.pvf 和 ImagePacks2 的客户端目录。");
        var profile = new LocalResourceProfile(Path.GetRelativePath(AppContext.BaseDirectory, client));
        File.WriteAllText(FilePath, JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }));
    }
}

internal sealed class LocalPreviewHandler : DelegatingHandler
{
    private readonly Uri origin;
    private readonly BridgeHandler bridge;
    private readonly string client;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, byte[]> cache = new(StringComparer.Ordinal);
    private long cacheBytes;
    private PortraitStudio? studio;
    private WebApplication? application;
    private RequestDelegate? supportPreview;
    private int disposed;

    public LocalPreviewHandler(Uri origin, BridgeHandler bridge, string client) : base(bridge)
    {
        this.origin = origin;
        this.bridge = bridge;
        this.client = client;
    }

    internal static bool IsLocalPreview(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is null) return false;
        string path = request.RequestUri.AbsolutePath;
        if (path is "/api/v3/support-portrait" or "/api/v3/pet-portrait" or "/api/v3/portrait" or "/api/v3/portrait-anim" or "/api/v3/pet-anim") return true;
        string[] pieces = path.Split('/');
        return pieces.Length == 6 && pieces[1] == "api" && pieces[2] == "v3" && pieces[3] == "items" &&
            pieces[5] == "icon" && long.TryParse(pieces[4], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (!IsLocalPreview(request)) return await base.SendAsync(request, token).ConfigureAwait(false);
        // 依据当前API连接契约，仅向同源且未取消的请求返回图片；旧连接只拒绝本次读取。
        if (request.RequestUri!.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority))
            throw new HttpRequestException("图片请求目标与当前管理连接不一致。");
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        JsonElement? appearance = null;
        if (request.RequestUri.AbsolutePath is "/api/v3/portrait" or "/api/v3/portrait-anim")
        {
            var query = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query));
            string id = query["id"].ToString();
            if (id.Length == 0) return Error("角色标识无效");
            using var metadata = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "api/v3/character-appearance?id=" + Uri.EscapeDataString(id)));
            using var reply = await base.SendAsync(metadata, combined.Token).ConfigureAwait(false);
            using var body = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(combined.Token).ConfigureAwait(false));
            if (!reply.IsSuccessStatusCode || !body.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                return Error("角色外观数据暂不可读，请刷新重试。");
            appearance = body.RootElement.GetProperty("data").Clone();
        }
        await serial.WaitAsync(combined.Token).ConfigureAwait(false);
        try
        {
            combined.Token.ThrowIfCancellationRequested();
            if (!bridge.Current) throw new OperationCanceledException("管理连接已取消。");
            string key = request.RequestUri.PathAndQuery;
            if (appearance.HasValue) key += ":" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(appearance.Value.GetRawText())));
            if (cache.TryGetValue(key, out byte[]? hit)) return Image(hit);
            var result = await Task.Run(() => Render(request.RequestUri, appearance), combined.Token).ConfigureAwait(false);
            combined.Token.ThrowIfCancellationRequested();
            if (!bridge.Current) { result.Dispose(); throw new OperationCanceledException("管理连接已取消。"); }
            if (result.Content.Headers.ContentType?.MediaType == "image/png")
            {
                byte[] bytes = await result.Content.ReadAsByteArrayAsync(combined.Token).ConfigureAwait(false);
                if (bytes.Length <= 32 * 1024 * 1024)
                {
                    if (cache.Count >= 128 || cacheBytes + bytes.Length > 32 * 1024 * 1024) { cache.Clear(); cacheBytes = 0; }
                    cache[key] = bytes;
                    cacheBytes += bytes.Length;
                }
            }
            return result;
        }
        finally { serial.Release(); }
    }

    private void EnsureStudio()
    {
        if (studio is not null) return;
        var config = new S5A9Config { PvfPath = Path.Combine(client, "Script.pvf"), NpkPath = Path.Combine(client, "ImagePacks2") };
        studio = new PortraitStudio(config);
    }

    private HttpResponseMessage Render(Uri uri, JsonElement? appearance)
    {
        try
        {
            EnsureStudio();
            if (!studio!.EnsureReady(out string error)) return Error(error);
            var parameters = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query));
            if (uri.AbsolutePath == "/api/v3/portrait")
            {
                var look = appearance!.Value;
                int job = look.GetProperty("job").GetInt32();
                var wear = look.GetProperty("equipment").EnumerateArray().Select(row => new PortraitWear(row.GetProperty("slot").GetInt32(), row.GetProperty("id").GetInt64(), row.GetProperty("clear").GetInt64())).ToArray();
                string[] selected = parameters["try"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (selected.Length > 16 || selected.Any(value => !long.TryParse(value, out long id) || id <= 0)) return Error("试穿编号无效，最多16件。");
                long[] tryOn = selected.Select(long.Parse).ToArray();
                int renderJob = int.TryParse(parameters["job"], out int chosen) ? chosen : tryOn.Length > 0 ? studio.DetectTryJob(tryOn, job) : -1;
                int frame = int.TryParse(parameters["frame"], out int parsedFrame) ? parsedFrame : -1;
                return studio.TryCharacterPng(parameters["id"].ToString(), job, wear, frame, tryOn, out byte[] portrait, out error, renderJob) ? Image(portrait) : Error(error);
            }
            if (uri.AbsolutePath is "/api/v3/portrait-anim" or "/api/v3/pet-anim")
            {
                List<CharacterPortraitService.AniFrame> frames;
                bool loop, success;
                if (uri.AbsolutePath == "/api/v3/portrait-anim")
                {
                    string action = parameters["action"].ToString();
                    if (action.Length == 0) action = "waiting";
                    if (action is not ("waiting" or "move" or "attack" or "jump" or "dash" or "damage" or "sit")) action = "waiting";
                    int maximum = int.TryParse(parameters["max"], out int limit) ? Math.Clamp(limit, 1, 24) : 12;
                    success = studio.TryCharacterActionFrames(appearance!.Value.GetProperty("job").GetInt32(), action, maximum, out frames, out loop, out error);
                }
                else success = long.TryParse(parameters["id"], out long pet) && pet > 0 ? studio.TryPetFrames(pet, 12, out frames, out loop, out error) : EmptyFrames(out frames, out loop, out error);
                return success ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, loop, frames = frames.Select(frame => new { frame = frame.Frame, delay = frame.Delay }) }) } : Error(error);
            }
            if (uri.AbsolutePath == "/api/v3/support-portrait")
            {
                if (supportPreview is null)
                {
                    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = typeof(LocalPreviewHandler).Assembly.GetName().Name });
                    builder.Logging.ClearProviders();
                    application = builder.Build();
                    typeof(PortraitStudio).Assembly.GetType("GmTool95CN.S5A9.SupportCompanionPortrait", true)!
                        .GetMethod("Map", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [application, studio]);
                    supportPreview = ((IEndpointRouteBuilder)application).DataSources.SelectMany(s => s.Endpoints)
                        .OfType<RouteEndpoint>().Single().RequestDelegate!;
                }
                // 仅在内存中执行原展示委托；不启动监听，也不注册账号或写库路由。
                using var body = new MemoryStream();
                var context = new DefaultHttpContext { RequestServices = application!.Services };
                context.Request.Method = "GET";
                context.Request.QueryString = new QueryString(uri.Query);
                context.Response.Body = body;
                supportPreview(context).GetAwaiter().GetResult();
                var result = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = new ByteArrayContent(body.ToArray()) };
                if (context.Response.ContentType is not null)
                    result.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(context.Response.ContentType);
                return result;
            }
            if (uri.AbsolutePath == "/api/v3/pet-portrait")
            {
                var query = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query));
                string id = query.TryGetValue("item", out var item) ? item.ToString() : query["id"].ToString();
                if (!long.TryParse(id, out long pet) || pet <= 0) return Error("缺少宠物 ID");
                int frame = query.TryGetValue("frame", out var value) && int.TryParse(value, out int parsed) ? parsed : -1;
                return studio.TryPetPng(pet, frame, out byte[] png, out error) ? Image(png) : Error(error);
            }
            long icon = long.Parse(uri.AbsolutePath.Split('/')[4], CultureInfo.InvariantCulture);
            if (icon <= int.MaxValue && studio.TryCosmeticIcon((int)icon, out byte[] cosmetic, out _)) return Image(cosmetic);
            return studio.TryIconPng(icon, out byte[] picture, out error) ? Image(picture) : Error(error);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or TargetInvocationException or InvalidOperationException)
        {
            RuntimeLog.Warn("Local preview failed: " + e.GetBaseException().GetType().Name);
            return Error("本机外观资源读取失败，请核对客户端目录后重新连接。");
        }
    }

    private static bool EmptyFrames(out List<CharacterPortraitService.AniFrame> frames, out bool loop, out string error)
    {
        frames = []; loop = false; error = "缺少宠物 ID"; return false;
    }

    private static HttpResponseMessage Image(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new("image/png");
        return response;
    }

    private static HttpResponseMessage Error(string error) => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = false, error }) };

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            lifetime.Cancel();
            bridge.Cancel();
            // 在途原组件只读渲染结束后才释放其归档；不强行回收仍在使用的对象。
            serial.Wait();
            try { studio?.Dispose(); application?.DisposeAsync().AsTask().GetAwaiter().GetResult(); cache.Clear(); cacheBytes = 0; }
            finally { serial.Release(); lifetime.Dispose(); }
        }
        base.Dispose(disposing);
    }
}
