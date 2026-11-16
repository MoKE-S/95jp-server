using System.Text.Json;
using DfoServer.Game.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal const string PlayerPasswordRoute = "/client/account/change-password";

    internal static void MapClientPlayerPassword(WebApplication app, int clientPort,
        Func<string, string, string, PlayerPasswordChangeStatus>? change, Action<string>? failure)
    {
        var requests = new SemaphoreSlim(2, 2);
        app.Lifetime.ApplicationStopped.Register(requests.Dispose);
        app.MapPost(PlayerPasswordRoute, async (HttpContext context) =>
        {
            IResult Reply(int status, string code) => Results.Json(new { ok = status == 200, code }, statusCode: status);
            if (clientPort <= 0 || context.Connection.LocalPort != clientPort) return Reply(404, "not_found");
            if (change is null) return Reply(503, "unavailable");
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
                if (fields.Length != 3 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 3 ||
                    fields.Any(x => x.Name is not ("account" or "currentDigest" or "newDigest") || x.Value.ValueKind != JsonValueKind.String))
                    return Reply(400, "invalid_input");
                string account = doc.RootElement.GetProperty("account").GetString()!;
                string current = doc.RootElement.GetProperty("currentDigest").GetString()!;
                string next = doc.RootElement.GetProperty("newDigest").GetString()!;
                if (!LoginCredentials.IsAccount(account) || !LoginCredentials.IsDigest(current) || !LoginCredentials.IsDigest(next))
                    return Reply(400, "invalid_input");
                return change(account, current, next) switch
                {
                    PlayerPasswordChangeStatus.Changed => Reply(200, "password_changed"),
                    PlayerPasswordChangeStatus.Disabled => Reply(403, "account_disabled"),
                    PlayerPasswordChangeStatus.Online => Reply(409, "account_online"),
                    PlayerPasswordChangeStatus.Conflict => Reply(409, "credential_changed"),
                    _ => Reply(401, "invalid_credentials")
                };
            }
            catch (JsonException) { return Reply(400, "invalid_json"); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return Reply(408, "request_timeout"); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failure?.Invoke(error.GetType().Name);
                return Reply(503, "result_unconfirmed");
            }
            finally { requests.Release(); }
        });
    }
}
