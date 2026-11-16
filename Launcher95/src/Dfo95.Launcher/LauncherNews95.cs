using System.IO;
using System.Text.Json;

namespace Dfo95.Launcher;

public sealed record LauncherNewsItem95(string Id, string Category, string Title, string Summary, string Body, string? Date = null);
public sealed record LauncherNewsReport95(IReadOnlyList<LauncherNewsItem95> Items, string? Message);

public static class LauncherNews95
{
    public static LauncherNewsReport95 Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 128 * 1024) return new([], "公告文件较大，请精简后重新读取。");
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            if (!json.RootElement.TryGetProperty("items", out var rows) || rows.ValueKind != JsonValueKind.Array)
                return new([], "公告内容格式有误，可修正后重新读取。");
            var items = new List<LauncherNewsItem95>();
            foreach (var row in rows.EnumerateArray().Take(50))
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                string Text(string key, int limit) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    ? (value.GetString() ?? "")[..Math.Min(value.GetString()?.Length ?? 0, limit)] : "";
                var title = Text("title", 120); if (string.IsNullOrWhiteSpace(title)) continue;
                string category = Text("category", 12);
                items.Add(new(Text("id", 64), category is "更新" or "指南" ? category : "综合", title,
                    Text("summary", 160), Text("body", 12000), Text("date", 32)));
            }
            return new(items, items.Count == 0 ? "暂无公告" : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            System.Diagnostics.Trace.WriteLine("Announcement read failed: " + ex.GetType().Name);
            return new([], "公告暂不可用，可重新读取；账号功能可以正常使用。");
        }
    }
}
