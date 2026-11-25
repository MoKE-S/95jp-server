// 定级：一级（私有管理请求、凭据版本与提交后审计）。
using System.Text.Json;
using DfoServer.Game.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    static void MapGmAccountAdministration(WebApplication app, IGmWebData data,
        Func<string, long, string?, bool?, AccountAdministrationResult>? update)
    {
        var requests = new SemaphoreSlim(2, 2);
        app.Lifetime.ApplicationStopped.Register(requests.Dispose);
        foreach (bool password in new[] { true, false })
        {
            string action = password ? "account-password" : "account-status";
            app.MapPost(password ? "/api/accounts/password" : "/api/accounts/status", async (HttpContext context) =>
            {
                IResult Error(int status, string error) => Results.Json(new { ok = false, error }, statusCode: status);
                if (!context.Request.HasJsonContentType()) return Error(415, "请求必须是JSON");
                if (context.Request.ContentLength is 0 or > AccountWriteMaxBytes) return Error(413, "账号管理请求长度无效");
                if (!requests.Wait(0)) return Error(429, "账号管理繁忙，请稍后重试");
                string account = "";
                long revision = -1;
                try
                {
                    using var doc = await ReadAccountWriteAsync(context);
                    if (doc is null) return Error(413, "账号管理请求长度无效");
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return Error(400, "账号管理格式无效");
                    string change = password ? "digest" : "disabled";
                    var fields = root.EnumerateObject().ToArray();
                    if ((password ? fields.Any(x => x.NameEquals("password")) && !fields.Any(x => x.NameEquals("digest"))
                            : update is null || fields.Any(x => x.NameEquals("password") || x.NameEquals("confirmAccount"))) &&
                        fields.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == fields.Length &&
                        root.Deserialize<AccountWriteBody>(AccountWriteJson) is { } legacy)
                        return WriteAccount(context, data, password ? "password" : "status", legacy);
                    if (fields.Length != 4 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 4 ||
                        fields.Any(x => x.Name is not ("account" or "revision" or "confirm") && x.Name != change) ||
                        !root.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True ||
                        !root.TryGetProperty("account", out var id) || id.ValueKind != JsonValueKind.String ||
                        !root.TryGetProperty("revision", out var version) || version.ValueKind != JsonValueKind.Number ||
                        !version.TryGetInt64(out revision) || revision < 0 || revision == long.MaxValue ||
                        !root.TryGetProperty(change, out var value))
                        return Error(400, "请确认操作并提交账号、版本和修改项");
                    account = id.GetString()!;
                    if (!LoginCredentials.IsAccount(account) || (password
                        ? value.ValueKind != JsonValueKind.String || !LoginCredentials.IsDigest(value.GetString()!)
                        : value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                        return Error(400, "账号或修改项无效");
                    if (update is null) return Error(503, "账号管理尚未接入，请稍后重试");
                    var result = update(account, revision, password ? value.GetString() : null, password ? null : value.GetBoolean());
                    data.Audit.Append(new(DateTimeOffset.Now, Operator(context), action, account,
                        action + " <credential omitted>", result.Status == AccountAdministrationStatus.Updated,
                        "revision=" + revision, result.State is { } state ? "revision=" + state.Revision : "", result.Status.ToString()));
                    return result.Status switch
                    {
                        AccountAdministrationStatus.Updated => Results.Json(new
                        {
                            ok = true, revision = result.State!.Revision, disabled = result.State.Disabled,
                            data = new { account, revision = result.State.Revision, disabled = result.State.Disabled }
                        }),
                        AccountAdministrationStatus.NotFound => Error(404, "账号不存在，本次未修改"),
                        AccountAdministrationStatus.Conflict => Error(409, "账号版本已变化，请刷新后重试"),
                        AccountAdministrationStatus.Online => Error(409, "账号仍有在线会话或其它管理操作，请退出账号后重试"),
                        _ => Error(400, "账号管理参数无效")
                    };
                }
                catch (JsonException) { return Error(400, "账号管理JSON格式无效"); }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // 不记录异常消息或正文，存储异常也可能含凭据；未知结果不自动重发。
                    data.Audit.Append(new(DateTimeOffset.Now, Operator(context), action, account,
                        action + " <credential omitted>", false, "revision=" + revision, "", "Unconfirmed:" + error.GetType().Name));
                    return Error(503, "操作结果尚未确认，请先刷新账号列表或验证登录，再决定是否重试");
                }
                finally { requests.Release(); }
            });
        }
    }
}
