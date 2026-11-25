using System.Text.Json;
using DfoServer.Game.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    static void MapGmAccountRegistration(WebApplication app, IGmWebData data,
        Func<string, string, AccountRegistrationResult>? register, Action<string>? failure)
    {
        var requests = new SemaphoreSlim(2, 2);
        app.Lifetime.ApplicationStopped.Register(requests.Dispose);
        app.MapPost("/api/accounts/register", async (HttpContext context) =>
        {
            IResult Reply(int status, string message) => Results.Json(new { ok = status == 201, message, error = status == 201 ? null : message }, statusCode: status);
            if (!context.Request.HasJsonContentType()) return Reply(415, "请求必须是JSON");
            if (context.Request.ContentLength is 0 or > AccountWriteMaxBytes) return Reply(413, "账号注册请求长度无效");
            if (!requests.Wait(0)) return Reply(429, "账号注册繁忙，请稍后重试");
            string account = "";
            try
            {
                using var doc = await ReadAccountWriteAsync(context);
                if (doc is null) return Reply(413, "账号注册请求长度无效");
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return Reply(400, "账号注册格式无效");
                var fields = doc.RootElement.EnumerateObject().ToArray();
                if (fields.Any(x => x.NameEquals("password")) && !fields.Any(x => x.NameEquals("digest")) &&
                    fields.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == fields.Length &&
                    doc.RootElement.Deserialize<AccountWriteBody>(AccountWriteJson) is { } legacy)
                    return WriteAccount(context, data, "register", legacy);
                if (fields.Length != 3 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 3 ||
                    fields.Any(x => x.Name is not ("account" or "digest" or "confirm")) ||
                    !doc.RootElement.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True ||
                    !doc.RootElement.TryGetProperty("account", out var id) || id.ValueKind != JsonValueKind.String ||
                    !doc.RootElement.TryGetProperty("digest", out var value) || value.ValueKind != JsonValueKind.String)
                    return Reply(400, "请确认注册，并提交账号与原生凭据");
                if (register is null) return Reply(503, "账号注册服务尚未接入，请稍后重试");
                account = id.GetString()!;
                string digest = value.GetString()!;
                if (!LoginCredentials.IsAccount(account) || !LoginCredentials.IsDigest(digest))
                    return Reply(400, "账号须为1–30位字母、数字、下划线或连字符，凭据格式须正确");
                var result = register(account, digest);
                bool created = result == AccountRegistrationResult.Created;
                // 审计只记录账号及业务结果，不保存密码、摘要或整份请求。
                data.Audit.Append(new(DateTimeOffset.Now, Operator(context), "account-register", account,
                    "account-register <credential omitted>", created, "", "", result.ToString()));
                return result switch
                {
                    AccountRegistrationResult.Created => Reply(201, "账号已创建，可使用此账号登录游戏"),
                    AccountRegistrationResult.AlreadyExists => Reply(409, "账号已存在，本次没有修改原凭据"),
                    _ => Reply(400, "账号注册信息无效")
                };
            }
            catch (JsonException) { return Reply(400, "账号注册JSON格式无效"); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failure?.Invoke(error.GetType().Name);
                return Reply(503, "注册结果尚未确认，请先刷新账号列表或尝试登录，再决定是否重试");
            }
            finally { requests.Release(); }
        });
    }
}
