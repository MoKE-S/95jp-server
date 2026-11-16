// 定级：一级（玩家改密请求与结果确认），普通拒绝可恢复。
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dfo95.Contracts;

namespace Dfo95.Launcher.Engine;

public sealed partial class LauncherEngine95
{
    public async Task<PasswordChangeReport> ChangePasswordAsync(LauncherProfile profile, string account,
        string currentPassword, string newPassword, string confirmation)
    {
        if (profile.Validate() is { } validation) throw new LauncherFailure("invalid_profile", validation);
        if (!AccountRules95.TryCheckAccount(account, out var error)) throw new LauncherFailure("invalid_account", error!);
        if (string.IsNullOrEmpty(currentPassword) || currentPassword.Length > 128 ||
            string.IsNullOrEmpty(newPassword) || newPassword.Length > 128)
            throw new LauncherFailure("invalid_password", "请输入1至128字符的原密码和新密码。");
        if (!string.Equals(newPassword, confirmation, StringComparison.Ordinal))
            throw new LauncherFailure("password_mismatch", "两次新密码不一致，请重新输入。");
        static string Digest(string value) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        using var http = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new UriBuilder("http", profile.GameHost, profile.WebPort, "/client/account/change-password").Uri)
            { Content = new StringContent(Json95.Serialize(new { account, currentDigest = Digest(currentPassword), newDigest = Digest(newPassword) }), Encoding.UTF8, "application/json") };
            request.Headers.Add("X-95-Account-Request", "1");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new LauncherFailure("password_change_unavailable", "服务器尚未提供玩家改密，请联系管理员更新服务。");
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[1025]; int length = 0;
            while (length < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (n == 0) break;
                length += n;
            }
            if (length is <= 0 or > 1024 || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new LauncherFailure("password_change_unconfirmed", "修改结果未确认，可用新密码尝试登录，或稍后重试。");
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var fields = doc.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                !doc.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !doc.RootElement.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String) throw new JsonException();
            if (response.StatusCode == HttpStatusCode.OK && ok.ValueKind == JsonValueKind.True && code.GetString() == "password_changed")
                return new(true, "密码修改成功，请使用新密码登录。");
            throw new LauncherFailure("password_change_rejected", ((int)response.StatusCode, code.GetString()) switch
            {
                (401, "invalid_credentials") => "账号或原密码错误，请重新输入。",
                (403, "account_disabled") => "账号已停用，请联系管理员。",
                (409, "account_online") => "账号正在游戏中，请退出游戏后再修改密码。",
                (409, "credential_changed") => "账号凭据已变化，请重新输入当前密码后重试。",
                (429, "busy") => "修改请求繁忙，请稍后重试。",
                _ => "修改结果未确认，可用新密码尝试登录，或稍后重试。"
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        { throw new LauncherFailure("password_change_unconfirmed", "修改连接或结果未确认，可用新密码尝试登录，或稍后重试。"); }
    }
}
