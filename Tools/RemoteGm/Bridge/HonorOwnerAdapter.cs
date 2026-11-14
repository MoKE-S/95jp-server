// 定级：一级（原UI角色身份解析后交给游戏owner；桥不直接写存档）。
using System.Net.Http.Json;
using System.Text.Json;

internal sealed record HonorCharacter(int Id, string Account, string Name);

internal sealed class HonorOwnerAdapter(HttpClient game, Func<string, HonorCharacter?> resolve)
{
    public async Task<IResult> HandleAsync(HttpContext context)
    {
        bool write = context.Request.Method == "POST";
        string key;
        int level = 0;
        if (write)
        {
            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(context.Request.Body,
                    new JsonDocumentOptions { MaxDepth = 8 }, context.RequestAborted);
            }
            catch (JsonException)
            {
                return Error("荣誉等级请求格式无效", 400);
            }
            using (document)
            {
                var body = document.RootElement;
                if (body.ValueKind != JsonValueKind.Object ||
                    body.EnumerateObject().GroupBy(x => x.Name, StringComparer.Ordinal).Any(x => x.Count() != 1) ||
                    body.EnumerateObject().Any(x => x.Name is not ("character" or "level" or "confirm")))
                    return Error("荣誉等级请求字段无效", 400);
                if (!body.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True)
                    return Error("需要确认后才写入", 400);
                if (!body.TryGetProperty("level", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out level) || level is < 0 or > 289)
                    return Error("荣誉等级要填0–289的整数", 400);
                if (!body.TryGetProperty("character", out var character) || character.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                    return Error("角色标识无效", 400);
                key = character.ValueKind == JsonValueKind.String ? character.GetString()! : character.GetRawText();
            }
        }
        else
        {
            key = context.Request.Query["character"].ToString();
        }
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256)
            return Error("角色标识无效", 400);
        var target = resolve(key);
        if (target is null || target.Id is < 1 or > ushort.MaxValue)
            return Error("无法确认角色身份，请刷新后重试", 400);

        // 解析时的ID由游戏在当前账号owner内再次复验；改名、删除或同名新角色不能误领旧请求。
        using var request = write
            ? new HttpRequestMessage(HttpMethod.Post, "/api/proficiency")
            {
                Content = JsonContent.Create(new { account = target.Account, name = target.Name,
                    characterId = target.Id, level, confirm = true })
            }
            : new HttpRequestMessage(HttpMethod.Get,
                $"/api/characters/{Uri.EscapeDataString(target.Account)}/{Uri.EscapeDataString(target.Name)}/proficiency?characterId={target.Id}");
        if (write)
            request.Headers.Add("X-GM-Request", "1");
        using var response = await game.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return Error("游戏服务尚未接入荣誉等级管理，本次未写入", 503);
        using var reply = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(context.RequestAborted),
            cancellationToken: context.RequestAborted);
        var root = reply.RootElement;
        if (!response.IsSuccessStatusCode || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            return Error(root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()! : "荣誉等级操作未完成，请刷新确认后重试", (int)response.StatusCode >= 400 ? (int)response.StatusCode : 400);
        if (!root.TryGetProperty("data", out var data) || data.GetProperty("id").GetInt32() != target.Id)
            throw new InvalidDataException("Game owner reply identity mismatch");
        // 与原21页使用的S5A9Honor字典保持同形；数值取本次提交回执，不另读库覆盖回执。
        return Results.Json(new { success = true,
            honor = new { level = data.GetProperty("level").GetUInt32(), experience = data.GetProperty("experience").GetUInt64(), hasRow = true, maximum = 289 },
            text = write ? "荣誉等级已由游戏服务提交；重新选择角色后刷新。"
                : $"荣誉等级 {data.GetProperty("level")} · 本级经验 {data.GetProperty("experience")}" });
    }

    static IResult Error(string message, int status) => Results.Json(new { success = false, error = message }, statusCode: status);
}
