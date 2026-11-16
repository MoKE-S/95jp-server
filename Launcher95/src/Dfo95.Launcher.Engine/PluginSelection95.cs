// 定级：一级（所选原生插件身份与加载阶段）；这里只规划配置，不加载DLL。
using System.Security.Cryptography;

namespace Dfo95.Launcher.Engine;

internal sealed record PluginDefinition95(string FileName, string Name, string Stage, bool Required, string Description)
{
    public string IniSection => Stage == "startupPlugins" ? "StartupPlugins" : "Plugins";
}
public sealed record LauncherPlugin95(string FileName, string Name, string Stage, bool Required, bool Enabled,
    bool Available, string Integrity, string Description);
public sealed record PluginSelectionReport95(LauncherPlugin95[] Plugins, string Message);

internal static class PluginSelection95
{
    // 本版CharacterScore/95Helper在同步startup线程要求GameNative安装状态为1。
    // GameNative须先于依赖者初始化；AutoFire/DpsMeter仍沿后续Plugins阶段。
    internal static readonly PluginDefinition95[] Catalog =
    [
        new("MultiInstance.dll", "客户端多开", "startupPlugins", false, "让独立客户端副本同时运行。"),
        new("DisplayCompat.dll", "显示兼容", "startupPlugins", true, "使用配套的角色显示、动作与地图资源。"),
        new("GameNative.dll", "原生通信", "startupPlugins", true, "连接95原生游戏数据通路。"),
        new("SupportCompanion.dll", "支援兵", "startupPlugins", false, "原版支援兵客户端扩展。"),
        new("CharacterScore.dll", "战力显示", "startupPlugins", false, "显示角色战力相关信息。"),
        new("95Helper.dll", "95辅助", "startupPlugins", false, "沿用原版95辅助插件。"),
        new("AutoFire.dll", "按键连发", "plugins", false, "使用原版按键连发功能。"),
        new("DpsMeter.dll", "伤害统计", "plugins", false, "使用原版伤害统计展示。")
    ];

    internal static string? Validate(string[]? selected)
    {
        if (selected is null) return null;
        if (selected.Length > Catalog.Length) return "插件选择数量无效。";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in selected)
        {
            if (string.IsNullOrEmpty(file) || !Catalog.Any(item => item.FileName.Equals(file, StringComparison.OrdinalIgnoreCase)))
                return "插件选择包含不支持的项目。";
            if (!seen.Add(file)) return "插件选择存在重复项目。";
        }
        return Catalog.Any(item => item.Required && !seen.Contains(item.FileName))
            ? "显示兼容和原生通信必须启用。" : null;
    }

    internal static bool IsPlugin(string file) => Catalog.Any(item => item.FileName.Equals(file, StringComparison.OrdinalIgnoreCase));

    internal static (bool Available, string Integrity) Inspect(string root, string file, IReadOnlyDictionary<string, string> fingerprints)
    {
        if (!fingerprints.TryGetValue(file, out var expected)) return (false, "notInManifest");
        var path = Path.Combine(root, file);
        if (!File.Exists(path)) return (false, "missing");
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return (false, "alias");
            // 这是可恢复的只读展示快照；准备/启动还会在Read租约内重新核身份。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase)
                ? (true, "verified") : (false, "mismatch");
        }
        catch (IOException) { return (false, "unreadable"); }
        catch (UnauthorizedAccessException) { return (false, "unreadable"); }
    }
}
