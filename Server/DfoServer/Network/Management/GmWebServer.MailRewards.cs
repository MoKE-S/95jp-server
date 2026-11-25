// 定级：一级（外部请求归属与回执）。公共GM入口只占gm域，CDK核销从游戏内事务参与入口调用。
using DfoServer.Game.Mailbox;
using System.Data.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;
internal static partial class GmWebServer
{
    static void MapMailRewardOperations(WebApplication app, IGmWebData data)
    {
        IResult Send(HttpContext http, bool? confirm, MailRewardRequest request)
        {
            if (confirm != true || request.Source != "gm") return Bad("请确认GM发奖；外部入口仅允许gm来源");
            try
            {
                request = request.Normalize();
                var receipt = data.DeliverMailReward(request);
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "mail-" + request.Kind,
                    request.Account + "/" + request.Name, request.Source + ":" + request.RequestId,
                    true, "", "", receipt.Replayed ? "replayed" : "committed"));
                return Results.Json(new { ok = true, data = receipt });
            }
            catch (Exception error) when (error is DbException or IOException)
            { return Results.Json(new { ok = false, uncertain = true, request.Source, request.RequestId,
                error = "发奖结果待确认，请凭原请求号查询；不要生成新号重发" }, statusCode: 503); }
            catch (MailRewardConflict error) { return Results.Json(new { ok = false, error = error.Message }, statusCode: 409); }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
            { return Bad(error.Message); }
        }
        app.MapPost("/api/mail/item", (HttpContext http, MailItemBody b) => Send(http, b.Confirm,
            new(b.Source, b.RequestId ?? "", b.Account, b.Name, b.CharacterId, "item", b.ItemId, b.Count, b.Upgrade,
                b.Refine, b.Amp, b.Unseal == true, b.Ability, b.ClearPeriod == true, b.Expire, b.Quality)));
        app.MapPost("/api/mail/gold", (HttpContext http, MailGoldBody b) => Send(http, b.Confirm,
            new(b.Source, b.RequestId ?? "", b.Account, b.Name, b.CharacterId, "gold", Gold: b.Gold, Text: b.Text)));
        app.MapPost("/api/mail/set", (HttpContext http, MailSetBody b) => Send(http, b.Confirm,
            new(b.Source, b.RequestId ?? "", b.Account, b.Name, b.CharacterId, "set", Upgrade: b.Upgrade,
                Refine: b.Refine, SetIndex: b.SetIndex, Members: b.Members)));
        app.MapGet("/api/mail/requests/{source}/{requestId}", (string source, string requestId) =>
        {
            try
            {
                var receipt = data.ReadMailReward(source, requestId);
                // 未见回执不代表在途请求不会提交，调用方须保留原请求号继续查询/显式重试。
                return receipt is null ? Results.Json(new { ok = true, data = new { state = "not-observed", source, requestId } })
                    : Results.Json(new { ok = true, data = receipt });
            }
            catch (ArgumentException error) { return Bad(error.Message); }
        });
    }
}
