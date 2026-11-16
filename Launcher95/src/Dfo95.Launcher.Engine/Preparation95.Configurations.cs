// 定级：一级（受管配置归属与同一准备事务的恢复/收存）；保留个人INI原字节。
namespace Dfo95.Launcher.Engine;

public sealed partial class Preparation95
{
    private const string InactiveConfigurations = ".95jp-launcher/configs/inactive/";
    private static string ConfigName(PluginDefinition95 plugin) => Path.ChangeExtension(plugin.FileName, ".ini");
    private static bool IsManagedConfiguration(string file) => file is "client.ini" or "DisplayCompat.ini" ||
        PluginSelection95.Catalog.Any(plugin => file == ConfigName(plugin) || file == InactiveConfigurations + ConfigName(plugin));

    private static byte[] InitialConfiguration(string file)
    {
        using var stream = typeof(Preparation95).Assembly.GetManifestResourceStream("Dfo95.Launcher.Engine.PluginDefaults." + file)
            ?? throw new LauncherFailure("plugin_config_missing", "当前包缺少插件初始配置，请修复登录器后重试。");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray();
    }

    private IEnumerable<Change> ConfigChanges(HashSet<string> selected)
    {
        foreach (var plugin in PluginSelection95.Catalog)
        {
            var file = ConfigName(plugin);
            // 显示INI已经由原几何配置事务处理，不另造第二份改写。
            if (file == "DisplayCompat.ini") continue;
            var inactive = InactiveConfigurations + file;
            var activeBytes = Existing(Managed(file)); var inactiveBytes = Existing(Managed(inactive));
            if (selected.Contains(plugin.FileName))
            {
                if (activeBytes is not null) continue;
                yield return new(file, null, inactiveBytes ?? InitialConfiguration(file));
                if (inactiveBytes is not null) yield return new(inactive, inactiveBytes, null);
            }
            else if (activeBytes is not null)
            {
                // 停用时当前配置是最新个人设置；旧收存的替换也在同一journal中可逆。
                yield return new(inactive, inactiveBytes, activeBytes);
                yield return new(file, activeBytes, null);
            }
        }
    }
}
