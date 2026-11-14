using System.Text.Json;
using DfoServer.Game.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal const string AccountRegistrationRoute = "/client/account/register";

    internal static void MapClientAccountRegistration(WebApplication app, int clientPort,
        Func<string, string, AccountRegistrationResult>? register, Action<string>? failure = null)
    {
        var requests = new SemaphoreSlim(2, 2);
        app.Lifetime.ApplicationStopped.Register(requests.Dispose);
        app.MapPost(AccountRegistrationRoute, async (HttpContext context) =>
        {
            IResult Reply(int status, string code, string message) => Results.Json(new { ok = status == 201, code, message }, statusCode: status);
            if (clientPort <= 0 || context.Connection.LocalPort != clientPort)
                return Reply(404, "not_found", "注册入口未开放。");
            if (register is null) return Reply(503, "unavailable", "注册服务尚未接入，请稍后重试。");
            if (!requests.Wait(0)) return Reply(429, "busy", "注册请求繁忙，请稍后重试。");
            try
            {
                if (!context.Request.HasJsonContentType()) return Reply(415, "content_type", "请求必须是JSON。");
                if (context.Request.ContentLength is not (> 0 and <= 1024)) return Reply(413, "body_length", "注册请求长度无效。");
                using var doc = await JsonDocument.ParseAsync(context.Request.Body,
                    new JsonDocumentOptions { MaxDepth = 4 }, context.RequestAborted);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return Reply(400, "invalid_input", "注册信息无效。");
                var fields = doc.RootElement.EnumerateObject().ToArray();
                if (fields.Length != 2 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                    fields.Any(x => x.Name is not ("account" or "digest") || x.Value.ValueKind != JsonValueKind.String))
                    return Reply(400, "invalid_input", "只接受账号和当前原生凭据。");
                string account = doc.RootElement.GetProperty("account").GetString()!;
                string digest = doc.RootElement.GetProperty("digest").GetString()!;
                // 无效输入不进入派生/存储；请求正文与凭据均不进入日志。
                if (!LoginCredentials.IsAccount(account) || !LoginCredentials.IsDigest(digest))
                    return Reply(400, "invalid_input", "账号须为1至30位字母、数字、下划线或连字符。");
                return register(account, digest) switch
                {
                    AccountRegistrationResult.Created => Reply(201, "created", "注册成功，请使用此账号登录游戏。"),
                    AccountRegistrationResult.AlreadyExists => Reply(409, "account_exists", "该账号已存在，请更换账号或直接登录。"),
                    _ => Reply(400, "invalid_input", "注册信息无效。")
                };
            }
            catch (JsonException) { return Reply(400, "invalid_json", "注册信息格式无效。"); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failure?.Invoke(error.GetType().Name);
                // 提交结果未知时不宣布成功；再次注册只会遇到同名拒绝，绝不覆写胜出的密码。
                return Reply(503, "result_unconfirmed", "注册结果未确认；可尝试登录，或稍后重试注册。");
            }
            finally { requests.Release(); }
        });
    }
}
