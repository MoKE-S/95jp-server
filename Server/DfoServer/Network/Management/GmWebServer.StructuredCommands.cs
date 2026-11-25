// 定级：一级（窄管理用例身份及审计）。只接固定动作，不能传任意命令行。
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;
internal static partial class GmWebServer
{
    internal sealed record CharacterCommandBody(string Account, string Name, int CharacterId, bool? Confirm, long Value = 0);
    internal sealed record NoticeBody(string Target, string Text, bool? Confirm);
    internal sealed record LuckyBody(bool Enabled, bool? Confirm);
    static void MapStructuredCommands(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/lucky-professions", () => Reply(data.Command("lucky-professions status")));
        app.MapPost("/api/lucky-professions", (HttpContext http, LuckyBody b) => b.Confirm != true ? Bad("需要确认全服操作") :
            Run(http, data, "lucky-professions", "*", "*", "lucky-professions " + (b.Enabled ? "on" : "off"), null));
        app.MapPost("/api/notice", (HttpContext http, NoticeBody b) =>
        {
            if (b.Confirm != true || !Token.IsMatch(b.Target ?? "") || string.IsNullOrWhiteSpace(b.Text) ||
                b.Text.Length > 600 || b.Text.Any(char.IsControl)) return Bad("公告目标或正文无效");
            return Run(http, data, "notice", "*", b.Target!, "notice " + b.Target! + " " + b.Text, null);
        });
        foreach (string action in new[] { "contract", "gold-card", "sync-skills" })
        {
            string operation = action;
            app.MapPost("/api/" + operation, (HttpContext http, CharacterCommandBody b) =>
            {
                if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
                if (b.CharacterId is < 1 or > ushort.MaxValue || b.Value < 0 ||
                    operation == "contract" && b.Value > int.MaxValue || operation == "gold-card" && b.Value > 3650 ||
                    operation == "sync-skills" && b.Value != 0) return Bad("角色身份或操作参数无效");
                var identity = data.ResolveCharacter((ushort)b.CharacterId, b.Account, b.Name);
                if (identity is null) return Bad("角色身份已变化，请重新读取");
                try
                {
                    var result = data.ManageStructuredCharacter(operation, b.Account, b.Name, b.CharacterId, b.Value);
                    data.Audit.Append(new(DateTimeOffset.Now, Operator(http), operation, b.Account + "/" + b.Name,
                        operation, true, "", "", "committed"));
                    return Results.Json(new { ok = true, data = result });
                }
                catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
                { return Bad(error.Message); }
            });
        }
    }
}
