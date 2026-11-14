// 定级：一级（原容量界面交游戏库存owner提交，保留共享仓库和角色版本合同）。
using System.Net.Http.Json;
using System.Text.Json;

internal sealed class CapacityOwnerAdapter(HttpClient game, Func<string, GmCharacter?> resolve)
{
    public async Task<IResult> HandleAsync(HttpContext context)
    {
        bool write = context.Request.Method == "POST";
        string key, operation = "";
        if (write)
        {
            JsonDocument document;
            try { document = await JsonDocument.ParseAsync(context.Request.Body, new JsonDocumentOptions { MaxDepth = 8 }, context.RequestAborted); }
            catch (JsonException) { return Error("扩容请求格式无效", 400); }
            using (document)
            {
                var body = document.RootElement;
                if (body.ValueKind != JsonValueKind.Object ||
                    body.EnumerateObject().GroupBy(x => x.Name, StringComparer.Ordinal).Any(x => x.Count() != 1) ||
                    body.EnumerateObject().Any(x => x.Name is not ("character" or "op" or "confirm")))
                    return Error("扩容请求字段无效", 400);
                if (!body.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True)
                    return Error("需要确认后才写入", 400);
                if (!body.TryGetProperty("op", out var op) || op.ValueKind != JsonValueKind.String ||
                    op.GetString() is not ("vault" or "account-cargo" or "bag" or "avatar" or "gold-limit" or "auction-limit"))
                    return Error("不认识的扩容项", 400);
                operation = op.GetString()!;
                if (!body.TryGetProperty("character", out var character) || character.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                    return Error("角色标识无效", 400);
                key = character.ValueKind == JsonValueKind.String ? character.GetString()! : character.GetRawText();
            }
        }
        else key = context.Request.Query["character"].ToString();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256)
            return Error("角色标识无效", 400);
        var target = resolve(key);
        if (target is null || target.Id is < 1 or > ushort.MaxValue)
            return Error("无法确认角色身份，请刷新后重试", 400);
        using var request = write
            ? new HttpRequestMessage(HttpMethod.Post, "/api/capacity")
            { Content = JsonContent.Create(new { account = target.Account, name = target.Name, characterId = target.Id, op = operation, confirm = true }) }
            : new HttpRequestMessage(HttpMethod.Get,
                $"/api/characters/{Uri.EscapeDataString(target.Account)}/{Uri.EscapeDataString(target.Name)}/capacity?characterId={target.Id}");
        if (write) request.Headers.Add("X-GM-Request", "1");
        using var response = await game.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return Error("游戏服务尚未接入容量管理，本次未写入", 503);
        using var reply = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(context.RequestAborted), cancellationToken: context.RequestAborted);
        var root = reply.RootElement;
        if (!response.IsSuccessStatusCode || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            return Error(root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()! : "扩容操作未完成，请刷新确认后重试", (int)response.StatusCode >= 400 ? (int)response.StatusCode : 400);
        var data = root.GetProperty("data");
        if (data.GetProperty("id").GetInt32() != target.Id) throw new InvalidDataException("Game owner reply identity mismatch");
        return Results.Json(new { success = true, limits = data.GetProperty("limits").Clone(),
            text = write ? "扩容设置已由游戏服务提交；重新选择角色后刷新。" : "" });
    }

    static IResult Error(string message, int status) => Results.Json(new { success = false, error = message }, statusCode: status);
}
