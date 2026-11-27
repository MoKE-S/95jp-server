using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal const string PvfKeyRoute = "/client/pvf/key";

    static void MapClientPvfKey(WebApplication app, int clientPort, int managementPort, IPAddress? clientAddress,
        ServerOptions? options, Func<string, string, AuthenticationFailure>? verify, Action<string>? failure)
    {
        string? salt = options?.GetPvfServerSalt();
        var requests = new SemaphoreSlim(2, 2);
        app.Lifetime.ApplicationStopped.Register(requests.Dispose);

        // 先认领此 POST 的实际监听端口，避免管理口的 Host/请求头检查把 404 变为 403。
        app.MapWhen(context => HttpMethods.IsPost(context.Request.Method) && context.Request.Path == PvfKeyRoute,
            branch => branch.Run(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.Pragma = "no-cache";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                var reply = await IssueAsync(context);
                await reply.ExecuteAsync(context);
            }));

        async Task<IResult> IssueAsync(HttpContext context)
        {
            if (clientPort <= 0 || context.Connection.LocalPort != clientPort || clientPort == managementPort)
                return RejectPvfKey(404, "not_found");
            if (salt is null || options is null)
                return RejectPvfKey(404, "not_configured");
            if (!IsPvfKeyClientOrigin(context, clientAddress, clientPort))
                return RejectPvfKey(403, "forbidden");
            if (verify is null) return RejectPvfKey(503, "unavailable");

            // 独立于旧账号核验，慢正文及派生各占本端点的配额，繁忙时仅拒绝当前请求。
            if (!requests.Wait(0)) return RejectPvfKey(429, "busy");
            try
            {
                if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType) ||
                    !contentType.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
                    return RejectPvfKey(415, "content_type");
                if (context.Request.ContentLength is not (> 0 and <= 1024))
                    return RejectPvfKey(413, "body_length");

                (string Account, string Digest, string Nonce)? input;
                using (var read = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
                {
                    read.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        using var document = await JsonDocument.ParseAsync(context.Request.Body,
                            new JsonDocumentOptions { MaxDepth = 4 }, read.Token);
                        input = ReadPvfKeyInput(document.RootElement);
                    }
                    catch (JsonException) { return RejectPvfKey(400, "invalid_input"); }
                    catch (InvalidOperationException) { return RejectPvfKey(400, "invalid_input"); }
                    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                    {
                        return RejectPvfKey(408, "request_timeout");
                    }
                }

                if (input is not { } credentials) return RejectPvfKey(400, "invalid_input");
                context.RequestAborted.ThrowIfCancellationRequested();
                switch (verify(credentials.Account, credentials.Digest))
                {
                    case AuthenticationFailure.AccountDisabled:
                        return RejectPvfKey(403, "account_disabled");
                    case AuthenticationFailure.None:
                        return Results.Json(new
                        {
                            ok = true,
                            code = "issued",
                            keyVersion = 1,
                            serverSalt = salt,
                            allowPlaintextFallback = options.PvfAllowPlaintextFallback,
                            serverBinding = BindPvfKey(salt, options.AdvertisedAddress, options.ChannelPort, credentials.Nonce)
                        });
                    default:
                        return RejectPvfKey(401, "invalid_credentials");
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // 异常消息可能来自凭据读取，不传给日志或客户端。
                failure?.Invoke(error.GetType().Name);
                return RejectPvfKey(503, "unavailable");
            }
            finally { requests.Release(); }
        }
    }

    static IResult RejectPvfKey(int status, string code) => Results.Json(new { ok = false, code }, statusCode: status);

    static bool IsPvfKeyClientOrigin(HttpContext context, IPAddress? advertised, int clientPort)
    {
        string host = context.Request.Host.Host;
        var peer = context.Connection.RemoteIpAddress;
        var listener = context.Connection.LocalIpAddress;
        bool localhost = peer is not null && IPAddress.IsLoopback(NormalizeAddress(peer)) &&
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
        bool allowed = false;
        if (IPAddress.TryParse(host, out var address))
        {
            address = NormalizeAddress(address);
            allowed = listener is not null && address.Equals(NormalizeAddress(listener)) ||
                advertised is not null && address.Equals(NormalizeAddress(advertised)) &&
                (context.Request.Host.Port ?? 80) == clientPort;
        }
        string? origin = context.Request.Headers.Origin;
        return (localhost || allowed) && (origin is null || origin == "http://" + context.Request.Host.Value);
    }

    static (string Account, string Digest, string Nonce)? ReadPvfKeyInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? account = null, digest = null, nonce = null;
        foreach (var field in root.EnumerateObject())
        {
            if (field.Value.ValueKind != JsonValueKind.String) return null;
            switch (field.Name)
            {
                case "account" when account is null: account = field.Value.GetString(); break;
                case "digest" when digest is null: digest = field.Value.GetString(); break;
                case "clientNonce" when nonce is null: nonce = field.Value.GetString(); break;
                default: return null;
            }
        }
        return account is not null && digest is not null && nonce is not null &&
            LoginCredentials.IsAccount(account) && LoginCredentials.IsDigest(digest) &&
            nonce.Length == 32 && nonce.All(char.IsAsciiHexDigit)
            ? (account, digest, nonce) : null;
    }

    static string BindPvfKey(string salt, string advertisedAddress, int channelPort, string nonce)
    {
        byte[] message = Encoding.UTF8.GetBytes("Dfo95-Server-Bind-v1|" + advertisedAddress + ":" +
            channelPort.ToString(CultureInfo.InvariantCulture) + "|" + nonce.ToLowerInvariant());
        Span<byte> key = stackalloc byte[32];
        try
        {
            Convert.FromHexString(salt, key, out _, out _);
            return Convert.ToHexStringLower(HMACSHA256.HashData(key, message));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
