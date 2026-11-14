// 定级：一级（原GM注册表单转游戏认证服务；不在桥保存或直接写入凭据）。
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class AccountRegistrationAdapter(HttpClient game)
{
    public async Task<IResult> HandleAsync(HttpContext context)
    {
        JsonDocument document;
        try { document = await JsonDocument.ParseAsync(context.Request.Body, new JsonDocumentOptions { MaxDepth = 8 }, context.RequestAborted); }
        catch (JsonException) { return Error("账号注册格式无效", 400); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Error("账号注册格式无效", 400);
            var entries = root.EnumerateObject().ToArray();
            if (entries.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length ||
                entries.Any(x => x.Name.ToLowerInvariant() is not ("account" or "password" or "revision" or "disabled" or "confirm")))
                return Error("账号注册字段无效", 400);
            var body = entries.ToDictionary(x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase);
            if (!body.TryGetValue("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True)
                return Error("需要确认后才注册账号", 400);
            if (!body.TryGetValue("account", out var account) || account.ValueKind != JsonValueKind.String ||
                !body.TryGetValue("password", out var password) || password.ValueKind != JsonValueKind.String ||
                password.GetString() is not { Length: > 0 and <= 256 } plain)
                return Error("账号或密码无效", 400);
            // 原LauncherAccountStore.Derive同样先做UTF8 MD5；真正的随机盐/PBKDF2仍由游戏认证服务完成。
            string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(plain))).ToLowerInvariant();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/accounts/register")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { account = account.GetString(), digest, confirm = true }), Encoding.UTF8, "application/json")
            };
            request.Headers.Add("X-GM-Request", "1");
            using var response = await game.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return Error("游戏服务尚未接入账号管理注册，本次未提交", 503);
            using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(context.RequestAborted), cancellationToken: context.RequestAborted);
            var value = result.RootElement;
            bool ok = response.IsSuccessStatusCode && value.TryGetProperty("ok", out var success) && success.ValueKind == JsonValueKind.True;
            if (ok) return Results.Json(new { success = true, text = "账号已创建，可使用此账号登录游戏。" });
            return Error(value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()! : "注册结果尚未确认，请先刷新账号列表再操作", (int)response.StatusCode >= 400 ? (int)response.StatusCode : 400);
        }
    }

    static IResult Error(string message, int status) => Results.Json(new { success = false, error = message }, statusCode: status);
}
