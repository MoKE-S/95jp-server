using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal sealed record ProficiencyBody(string Account, string Name, int CharacterId, int Level, bool? Confirm);

    static void MapProficiencyOperations(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/characters/{account}/{name}/proficiency", (string account, string name, int characterId) =>
            !Token.IsMatch(account) || !Token.IsMatch(name) || characterId is < 1 or > ushort.MaxValue
                ? Bad("账号、角色名或角色ID无效")
                : Reply(data.Command($"account {account} proficiency {name} {characterId}")));
        app.MapPost("/api/proficiency", (HttpContext http, ProficiencyBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad)
                return bad;
            if (body.CharacterId is < 1 or > ushort.MaxValue || body.Level is < 0 or > 289)
                return Bad("角色ID或荣誉等级无效");
            string query = $"account {body.Account} proficiency {body.Name} {body.CharacterId}";
            return Run(http, data, "proficiency", body.Account, body.Name,
                query + " " + body.Level, query);
        });
    }
}
