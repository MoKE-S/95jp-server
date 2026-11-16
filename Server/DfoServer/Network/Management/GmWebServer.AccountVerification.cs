using System.Text.Json;
using DfoServer.Game.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal const string AccountVerificationRoute = "/client/account/verify";

    internal static void MapClientAccountVerification(WebApplication app, int clientPort,
        Func<string, string, AuthenticationFailure>? verify, Action<string>? failure)
    {
        var requests = new SemaphoreSlim(2, 2);
        app.Lifetime.ApplicationStopped.Register(requests.Dispose);
        app.MapPost(AccountVerificationRoute, async (HttpContext context) =>
        {
            IResult Reply(int status, string code) => Results.Json(new { ok = status == 200, code }, statusCode: status);
            if (clientPort <= 0 || context.Connection.LocalPort != clientPort) return Reply(404, "not_found");
            if (verify is null) return Reply(503, "unavailable");
            // 派生在只读凭据快照和连接释放后执行；并发满只拒绝当前请求，不排无界队列。
            if (!requests.Wait(0)) return Reply(429, "busy");
            try
            {
                if (!context.Request.HasJsonContentType()) return Reply(415, "content_type");
                if (context.Request.ContentLength is not (> 0 and <= 1024)) return Reply(413, "body_length");
                using var read = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                read.CancelAfter(TimeSpan.FromSeconds(5));
                using var doc = await JsonDocument.ParseAsync(context.Request.Body,
                    new JsonDocumentOptions { MaxDepth = 4 }, read.Token);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return Reply(400, "invalid_input");
                var fields = doc.RootElement.EnumerateObject().ToArray();
                if (fields.Length != 2 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                    fields.Any(x => x.Name is not ("account" or "digest") || x.Value.ValueKind != JsonValueKind.String))
                    return Reply(400, "invalid_input");
                string account = doc.RootElement.GetProperty("account").GetString()!;
                string digest = doc.RootElement.GetProperty("digest").GetString()!;
                if (!LoginCredentials.IsAccount(account) || !LoginCredentials.IsDigest(digest))
                    return Reply(400, "invalid_input");
                return verify(account, digest) switch
                {
                    AuthenticationFailure.None => Reply(200, "verified"),
                    AuthenticationFailure.AccountDisabled => Reply(403, "account_disabled"),
                    _ => Reply(401, "invalid_credentials")
                };
            }
            catch (JsonException) { return Reply(400, "invalid_json"); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return Reply(408, "request_timeout"); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // 不记录正文、账号、摘要或可能夹带凭据的异常消息。
                failure?.Invoke(error.GetType().Name);
                return Reply(503, "unavailable");
            }
            finally { requests.Release(); }
        });
    }
}
