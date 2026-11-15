// 定级：一级（原AccountWrite版本/离线合同转游戏认证owner，不在桥写库）。
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class AccountAdministrationAdapter(HttpClient game)
{
    public async Task<IResult> HandleAsync(HttpContext context, bool passwordChange)
    {
        JsonDocument document;
        try { document = await JsonDocument.ParseAsync(context.Request.Body, new JsonDocumentOptions { MaxDepth = 8 }, context.RequestAborted); }
        catch (JsonException) { return Error("账号管理格式无效", 400); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Error("账号管理格式无效", 400);
            var entries = root.EnumerateObject().ToArray();
            if (entries.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length ||
                entries.Any(x => x.Name.ToLowerInvariant() is not ("account" or "password" or "revision" or "disabled" or "confirm")))
                return Error("账号管理字段无效", 400);
            var body = entries.ToDictionary(x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase);
            if (!body.TryGetValue("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True ||
                !body.TryGetValue("account", out var account) || account.ValueKind != JsonValueKind.String ||
                !body.TryGetValue("revision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt64(out long expected) || expected < 0 || expected == long.MaxValue)
                return Error("请确认操作，并刷新后提交账号与版本", 400);
            string field = passwordChange ? "password" : "disabled";
            if (!body.TryGetValue(field, out var change)) return Error("缺少账号修改项", 400);
            object payload;
            if (passwordChange)
            {
                if (change.ValueKind != JsonValueKind.String || change.GetString() is not { Length: > 0 and <= 256 } plain ||
                    body.TryGetValue("disabled", out var unused) && unused.ValueKind != JsonValueKind.Null)
                    return Error("密码无效，改密不能同时修改启停状态", 400);
                string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(plain))).ToLowerInvariant();
                payload = new { account = account.GetString(), revision = expected, digest, confirm = true };
            }
            else
            {
                if (change.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    body.TryGetValue("password", out var unused) && unused.ValueKind != JsonValueKind.Null)
                    return Error("请明确选择封禁或解封状态", 400);
                payload = new { account = account.GetString(), revision = expected, disabled = change.GetBoolean(), confirm = true };
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, passwordChange ? "/api/accounts/password" : "/api/accounts/status")
            { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
            request.Headers.Add("X-GM-Request", "1");
            using var response = await game.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(context.RequestAborted), cancellationToken: context.RequestAborted);
            var value = result.RootElement;
            if (response.IsSuccessStatusCode && value.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                return Results.Json(new { success = true, text = passwordChange ? "密码已修改，下次登录使用新密码。" : "账号启停状态已修改。" });
            return Error(value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()! : "操作结果尚未确认，请先刷新账号列表再操作", (int)response.StatusCode >= 400 ? (int)response.StatusCode : 400);
        }
    }

    static IResult Error(string message, int status) => Results.Json(new { success = false, error = message }, statusCode: status);
}
