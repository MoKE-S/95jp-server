// 定级：一级（显式客户端与缓存Host绑定）；只读真实客户端，不prepare/launch/stop游戏。
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dfo95.Launcher;

static class Program
{
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
    static int passed;
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);passed++;Console.WriteLine("PASS "+name);}
    static void Pump(Task task)
    {
        var end=DateTime.UtcNow.AddSeconds(20);
        while(!task.IsCompleted){if(DateTime.UtcNow>end)throw new TimeoutException();var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);}
        task.GetAwaiter().GetResult();
    }
    [STAThread] static int Main(string[] args)
    {
        string root=Path.GetFullPath(args[0]);Directory.CreateDirectory(root);
        string one=Make(Path.Combine(root,"layout","client"),"one"),two=Make(Path.Combine(root,"elsewhere"),"two");
        Check(ClientLocator95.Find(one,two)==one,"EXE_same_directory_has_priority");
        Check(ClientLocator95.Find(Path.GetDirectoryName(one)!,two)==one,"relative_child_precedes_remembered_path");
        string sibling=Make(Path.Combine(root,"sibling","魔界大战95客户端"),"sibling");Directory.CreateDirectory(Path.Combine(root,"sibling","launcher"));
        Check(ClientLocator95.Find(Path.Combine(root,"sibling","launcher"),null)==sibling,"relative_sibling_discovery");
        string empty=Path.Combine(root,"empty");Directory.CreateDirectory(empty);
        Check(ClientLocator95.Find(empty,Path.GetRelativePath(empty,two))==two,"relative_remembered_choice_resolves");
        Check(ClientLocator95.Find(empty,null) is null,"missing_client_does_not_use_developer_directory");
        string preference=Path.Combine(root,"bad.json");File.WriteAllText(preference,"[]");
        Check(ClientLocator95.ReadRemembered(preference) is null,"invalid_preference_is_recoverable");
        var app=new App();app.InitializeComponent();SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var window=new MainWindow();
        object Field(string name)=>typeof(MainWindow).GetField(name,Flags)!.GetValue(window)!;
        void Set(string name,object value)=>typeof(MainWindow).GetField(name,Flags)!.SetValue(window,value);
        object? Call(string name,params object?[] values)=>typeof(MainWindow).GetMethod(name,Flags)!.Invoke(window,values);
        Set("_originDirectory",empty);Set("_userDataDirectory",Path.Combine(root,"user"));Set("_portableClient",true);Set("_ready",false);Call("UpdateButtons");
        Check(((Button)Field("ChangePathButton")).IsEnabled,"choose_client_available_before_Host_ready");
        Pump((Task)Call("SelectPortableClientAsync",one)!);
        var host=(HostClient95)Field("_host");
        try
        {
            Check((bool)Field("_ready")&&(bool)Field("_pluginsLoaded"),"actual_private_Host_binds_schema2_client_outside_cache");
            var rows=((IEnumerable)Field("_plugins")).Cast<object>().ToArray();
            Check(rows.Length==8&&rows.All(row=>(string)row.GetType().GetProperty("Integrity")!.GetValue(row)! == "verified"),"eight_fixture_plugin_rows_from_real_Host");
            Check(((TextBox)Field("ClientPath")).Text==one,"profile_uses_selected_absolute_target");
            using(var saved=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"user/client-location.json"))))
                Check(!Path.IsPathFullyQualified(saved.RootElement.GetProperty("clientDirectory").GetString()!),"selection_saved_relative_when_same_drive");
            var process=(Process)typeof(HostClient95).GetField("_process",Flags)!.GetValue(host)!;int oldPid=process.Id;
            Pump((Task)Call("SelectPortableClientAsync",Path.Combine(root,"missing"))!);
            Check(host.IsRunning&&((Process)typeof(HostClient95).GetField("_process",Flags)!.GetValue(host)!).Id==oldPid&&((TextBox)Field("ClientPath")).Text==one,"bad_selection_preserves_previous_idle_Host_and_profile");
            Pump((Task)Call("SelectPortableClientAsync",two)!);
            Check((bool)Field("_pluginsLoaded")&&((TextBox)Field("ClientPath")).Text==two&&((Process)typeof(HostClient95).GetField("_process",Flags)!.GetValue(host)!).Id!=oldPid,"valid_selection_closes_old_Host_before_rebinding");
            // 移动夹具整个目录，仅更新实际所选根；schema2自身不含绝对开发路径。
            Pump(host.CloseIdle());string moved=Path.Combine(root,"moved-client");Directory.Move(two,moved);
            Pump((Task)Call("SelectPortableClientAsync",moved)!);
            Check((bool)Field("_pluginsLoaded")&&((TextBox)Field("ClientPath")).Text==moved,"moved_schema2_client_still_reads_plugins");
            if(args.Length>1)
            {
                string real=Path.GetFullPath(args[1]);string[] watched={"client.ini","workspace-policy.json",".95-rebuild-workspace.json","launcher-settings.json"};
                string Hash(string name)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(real,name))));
                var before=watched.Select(Hash).ToArray();
                Pump((Task)Call("SelectPortableClientAsync",real)!);
                rows=((IEnumerable)Field("_plugins")).Cast<object>().ToArray();
                Check((bool)Field("_pluginsLoaded")&&rows.Length==8&&rows.All(row=>(string)row.GetType().GetProperty("Integrity")!.GetValue(row)! == "verified"),"current_real_client_eight_WPF_rows_verified");
                Check(before.SequenceEqual(watched.Select(Hash)),"real_client_configuration_unchanged");
                var discovered=new MainWindow();
                void NewSet(string name,object value)=>typeof(MainWindow).GetField(name,Flags)!.SetValue(discovered,value);
                object NewField(string name)=>typeof(MainWindow).GetField(name,Flags)!.GetValue(discovered)!;
                NewSet("_originDirectory",args.Length>2?Path.GetFullPath(args[2]):Path.GetDirectoryName(real)!);NewSet("_userDataDirectory",Path.Combine(root,"auto-user"));
                typeof(MainWindow).GetMethod("OnLoaded",Flags)!.Invoke(discovered,[discovered,new RoutedEventArgs()]);
                async Task Loaded(){while((bool)NewField("_busy"))await Task.Delay(10);}
                Pump(Loaded());
                Check((bool)NewField("_ready")&&(bool)NewField("_pluginsLoaded")&&((TextBox)NewField("ClientPath")).Text==real,"first_load_discovers_relative_real_client_automatically");
                Check(((IEnumerable)NewField("_plugins")).Cast<object>().Count()==8,"first_load_actual_WPF_has_eight_plugin_rows");
                typeof(MainWindow).GetMethod("ShowPage",Flags)!.Invoke(discovered,[true]);
                var visual=(FrameworkElement)discovered.Content;visual.Width=1280;visual.Height=780;visual.Measure(new Size(1280,780));visual.Arrange(new Rect(0,0,1280,780));visual.UpdateLayout();
                var bitmap=new RenderTargetBitmap(1280,780,96,96,PixelFormats.Pbgra32);bitmap.Render(visual);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
                using(var file=File.Create(Path.Combine(root,"actual-client-plugins.png")))png.Save(file);
                ((DispatcherTimer)NewField("_timer")).Stop();Pump(((HostClient95)NewField("_host")).CloseIdle());
                Check(before.SequenceEqual(watched.Select(Hash)),"automatic_discovery_only_reads_actual_client");
            }
            Check(!File.Exists(Path.Combine(one,".95jp-launcher/rebuild95/claim.json")),"discovery_does_not_prepare_or_launch");
            Console.WriteLine($"cases={passed} passed={passed} failed=0");return 0;
        }
        finally{((DispatcherTimer)Field("_timer")).Stop();if(host.IsRunning)Pump(host.CloseIdle());}
    }
    static string Make(string root,string id)
    {
        Directory.CreateDirectory(root);var hashes=new Dictionary<string,string>();
        foreach(var name in new[]{"ARAD.exe","95JP.dll","DisplayCompat.dll","GameNative.dll","MultiInstance.dll","SupportCompanion.dll","CharacterScore.dll","95Helper.dll","AutoFire.dll","DpsMeter.dll"})
        {var bytes=Encoding.UTF8.GetBytes("not-loaded:"+name);File.WriteAllBytes(Path.Combine(root,name),bytes);hashes[name]=Convert.ToHexString(SHA256.HashData(bytes));}
        File.WriteAllText(Path.Combine(root,".95-rebuild-workspace.json"),JsonSerializer.Serialize(new{schema=2,workspaceId=id,clientRoot="."}));
        File.WriteAllText(Path.Combine(root,"workspace-policy.json"),JsonSerializer.Serialize(new{clientRoot=".",workspaceId=id,binarySha256=hashes,displayNpks=Array.Empty<string>(),colocatedClient=true}));
        File.WriteAllText(Path.Combine(root,"launcher-settings.json"),JsonSerializer.Serialize(new{clientDirectory=".",gameHost="127.0.0.1",directoryPort=23100,nativePort=23120,webPort=23104,geometryUri="http://127.0.0.1:23104/client/displaycompat-world"}));
        File.WriteAllText(Path.Combine(root,"client.ini"),"[StartupPlugins]\nPlugin0=DisplayCompat.dll\nPlugin1=GameNative.dll\n[Plugins]\n");
        return root;
    }
}
