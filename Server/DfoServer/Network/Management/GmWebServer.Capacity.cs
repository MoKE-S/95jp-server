using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal sealed record CapacityBody(string Account, string Name, int CharacterId, string Op, bool? Confirm);

    static void MapCapacityOperations(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/characters/{account}/{name}/capacity", (string account, string name, int characterId) =>
            !Token.IsMatch(account) || !Token.IsMatch(name) || characterId is < 1 or > ushort.MaxValue
                ? Bad("账号、角色名或角色ID无效")
                : Reply(data.Command($"account {account} capacity {name} {characterId}")));
        app.MapPost("/api/capacity", (HttpContext http, CapacityBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad)
                return bad;
            if (body.CharacterId is < 1 or > ushort.MaxValue ||
                body.Op is not ("vault" or "account-cargo" or "bag" or "avatar" or "gold-limit" or "auction-limit"))
                return Bad("角色ID或扩容项无效");
            string query = $"account {body.Account} capacity {body.Name} {body.CharacterId}";
            return Run(http, data, "capacity", body.Account, body.Name, query + " " + body.Op, query);
        });
    }
}
