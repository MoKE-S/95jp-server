using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Input;
using System.Reflection;
using Microsoft.Win32;
using Dfo95.Contracts;

namespace Dfo95.Launcher;
public partial class MainWindow : Window
{
    private sealed class PluginRow
    {
        public required string FileName { get; init; }
        public required string Name { get; init; }
        public required string Stage { get; init; }
        public required string Description { get; init; }
        public bool Required { get; init; }
        public bool Enabled { get; set; }
        public bool Available { get; set; }
        public string? Integrity { get; init; }
        public required CheckBox Box { get; init; }
        public required TextBlock Status { get; init; }
    }

    private readonly HostClient95 _host = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly List<PluginRow> _plugins = [];
    private readonly HashSet<string> _savedPlugins = new(StringComparer.Ordinal);
    private bool _busy, _ready, _prepared, _owned, _closing;
    private bool _pluginsLoaded, _registerPage, _cancelLogin;
    private bool _backgroundRefresh;
    private long _profileRevision;
    private readonly LoginAttempt95 _login;
    private string _userDataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoJie95", "Launcher", "user");
    private string UserSettingsPath => Path.Combine(_userDataDirectory, "launcher-user.json");
    private int _nativePort = 23120, _webPort = 23104;

    public MainWindow() { InitializeComponent(); _login = new LoginAttempt95(_host.Call); VersionLabel.Text = "魔界大战 · " + (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "版本未知"); _timer.Tick += async (_, _) => { if (_ready && !_busy) await Refresh(); }; }

    // 合同：可选插件清单属于 LauncherProfile 本身，不在 args 外层；未加载插件时给 null（沿实际 client.ini）。
    private object Profile()
    {
        List<string>? plugins = _pluginsLoaded ? SelectedPlugins() : null;
        return new { clientDirectory = ClientPath.Text, gameHost = GameHost.Text, directoryPort = int.TryParse(DirectoryPort.Text, out var p) ? p : 0, nativePort = _nativePort, webPort = _webPort, geometryUri = GeometryUri.Text, enabledPlugins = plugins };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadNews();
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width - 16);
        MinHeight = Math.Min(MinHeight, workArea.Height - 16);
        Width = Math.Min(Width, workArea.Width - 16);
        Height = Math.Min(Height, workArea.Height - 16);
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;
        _busy = true;
        try
        {
            LoadRememberedAccount();
            using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "launcher-settings.json"))); var profile = settings.RootElement;
            _portableClient = profile.TryGetProperty("portableClient", out var portable) && portable.ValueKind == JsonValueKind.True;
            if (_portableClient)
            {
                var found = ClientLocator95.Find(_originDirectory, ClientLocator95.ReadRemembered(ClientLocationPath));
                if (found is null)
                {
                    ClientPath.Text = "";
                    StatusText.Text = "请选择客户端文件夹；登录器可与客户端放在一起或相邻目录。";
                    PluginSummary.Text = "请先选择客户端";
                    return;
                }
                await BindPortableClientAsync(found);
                return;
            }

            ClientPath.Text = profile.GetProperty("clientDirectory").GetString(); GameHost.Text = profile.GetProperty("gameHost").GetString(); DirectoryPort.Text = profile.GetProperty("directoryPort").ToString(); GeometryUri.Text = profile.GetProperty("geometryUri").GetString();
            _nativePort = profile.GetProperty("nativePort").GetInt32(); _webPort = profile.GetProperty("webPort").GetInt32();
            // A/B 副本身份只来自部署 JSON 的可选字段，不从标题或路径猜。
            if (profile.TryGetProperty("workspaceLabel", out var label) && label.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(label.GetString())) WorkspaceLabel.Text = "云服登录器 · " + label.GetString();
            ServerHostLabel.Text = GameHost.Text;
            _host.Start(Path.Combine(AppContext.BaseDirectory, "workspace-policy.json")); await _host.Call("initialize"); _ready = true;
            StatusText.Text = "就绪，输入账号密码即可进入游戏。"; _timer.Start();
            await LoadPlugins();
        }
        catch (Exception) { StatusText.Text = "登录器未能就绪，请关闭后重新打开。"; }
        finally { _busy = false; UpdateButtons(); }
    }

    // ---------- 插件清单（由服务端结果驱动，不本地编造） ----------
    private async Task LoadPlugins()
    {
        if (!_ready) return;
        try
        {
            var result = await _host.Call("plugins", new { profile = Profile() });
            BuildPluginRows(result);
            _pluginsLoaded = true;
            PluginSummary.Text = $"共 {_plugins.Count} 个插件；必需项已锁定，可选项由你决定。";
        }
        catch (Exception ex)
        {
            _pluginsLoaded = false;
            _plugins.Clear();
            PluginListPanel.Children.Clear();
            PluginSummary.Text = "插件清单暂不可用";
            // 后台尚未提供 plugins（核心未就绪）时如实提示，不显示假的已启用状态，也不影响登录/注册/准备。
            PluginMessage.Text = "读取插件清单未完成：" + ex.Message + "。请确认客户端目录，或修正后重新读取。";
        }
        finally { UpdateButtons(); }
    }

    private string DefaultPluginMessage() => "选择后保存配置，或返回登录时自动保存。必需插件保持启用。";

    private void BuildPluginRows(JsonElement result)
    {
        _plugins.Clear();
        _savedPlugins.Clear();
        PluginListPanel.Children.Clear();
        if (!result.TryGetProperty("plugins", out var list) || list.ValueKind != JsonValueKind.Array) return;

        PluginMessage.Text = result.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(message.GetString())
            ? message.GetString()!
            : DefaultPluginMessage();
        foreach (var item in list.EnumerateArray())
        {
            var fileName = item.TryGetProperty("fileName", out var f) ? f.GetString() ?? string.Empty : string.Empty;
            if (fileName.Length == 0) continue;
            var row = new PluginRow
            {
                FileName = fileName,
                Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? fileName : fileName,
                Stage = item.TryGetProperty("stage", out var s) ? s.GetString() ?? string.Empty : string.Empty,
                Description = item.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty,
                Required = item.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True,
                Enabled = item.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True,
                Available = item.TryGetProperty("available", out var a) && a.ValueKind == JsonValueKind.True,
                Integrity = item.TryGetProperty("integrity", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null,
                Box = new CheckBox { Margin = new Thickness(0, 2, 12, 0), VerticalAlignment = VerticalAlignment.Top },
                Status = new TextBlock { FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap },
            };
            row.Box.IsChecked = row.Enabled;
            row.Box.IsEnabled = !row.Required;
            row.Box.Checked += OnPluginSelectionChanged;
            row.Box.Unchecked += OnPluginSelectionChanged;
            _plugins.Add(row);
            if (row.Enabled) _savedPlugins.Add(row.FileName);
            PluginListPanel.Children.Add(BuildPluginCard(row));
        }
    }

    private Border BuildPluginCard(PluginRow row)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(row.Box);

        var texts = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        var title = new TextBlock { Text = row.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        texts.Children.Add(title);
        if (row.Required) texts.Children.Add(new TextBlock { Text = "必需插件（锁定）", FontSize = 10, Foreground = Res("GoldBrush"), Margin = new Thickness(0, 3, 0, 0) });
        if (row.Description.Length > 0) texts.Children.Add(new TextBlock { Text = row.Description, FontSize = 11, Foreground = Res("MutedBrush"), Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap });
        texts.Children.Add(new TextBlock { Text = row.FileName, FontSize = 10, Foreground = Res("MutedBrush"), Margin = new Thickness(0, 5, 0, 0) });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var side = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
        side.Children.Add(new TextBlock { Text = StageText(row.Stage), FontSize = 11, Foreground = Res("AccentBrush"), HorizontalAlignment = HorizontalAlignment.Right });
        Grid.SetColumn(side, 2);
        side.Children.Add(row.Status);
        grid.Children.Add(side);

        UpdatePluginStatus(row);
        return new Border { Background = (Brush)Application.Current.Resources["FieldBrush"], BorderBrush = (Brush)Application.Current.Resources["PanelBorderBrush"], BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 8), Child = grid };
    }

    private static string StageText(string stage) => stage switch
    {
        "startupPlugins" => "启动时",
        "plugins" => "进入游戏后",
        _ => stage,
    };

    private void UpdatePluginStatus(PluginRow row)
    {
        var lines = new List<string>();
        // Core 冻结合同：成功值是 verified；ok 仅作兼容，不得把 verified 误报成异常。
        var integrityOk = string.IsNullOrEmpty(row.Integrity)
            || string.Equals(row.Integrity, "verified", StringComparison.OrdinalIgnoreCase)
            || string.Equals(row.Integrity, "ok", StringComparison.OrdinalIgnoreCase);
        if (!row.Available) lines.Add("文件不可用");
        else if (!integrityOk) lines.Add("文件校验异常");
        var saved = _savedPlugins.Contains(row.FileName);
        lines.Add(row.Box.IsChecked == true ? (saved ? "已配置" : "待保存") : (saved ? "将停用（待保存）" : "未启用"));
        row.Status.Text = string.Join(" · ", lines);
        row.Status.Foreground = (!row.Available || !integrityOk) ? Res("WarnBrush") : Res("MutedBrush");
    }

    private void OnPluginSelectionChanged(object sender, RoutedEventArgs e)
    {
        InvalidateLogin();
        _prepared = false;
        foreach (var row in _plugins) UpdatePluginStatus(row);
        UpdateButtons();
    }

    private List<string> SelectedPlugins()
    {
        var list = new List<string>();
        foreach (var row in _plugins) if (row.Box.IsChecked == true) list.Add(row.FileName);
        return list;
    }

    // ---------- 页面切换 ----------
    private void ShowPage(bool plugins)
    {
        PageLogin.Visibility = plugins ? Visibility.Collapsed : Visibility.Visible;
        PagePlugins.Visibility = plugins ? Visibility.Visible : Visibility.Collapsed;
        NavPluginsButton.Background = Res(plugins ? "PanelBorderBrush" : "FieldBrush");
        UpdateButtons();
    }

    private void SetRegistration(bool registration) => SetAccountPage(registration ? 1 : 0);
    private void NavLoginClick(object sender, RoutedEventArgs e) => SetRegistration(false);
    private void NavRegisterClick(object sender, RoutedEventArgs e) => SetRegistration(true);
    private async void NavPluginsClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ShowPage(true);
        if (!_pluginsLoaded && _ready) await Work(LoadPlugins);
    }
    private async void ReloadPluginsClick(object sender, RoutedEventArgs e) => await Work(LoadPlugins);

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    // ---------- 状态与按钮 ----------
    private void UpdateButtons()
    {
        // 后台查状态沿原串行请求执行，但不反复禁用编辑框而打断输入焦点。
        // 真实前台操作仍通过 Work 正常锁定控件。
        if (_backgroundRefresh) return;
        var locked = !_ready || _busy;
        UpdateAccountButtons(locked);
        ReloadPluginsButton.IsEnabled = !locked;
        ChangePathButton.IsEnabled = !_busy && !_owned;
        NavPluginsButton.IsEnabled = !locked;
        AccountBox.IsEnabled = PasswordInput.IsEnabled = RememberAccount.IsEnabled = !locked;
        RegisterAccountBox.IsEnabled = RegisterPasswordBox.IsEnabled = RegisterConfirmBox.IsEnabled = !locked;
        NavLoginButton.IsEnabled = NavRegisterButton.IsEnabled = !locked;
        SavePrepareButton.IsEnabled = !locked && !_owned && _pluginsLoaded;
        StopButton.IsEnabled = !locked && _owned;
        LaunchButton.IsEnabled = _ready && !_busy && !_owned && AccountBox.Text.Trim().Length > 0 && PasswordInput.Password.Length > 0;
        LaunchHint.Text = _owned ? "游戏正在运行，请在游戏内确认登录结果。" : "自动检查客户端与服务器；密码不会保存。";
        // 插件行在 busy/owned 时不可编辑，避免与进行中的准备/启动冲突。
        foreach (var row in _plugins) row.Box.IsEnabled = !_busy && !_owned && !row.Required;
        var registration = CheckRegistrationInput();
        RegisterButton.IsEnabled = _ready && !_busy && registration.Ok;
        RegisterHint.Text = registration.Hint;
    }

    private async Task Work(Func<Task> action)
    {
        if (_busy) return; _busy = true; UpdateButtons();
        try { await action(); } catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _busy = false; UpdateButtons(); }
    }

    private async void PrepareClick(object sender, RoutedEventArgs e) => await PrepareWithPlugins();
    private async void SavePrepareClick(object sender, RoutedEventArgs e) => await PrepareWithPlugins();

    private async Task PrepareWithPlugins() => await Work(async () =>
    {
        ResourceStatus.Text = _pluginsLoaded ? "正在按所选插件核对资源并准备独立副本…" : "正在核对资源并准备独立副本…";
        try
        {
            // 选择随 profile.enabledPlugins 传递（唯一的合同形状），不在 args 外层重复。
            var result = await _host.Call("prepare", new { profile = Profile() });
            _prepared = result.GetProperty("ready").GetBoolean();
            ResourceStatus.Text = result.GetProperty("message").GetString();
            StatusText.Text = _prepared ? "配置已保存，返回登录即可进入游戏。" : "配置未保存，请检查后重试。";
            if (_pluginsLoaded) await LoadPlugins();
        }
        catch { _prepared = false; ResourceStatus.Text = "准备未完成，可修正后重试。"; throw; }
    });

    private async void LaunchClick(object sender, RoutedEventArgs e) => await LoginAsync();
    private async Task LoginAsync()
    {
        if (!_ready || _busy || _owned) return;
        if (AccountBox.Text.Trim().Length == 0 || PasswordInput.Password.Length == 0 || string.IsNullOrWhiteSpace(ClientPath.Text))
        { StatusText.Text = "请填写账号密码并选择客户端目录。"; return; }
        var revision = _profileRevision;
        var profile = JsonSerializer.SerializeToElement(Profile());
        var account = AccountBox.Text.Trim();
        var password = PasswordInput.Password;
        if (!AccountRules95.TryCheckAccount(account, out var error)) { StatusText.Text = error; return; }
        _cancelLogin = false;
        await Work(async () =>
        {
            try
            {
                SaveRememberedAccount(account);
                var result = await _login.RunAsync(profile, account, password,
                    () => !_cancelLogin && revision == _profileRevision, stage => StatusText.Text = stage);
                if (result is { } state) ShowState(state, true);
            }
            catch (OperationCanceledException) { StatusText.Text = "本次登录已取消，确认配置后可以重试。"; }
            finally { PasswordInput.Clear(); }
        });
    }
    private void InvalidateLogin() { ++_profileRevision; _cancelLogin = true; }
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || PagePlugins.Visibility == Visibility.Visible) return;
        e.Handled = true;
        if (_passwordPage) { if (ChangePasswordButton.IsEnabled) ChangePasswordClick(sender, new RoutedEventArgs()); }
        else if (_registerPage) { if (RegisterButton.IsEnabled) RegisterClick(sender, new RoutedEventArgs()); }
        else if (LaunchButton.IsEnabled) LaunchClick(sender, new RoutedEventArgs());
    }
    private async void ChangePathClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _owned) return;
        var dialog = new OpenFolderDialog { Title = "选择魔界大战客户端文件夹", InitialDirectory = Directory.Exists(ClientPath.Text) ? ClientPath.Text : _originDirectory };
        if (dialog.ShowDialog(this) != true) return;
        if (_portableClient) await SelectPortableClientAsync(dialog.FolderName);
        else ClientPath.Text = dialog.FolderName;
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void DragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
            for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is Button) return;
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }
    private void LoadRememberedAccount()
    {
        try
        {
            if (!File.Exists(UserSettingsPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(UserSettingsPath));
            if (doc.RootElement.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.String)
            { AccountBox.Text = account.GetString(); RememberAccount.IsChecked = true; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { System.Diagnostics.Trace.WriteLine("Remembered account unavailable: " + ex.GetType().Name); }
    }
    private void SaveRememberedAccount(string account)
    {
        try
        {
            if (RememberAccount.IsChecked == true) { Directory.CreateDirectory(_userDataDirectory); File.WriteAllText(UserSettingsPath, JsonSerializer.Serialize(new { account })); }
            else if (File.Exists(UserSettingsPath)) File.Delete(UserSettingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.WriteLine("Account preference not saved: " + ex.GetType().Name); }
    }
    private void ForgetAccount(object sender, RoutedEventArgs e) { if (IsLoaded) SaveRememberedAccount(""); }

    // 注册区独立校验：只读本区三个字段（不借用登录区），返回具体缺项提示。
    private (bool Ok, string Hint) CheckRegistrationInput()
    {
        if (!_ready) return (false, "登录器后台就绪后可注册。");
        if (RegisterAccountBox.Text.Trim().Length == 0) return (false, "请输入注册账号。");
        if (RegisterPasswordBox.Password.Length == 0) return (false, "请输入注册密码。");
        if (RegisterConfirmBox.Password.Length == 0) return (false, "请再次输入密码。");
        if (!string.Equals(RegisterPasswordBox.Password, RegisterConfirmBox.Password, StringComparison.Ordinal)) return (false, "两次密码不一致，请重新输入。");
        return (true, "可注册本服账号；成功后两个注册密码框会清空。");
    }
    // 提交参数只取本区 account/password/confirmation；登录区字段不参与注册。
    private object RegistrationPayload() => new
    {
        profile = Profile(),
        account = RegisterAccountBox.Text.Trim(),
        password = RegisterPasswordBox.Password,
        confirmation = RegisterConfirmBox.Password,
    };
    private async void RegisterClick(object sender, RoutedEventArgs e) => await Work(async () => {
        // 缺项/不一致属于输入问题：立即提示、可修正，不发 RPC、不清空输入。
        var check = CheckRegistrationInput();
        if (!check.Ok) { RegisterHint.Text = check.Hint; return; }
        var account = RegisterAccountBox.Text.Trim();
        RegisterResult.Text = "正在提交注册请求…";
        try
        {
            var r = await _host.Call("register", RegistrationPayload());
            var message = r.TryGetProperty("message", out var value) ? value.GetString() : null;
            // 结果留在注册区（RegisterResult），清密码触发的 UpdateButtons 不会覆盖它。
            RegisterResult.Text = string.IsNullOrWhiteSpace(message) ? "注册结果未确认，可用此账号尝试登录或稍后重试。" : message;
            // 只有已确认创建成功才回填登录账号，并清掉登录框里的旧密码，避免“新账号 + 旧密码”；失败路径不动登录密码。
            var created = r.TryGetProperty("created", out var createdValue) && createdValue.ValueKind == JsonValueKind.True;
            if (created && !string.IsNullOrWhiteSpace(account)) { AccountBox.Text = account; PasswordInput.Clear(); }
            StatusText.Text = RegisterResult.Text;
        }
        catch (Exception ex) { RegisterResult.Text = ex.Message; throw; }
        finally { RegisterPasswordBox.Clear(); RegisterConfirmBox.Clear(); }
    });
    private void OnRegisterInputChanged(object sender, RoutedEventArgs e) { if (IsLoaded) UpdateButtons(); }
    private async Task Refresh()
    {
        if (_busy) return;
        _backgroundRefresh = true;
        try { await Work(async () => ShowState(await _host.Call("state"))); }
        finally { _backgroundRefresh = false; UpdateButtons(); }
    }
    private async void RefreshClick(object sender, RoutedEventArgs e) => await Refresh();
    private async void StopClick(object sender, RoutedEventArgs e) => await Work(async () => ShowState(await _host.Call("stop"), true));
    private void ShowState(JsonElement state, bool force = false) { _owned = state.GetProperty("hasOwnedSession").GetBoolean(); if (force || _owned || StatusText.Text.StartsWith("游戏")) StatusText.Text = _owned && state.GetProperty("phase").GetString() == "Resumed" ? "游戏已启动，请在游戏内确认登录结果。" : state.GetProperty("message").GetString(); }
    private void OnCredentialsChanged(object sender, RoutedEventArgs e) { if (ReferenceEquals(sender, PasswordInput)) SyncVisiblePassword(); if (IsLoaded) UpdateButtons(); }
    private void OnProfileChanged(object sender, RoutedEventArgs e) { InvalidateLogin(); _prepared = false; if (IsLoaded) UpdateButtons(); }
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        if (_busy)
        {
            if (!_login.IsLaunching) { InvalidateLogin(); StatusText.Text = "正在取消本次操作，请等待检查结束后关闭。"; }
            else StatusText.Text = "正在确认启动结果，请等待后关闭。";
            return;
        }
        if (_owned) { StatusText.Text = "请先退出游戏，再关闭登录器。"; return; }
        if (!_host.IsRunning) { e.Cancel = false; _timer.Stop(); return; }
        _timer.Stop();
        try { await _host.CloseIdle(); _closing = true; Close(); }
        catch (Exception ex) { StatusText.Text = ex.Message; _timer.Start(); }
    }
}
