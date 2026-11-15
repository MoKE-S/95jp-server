// 定级：一级。管理宿主和连接会话；原视图复用，不执行原App入口。
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Launcher95.Wpf.MoJie;
using Launcher95.Wpf.Views;
using Launcher95.Wpf.Themes;

namespace Dfo95.RemoteGm;
internal static class Program
{
    [STAThread] static int Main(string[] args)
    {
        try
        {
            var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
            GmTool95CN.RuntimeLog.LauncherDataDirectory=()=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MoJie95GM","resources");
            app.Resources.MergedDictionaries.Add(ThemeManager.CreateResources("dark"));
            foreach(string path in new[]{"themes/controls","themes/datecontrols","themes/mojiestyles","views/mojieshared","views/mojiegranttray","views/mojiegrantpages","views/mojiepages1","views/mojiepages2","views/mojieserverpages","views/mojieaccounts","views/mojiedropcontrol","views/mojiecharacterdetails","views/mojiemonsterai","views/mojiehelp"})
                app.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("pack://application:,,,/95JP-Launcher;component/"+path+".xaml")});
            if(args.Length==3&&args[0]=="--connected-probe")
            {
                int exitCode=1;app.Dispatcher.InvokeAsync(async()=>
                {
                    try{await ConnectedProbe.Run(args[1],args[2]);exitCode=0;}
                    catch(Exception e){Directory.CreateDirectory(args[2]);File.WriteAllText(Path.Combine(args[2],"probe-error.txt"),e.ToString());}
                    finally{app.Shutdown(exitCode);}
                });app.Run();return exitCode;
            }
            if(args.Length==2&&args[0]=="--layout-probe")
            {
                Directory.CreateDirectory(args[1]);
                using var api=new MoJieApi(new OfflineHandler(),"http://127.0.0.1:15053");
                var shell=new MoJieShell(api,false);
                var view=new MoJieShellView {DataContext=shell};
                var window=new Window {Title="95 远程GM · 布局探针",Width=1440,Height=960,Content=view};
                var rows=new List<object>();
                foreach(var page in shell.Pages)
                {
                    shell.CurrentPage=page;
                    view.Measure(new Size(1440,900));view.Arrange(new Rect(0,0,1440,900));view.UpdateLayout();
                    var bitmap=new RenderTargetBitmap(1440,900,96,96,PixelFormats.Pbgra32);bitmap.Render(view);
                    var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bitmap));
                    string name=page.GetType().Name;using(var f=File.Create(Path.Combine(args[1],name+".png")))enc.Save(f);
                    rows.Add(new {page=name,width=view.ActualWidth,height=view.ActualHeight,visual_children=VisualTreeHelper.GetChildrenCount(view)});
                }
                File.WriteAllText(Path.Combine(args[1],"layout.json"),JsonSerializer.Serialize(new {pages=rows,original_app_started=false,network_requests=OfflineHandler.Requests,game_launched=false},new JsonSerializerOptions {WriteIndented=true}));
                window.Close();app.Shutdown();return 0;
            }
            string? localTest = args.Length == 2 && args[0] == "--local-test" ? Path.GetFullPath(args[1]) : null;
            app.Run(new MainWindow(localTest,args.Contains("--legacy-ssh")));return 0;
        }
        catch(Exception e){File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"startup-error.txt"),e.ToString());return 1;}
    }
    private sealed class OfflineHandler:HttpMessageHandler
    {
        public static int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)
        {Interlocked.Increment(ref Requests);return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent("{\"success\":false,\"error\":\"离线布局探针\"}")});}
    }
}

internal static class ConnectedProbe
{
    public static async Task Run(string configPath,string output)
    {
        Directory.CreateDirectory(output);using var config=JsonDocument.Parse(File.ReadAllText(configPath));
        var rows=new System.Collections.Concurrent.ConcurrentQueue<object>();
        var origin=config.RootElement.TryGetProperty("DirectUrl",out var direct)?new Uri(direct.GetString()!):new Uri("http://127.0.0.1:"+config.RootElement.GetProperty("ListenPort").GetInt32()+"/");
        string? pin=config.RootElement.TryGetProperty("CertificateSha256",out var fingerprint)?fingerprint.GetString():null;
        var handler=new BridgeHandler(origin,config.RootElement.GetProperty("AccessKey").GetString()!,certificateSha256:pin){ReadOnly=true,Observed=(method,path,status,success)=>rows.Enqueue(new{method,path,status,success})};
        await handler.ConnectAsync(default);using var api=new MoJieApi(handler,origin.ToString());
        var shell=new MoJieShell(api,false);await shell.InitializeAsync();
        if(shell.Offline)throw new IOException("Original shell initialization failed: "+shell.OfflineReason);
        var view=new MoJieShellView{DataContext=shell};var pages=new List<object>();
        foreach(var page in shell.Pages)
        {
            shell.CurrentPage=page;string? failure=null;
            try{await page.EnterAsync();}catch(Exception e){failure=e.GetType().Name;}
            view.Measure(new Size(1440,900));view.Arrange(new Rect(0,0,1440,900));view.UpdateLayout();
            var bitmap=new RenderTargetBitmap(1440,900,96,96,PixelFormats.Pbgra32);bitmap.Render(view);
            var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bitmap));using(var f=File.Create(Path.Combine(output,page.GetType().Name+".png")))enc.Save(f);
            pages.Add(new{page=page.GetType().Name,entered_without_exception=failure is null,error_type=failure});
        }
        File.WriteAllText(Path.Combine(output,"connected.json"),JsonSerializer.Serialize(new{pages,requests=rows,accounts=shell.Accounts.Count,characters=shell.Characters.Count,original_shell_offline=shell.Offline,pc_room_auto_apply=false,write_requests_sent=0,game_client_launched=false},new JsonSerializerOptions{WriteIndented=true}));
    }
}

internal sealed class MainWindow:Window
{
    readonly TextBox profilePath=new(){MinWidth=350,Margin=new Thickness(8,0,8,0)};
    readonly TextBlock status=new(){Text="尚未连接",VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(12,0,0,0)};
    readonly TextBox amplifyValue=new(){Width=70,Margin=new Thickness(6,0,8,0),ToolTip="发增幅装备时必填1–65535，独立于原托盘的增幅等级；不推算自动公式"};
    readonly TextBox serverAddress=new(){Text="103.236.89.231",Width=185,Margin=new Thickness(6,0,8,0)};
    readonly TextBox serverPort=new(){Text="23105",Width=100,Margin=new Thickness(6,0,8,0)};
    readonly PasswordBox adminPassword=new(){Width=220,Margin=new Thickness(6,0,8,0),Padding=new Thickness(10,6,10,6),VerticalContentAlignment=VerticalAlignment.Center};
    readonly bool legacySsh;
    readonly ContentControl body=new();
    readonly TextBox localClient=new(){Width=580,IsReadOnly=true,Margin=new Thickness(8,0,8,0),ToolTip="本机客户端的Script.pvf与ImagePacks2仅供图标和外观预览；不会上传。"};
    readonly Button connect=new(){Content="连接",Padding=new Thickness(16,5,16,5)};
    readonly Button disconnect=new(){Content="断开",Margin=new Thickness(6,0,0,0),Padding=new Thickness(16,5,16,5)};
    readonly CancellationTokenSource windowLifetime=new();
    OwnedTunnel? tunnel;BridgeHandler? handler;MoJieShell? shell;MoJieApi? api;
    readonly string? localTestConfig;
    bool busy,closing;
    public MainWindow(string? localTestConfig = null,bool legacySsh=false)
    {
        this.localTestConfig = localTestConfig;this.legacySsh=legacySsh;
        Title=localTestConfig is null ? "魔界大战95 GM" : "魔界大战95 GM · 隔离试用（不是现服）";Width=1440;Height=960;MinWidth=1100;MinHeight=720;
        // 定级：二级。宿主不经过原App入口，须自行补齐窗口和口令框的深色底色。
        Background=new SolidColorBrush(Color.FromRgb(7,21,33));
        Foreground=new SolidColorBrush(Color.FromRgb(224,237,255));
        adminPassword.Background=new SolidColorBrush(Color.FromRgb(16,38,56));
        adminPassword.Foreground=Foreground;
        adminPassword.BorderBrush=new SolidColorBrush(Color.FromRgb(42,81,110));
        var dock=new DockPanel();var bar=new WrapPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(12)};
        var browse=new Button{Content="选择…",Margin=new Thickness(0,0,8,0),Padding=new Thickness(10,5,10,5)};
        browse.Click+=(_,_)=>{var dialog=new Microsoft.Win32.OpenFileDialog{Title="选择95远程GM连接配置",Filter="连接配置|*.json"};if(dialog.ShowDialog(this)==true)profilePath.Text=dialog.FileName;};
        if(localTestConfig is not null||legacySsh)
        {
            bar.Children.Add(new TextBlock{Text="连接配置",VerticalAlignment=VerticalAlignment.Center});bar.Children.Add(profilePath);bar.Children.Add(browse);
        }
        else
        {
            string connection=Path.Combine(AppContext.BaseDirectory,"direct-connection.json");
            if(File.Exists(connection))
            {
                var saved=JsonSerializer.Deserialize<DirectConnectionProfile>(File.ReadAllText(connection));
                if(saved is not null){serverAddress.Text=saved.Host;serverPort.Text=saved.Port.ToString();}
            }
            bar.Children.Add(new TextBlock{Text="服务器",VerticalAlignment=VerticalAlignment.Center});bar.Children.Add(serverAddress);
            bar.Children.Add(new TextBlock{Text="端口",VerticalAlignment=VerticalAlignment.Center});bar.Children.Add(serverPort);
            bar.Children.Add(new TextBlock{Text="管理口令",VerticalAlignment=VerticalAlignment.Center});bar.Children.Add(adminPassword);
            adminPassword.KeyDown+=async(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter)await ConnectAsync();};
        }
        bar.Children.Add(connect);bar.Children.Add(disconnect);bar.Children.Add(new TextBlock{Text="异次元基础值",Margin=new Thickness(14,0,0,0),VerticalAlignment=VerticalAlignment.Center});bar.Children.Add(amplifyValue);bar.Children.Add(status);DockPanel.SetDock(bar,Dock.Top);dock.Children.Add(bar);dock.Children.Add(body);Content=dock;
        var resources=new WrapPanel{Margin=new Thickness(12,0,12,10)};
        resources.Children.Add(new TextBlock{Text="本机资源",VerticalAlignment=VerticalAlignment.Center});
        string? foundClient=LocalResourceProfile.FindClient();
        localClient.Text=foundClient is null?"未配置，请选择客户端目录":Path.GetRelativePath(AppContext.BaseDirectory,foundClient);
        resources.Children.Add(localClient);
        var chooseClient=new Button{Content="选择客户端…",Padding=new Thickness(12,5,12,5)};
        chooseClient.Click+=(_,_)=>
        {
            var dialog=new Microsoft.Win32.OpenFolderDialog{Title="选择包含Script.pvf和ImagePacks2的客户端目录"};
            if(dialog.ShowDialog(this)!=true)return;
            try{LocalResourceProfile.Save(dialog.FolderName);localClient.Text=Path.GetRelativePath(AppContext.BaseDirectory,dialog.FolderName);status.Text="本机资源已保存，重新连接后使用";}
            catch(IOException e){status.Text=e.Message;}
        };
        resources.Children.Add(chooseClient);DockPanel.SetDock(resources,Dock.Top);dock.Children.Insert(dock.Children.Count-1,resources);
        if (localTestConfig is not null)
        {
            profilePath.Text = localTestConfig; profilePath.IsReadOnly = true; browse.IsEnabled = false;
            bar.Children.Insert(0, new TextBlock { Text = "隔离测试库 · 不修改现服", Foreground = Brushes.Gold, FontWeight = FontWeights.Bold, Margin = new Thickness(0,0,12,0), VerticalAlignment = VerticalAlignment.Center });
            Loaded += async (_,_) => await ConnectAsync();
        }
        string location=Path.Combine(AppContext.BaseDirectory,"profile-location.txt");if(legacySsh&&localTestConfig is null&&File.Exists(location))profilePath.Text=File.ReadAllText(location).Trim();
        body.Content=ConnectionPrompt();
        connect.Click+=async(_,_)=>await ConnectAsync();disconnect.Click+=async(_,_)=>{if(busy)return;busy=true;try{await DisconnectAsync();status.Text="已断开，可重新连接";}catch{status.Text="连接正在退出，请稍后重试";}finally{busy=false;}};
        Closing+=async(_,e)=>{if(closing)return;e.Cancel=true;if(busy){windowLifetime.Cancel();status.Text="等待当前连接结束后关闭";return;}closing=true;windowLifetime.Cancel();try{await DisconnectAsync();}catch{}Close();Application.Current.Shutdown();};
    }
    static FrameworkElement ConnectionPrompt()
    {
        var text=new StackPanel();
        text.Children.Add(new TextBlock{Text="连接魔界大战95 GM",FontSize=24,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,14)});
        text.Children.Add(new TextBlock{Text="在上方填写服务器地址、端口和管理口令，点击“连接”。",FontSize=16,TextWrapping=TextWrapping.Wrap});
        text.Children.Add(new TextBlock{Text="连接成功后显示角色列表和管理页面。",FontSize=14,Margin=new Thickness(0,10,0,0),TextWrapping=TextWrapping.Wrap});
        return new Border{Child=text,Padding=new Thickness(24),Margin=new Thickness(28),CornerRadius=new CornerRadius(8),VerticalAlignment=VerticalAlignment.Top,Background=new SolidColorBrush(Color.FromRgb(16,38,56))};
    }
    async Task ConnectAsync()
    {
        if(busy)return;busy=true;connect.IsEnabled=false;
        try
        {
            await DisconnectAsync();status.Text="正在连接…";
            Uri origin; string accessKey; string? certificatePin=null;
            if (localTestConfig is not null)
            {
                var local = JsonSerializer.Deserialize<LocalTestProfile>(File.ReadAllText(localTestConfig)) ?? throw new IOException("试用配置为空");
                if (!local.TestOnly || local.Host != "127.0.0.1" || local.ListenPort is < 1 or > 65535 || local.AccessKey.Length < 24)
                    throw new IOException("试用连接必须指向本机独立测试环境");
                origin = new Uri($"http://127.0.0.1:{local.ListenPort}/"); accessKey = local.AccessKey;
            }
            else if(legacySsh)
            {
                string path=Path.GetFullPath(profilePath.Text);var profile=JsonSerializer.Deserialize<BridgeProfile>(File.ReadAllText(path))??throw new IOException("连接配置为空");
                tunnel=OwnedTunnel.Start(path);await tunnel.WaitReadyAsync(windowLifetime.Token);
                origin=tunnel.Url;accessKey=profile.AccessKey;
            }
            else
            {
                var profile=JsonSerializer.Deserialize<DirectConnectionProfile>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"direct-connection.json")))??throw new IOException("连接证书配置为空");
                if(!int.TryParse(serverPort.Text,out int port)||port is <1 or >65535||adminPassword.Password.Length==0)
                    throw new IOException("请填写服务器、端口和管理口令");
                origin=new UriBuilder("https",serverAddress.Text.Trim(),port).Uri;
                accessKey=adminPassword.Password;certificatePin=profile.CertificateSha256;
            }
            handler=new BridgeHandler(origin,accessKey,certificateSha256:certificatePin){AmplifyBaseValue=()=>Dispatcher.Invoke(()=>int.TryParse(amplifyValue.Text,out int value)?(int?)value:null)};await handler.ConnectAsync(windowLifetime.Token);
            string? client=LocalResourceProfile.FindClient();
            api=new MoJieApi(client is null?handler:new LocalPreviewHandler(origin,handler,client),origin.ToString());var currentHandler=handler;
            currentHandler.UncertainWrite=()=>Dispatcher.InvokeAsync(()=>{if(ReferenceEquals(handler,currentHandler))status.Text="写入结果未确认；请刷新核对，未自动重试";});
            typeof(MoJieApi).GetProperty("SessionCurrent",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(api,(Func<bool>)(()=>currentHandler.Current));
            shell=new MoJieShell(api,false);shell.OpenSettings=()=>{if(legacySsh)profilePath.Focus();else serverAddress.Focus();status.Text="请在窗口顶部设置管理连接";};
            body.Content=new MoJieShellView{DataContext=shell};await shell.InitializeAsync();
            status.Text=shell.Offline?"管理后端暂未就绪，可重新连接":localTestConfig is null?"已连接远端95":"已连接隔离测试库";
        }
        catch(Exception e)
        {
            try{await DisconnectAsync();}catch{}status.Text=e is OperationCanceledException?"连接已取消，可重新连接":"连接失败，请检查配置后重试";
            body.Content=new TextBlock{Text=status.Text,Margin=new Thickness(28),FontSize=18};
        }
        finally{busy=false;connect.IsEnabled=true;}
    }
    async Task DisconnectAsync()
    {
        handler?.Cancel();
        if(shell is not null)typeof(MoJieShell).GetMethod("A",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic,null,Type.EmptyTypes,null)!.Invoke(shell,null);
        shell=null;api?.Dispose();api=null;handler=null;body.Content=null;
        if(tunnel is not null){await tunnel.DisposeAsync();tunnel=null;}
    }
    private sealed record LocalTestProfile(bool TestOnly, string Host, int ListenPort, string AccessKey);
}
