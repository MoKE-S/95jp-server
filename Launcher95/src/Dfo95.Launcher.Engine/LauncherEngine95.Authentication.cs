// 定级：一级（未核实账号凭据不得创建本轮游戏进程）；普通拒绝可重试。
using System.Net;
using System.Text;
using System.Text.Json;

namespace Dfo95.Launcher.Engine;

public sealed partial class LauncherEngine95
{
    private static async Task VerifyCredentialsAsync(LauncherProfile profile, string account, string digest)
    {
        if (profile.Validate() is { } validation) throw new LauncherFailure("invalid_profile", validation);
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        using var http = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var endpoint = new UriBuilder("http", profile.GameHost, profile.WebPort, "/client/account/verify").Uri;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = new StringContent(Json95.Serialize(new { account, digest }), Encoding.UTF8, "application/json") };
            request.Headers.Add("X-95-Account-Request", "1");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new LauncherFailure("invalid_credentials", "账号或密码错误，请重新输入。");
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new LauncherFailure("verification_unavailable", "服务器尚未提供登录校验，请联系管理员更新服务后重试。");
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[1025]; var length = 0;
            while (length < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0) break;
                length += read;
            }
            if (length is <= 0 or > 1024 || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new LauncherFailure("verification_unconfirmed", "登录校验结果未确认，请稍后重试。");
            using var body = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            var fields = body.RootElement.ValueKind == JsonValueKind.Object ? body.RootElement.EnumerateObject().ToArray() : [];
            bool shape = fields.Length == 2 && fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() == 2 &&
                body.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                body.RootElement.TryGetProperty("code", out var codeValue) && codeValue.ValueKind == JsonValueKind.String;
            if (!shape) throw new LauncherFailure("verification_unconfirmed", "登录校验结果未确认，请稍后重试。");
            string? code = body.RootElement.GetProperty("code").GetString();
            if (response.StatusCode == HttpStatusCode.OK && body.RootElement.GetProperty("ok").ValueKind == JsonValueKind.True && code == "verified") return;
            if (response.StatusCode == HttpStatusCode.Forbidden && code == "account_disabled")
                throw new LauncherFailure("account_disabled", "账号已停用，请联系管理员。");
            throw new LauncherFailure("verification_unconfirmed", response.StatusCode == HttpStatusCode.TooManyRequests
                ? "登录校验繁忙，请稍后重试。" : "登录校验暂不可用，请稍后重试。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException)
        { throw new LauncherFailure("verification_unavailable", "登录校验连接或结果未确认，请稍后重试。"); }
    }
}
