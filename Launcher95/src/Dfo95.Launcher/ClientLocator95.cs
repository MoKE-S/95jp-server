// 定级：二级（有限目录发现）；实际绑定与文件身份由原Host/Engine校验。
using System.IO;
using System.Text.Json;

namespace Dfo95.Launcher;

public static class ClientLocator95
{
    public static string OriginDirectory()
    {
        var args = Environment.GetCommandLineArgs();
        for (int i = 1; i + 1 < args.Length; i++)
            if (args[i] == "--launcher-origin" && Path.IsPathFullyQualified(args[i + 1]))
                return Path.GetDirectoryName(Path.GetFullPath(args[i + 1]))!;
        return AppContext.BaseDirectory;
    }
    public static bool IsClient(string root) => Directory.Exists(root) &&
        new[] { "ARAD.exe", "workspace-policy.json", "launcher-settings.json", ".95-rebuild-workspace.json" }
            .All(name => File.Exists(Path.Combine(root, name)));

    public static string? Find(string originDirectory, string? remembered)
    {
        var root = Path.GetFullPath(originDirectory);
        var candidates = new List<string> { root };
        foreach (var name in new[] { "魔界大战95客户端", "client", "客户端" }) candidates.Add(Path.Combine(root, name));
        var parent = Directory.GetParent(root)?.FullName;
        if (parent is not null)
        {
            candidates.Add(parent);
            foreach (var name in new[] { "魔界大战95客户端", "client", "客户端" }) candidates.Add(Path.Combine(parent, name));
        }
        if (!string.IsNullOrWhiteSpace(remembered))
        {
            try { candidates.Add(Path.GetFullPath(remembered, root)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { }
        }
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(IsClient);
    }
    public static string? ReadRemembered(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            return json.RootElement.TryGetProperty("clientDirectory", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }
}
