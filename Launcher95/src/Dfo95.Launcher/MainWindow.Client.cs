// 定级：一级（所选工作区/策略绑定与原Host空闲收尾）；发现目录不授予启动资格。
using System.IO;
using System.Text.Json;
using System.Windows;

namespace Dfo95.Launcher;

public partial class MainWindow
{
    private bool _portableClient;
    private string _originDirectory = ClientLocator95.OriginDirectory();
    private string ClientLocationPath => Path.Combine(_userDataDirectory, "client-location.json");

    private async Task BindPortableClientAsync(string root)
    {
        root = Path.GetFullPath(root);
        if (!ClientLocator95.IsClient(root)) throw new InvalidOperationException("此目录缺少配套客户端或配置，请选择完整的魔界大战客户端文件夹。");
        // 先读新设置；失败时原Host和原绑定仍保留。
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "launcher-settings.json")));
        var settings = json.RootElement;
        string host = settings.GetProperty("gameHost").GetString()!;
        string directoryPort = settings.GetProperty("directoryPort").ToString();
        string geometry = settings.GetProperty("geometryUri").GetString()!;
        int native = settings.GetProperty("nativePort").GetInt32(), web = settings.GetProperty("webPort").GetInt32();
        if (_host.IsRunning) await _host.CloseIdle(); // 不按时间抛弃旧请求，也不停止原游戏。
        _ready = false; _prepared = false; _pluginsLoaded = false;
        _plugins.Clear(); _savedPlugins.Clear(); PluginListPanel.Children.Clear();
        ClientPath.Text = root; GameHost.Text = host; DirectoryPort.Text = directoryPort; GeometryUri.Text = geometry;
        _nativePort = native; _webPort = web; ServerHostLabel.Text = host;
        _host.Start(Path.Combine(root, "workspace-policy.json"), root);
        await _host.Call("initialize"); _ready = true;
        await LoadPlugins();
        StatusText.Text = _pluginsLoaded ? "客户端已连接，输入账号密码即可进入游戏。" : "客户端清单读取失败，请检查目录后重新读取。";
        _timer.Start();
        try
        {
            Directory.CreateDirectory(_userDataDirectory);
            File.WriteAllText(ClientLocationPath, JsonSerializer.Serialize(new { clientDirectory = Path.GetRelativePath(_originDirectory, root) }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.WriteLine("Client preference not saved: " + ex.GetType().Name); }
    }
    private async Task SelectPortableClientAsync(string root) => await Work(() => BindPortableClientAsync(root));
}
