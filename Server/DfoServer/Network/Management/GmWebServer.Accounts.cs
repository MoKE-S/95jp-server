using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Text.Json;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal sealed record AccountWriteBody(string Account, string? Password, long Revision, bool? Disabled, bool? Confirm, string? ConfirmAccount = null);
    static readonly JsonSerializerOptions AccountWriteJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
    const int AccountWriteMaxBytes = 1024;

    static async Task<JsonDocument?> ReadAccountWriteAsync(HttpContext context)
    {
        byte[] buffer = new byte[AccountWriteMaxBytes + 1];
        int count = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, context.RequestAborted);
        return count is > 0 and <= AccountWriteMaxBytes
            ? JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 4 })
            : null;
    }
    static void MapAccounts(WebApplication app, IGmWebData data)
    {
        app.MapPost("/api/accounts/{operation}", (HttpContext http, string operation, AccountWriteBody body) =>
            WriteAccount(http, data, operation, body));
    }

    static IResult WriteAccount(HttpContext http, IGmWebData data, string operation, AccountWriteBody body)
    {
        if (body.Confirm != true || operation is not ("register" or "password" or "status" or "delete")) return Bad("需要明确账号操作并确认");
        if (operation == "delete" && !string.Equals(body.ConfirmAccount, body.Account, StringComparison.Ordinal))
            return Bad("确认账号与目标不一致");
        try
        {
            var result = data.ManageAccount(operation, body.Account, body.Password, body.Revision, body.Disabled);
            // 审计只记录目标与操作，禁止记录密码或派生凭据。
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-" + operation, body.Account, operation, true, "", "", "OK"));
            return Results.Json(new { ok = true, data = result });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-" + operation, body.Account, operation, false, "", "", error.Message));
            return Bad(error.Message);
        }
    }
}
