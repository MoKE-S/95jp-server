// Real frozen HostLoop/Engine + real files/loopback TCP/HTTP. Only process boundary is synthetic.
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dfo95.Launcher;
using Dfo95.Launcher.Engine;
using Dfo95.Runtime.Core;

static class Program
{
    static int checks;
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
    static async Task Reject(Func<Task> run,string name)
    {
        try{await run();throw new Exception("expected ordinary rejection");}
        catch(Exception ex) when(ex is InvalidOperationException or OperationCanceledException){Check(true,name);}
    }
    static async Task<int> Main(string[] args)
    {
        using var network=new Network();
        var root=Path.GetFullPath(args[0]);Directory.CreateDirectory(root);
        var profileDir=Path.Combine(root,"DisplayProfiles/native");Directory.CreateDirectory(profileDir);Directory.CreateDirectory(Path.Combine(root,"ImagePacks2"));
        var hashes=new Dictionary<string,string>();string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        File.WriteAllText(Path.Combine(root,".95-rebuild-workspace.json"),Json95.Serialize(new{workspaceId="l9508-fixture",clientRoot=root,sourceRoot=root+"-unused-original"}));
        foreach(var n in new[]{"ARAD.exe","95JP.dll","MultiInstance.dll","DisplayCompat.dll","GameNative.dll","AutoFire.dll","SupportCompanion.dll","CharacterScore.dll","95Helper.dll","DpsMeter.dll"})
        {var b=Encoding.UTF8.GetBytes("not-executed:"+n);File.WriteAllBytes(Path.Combine(root,n),b);hashes[n]=Hash(b);}
        var members=new Dictionary<string,string>();
        foreach(var n in DisplayLease95.Members)
        {var b=Encoding.UTF8.GetBytes("fixture:"+n);File.WriteAllBytes(Path.Combine(root,n),b);File.WriteAllBytes(Path.Combine(profileDir,n),b);members[n]=Hash(b);}
        var manifest=Json95.Serialize(new{schema=1,mode="native",complete=true,files=members});
        File.WriteAllText(Path.Combine(profileDir,"profile.json"),manifest);File.WriteAllText(Path.Combine(root,"DisplayCompat.active-profile.json"),manifest);
        File.WriteAllText(Path.Combine(root,"ImagePacks2/displaycompat-map-native.npk"),"fixture");File.WriteAllText(Path.Combine(root,"Script.pvf"),"not-hashed-PVF-fixture");
        File.WriteAllText(Path.Combine(root,"client.ini"),"[server]\naddress=127.0.0.1\nport=1\n[StartupPlugins]\nPlugin0=MultiInstance.dll\nPlugin1=DisplayCompat.dll\n[Plugins]\nPlugin0=GameNative.dll\nPlugin1=AutoFire.dll\n");
        File.WriteAllText(Path.Combine(root,"DisplayCompat.ini"),"[DisplayCompat]\nEnabled=1\n");
        var profile=new LauncherProfile(root,"127.0.0.1",network.Port,network.Port,network.Port,$"http://127.0.0.1:{network.Port}/client/displaycompat-world");
        var policy=new WorkspacePolicy(root,"l9508-fixture",hashes,["displaycompat-map-native.npk"]);
        var engine=new LauncherEngine95(policy);
        var boundary=new Boundary(root);
        typeof(LauncherEngine95).GetProperty("BoundaryForTests",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(engine,
            new Func<LauncherProfile,Dfo95.Contracts.GameLaunchArguments95,IProcessBoundary95>((_,_)=>boundary));
        var input=new Lines();var output=new Replies();var diagnostics=new StringWriter();
        var loop=LauncherHostLoop95.RunAsync(engine,input,output,diagnostics);int id=0;
        var trace=new List<string>();
        async Task<JsonElement> Rpc(string method,object? payload)
        {
            var requestId=++id;trace.Add(method);
            input.Send(Json95.Serialize(new{id=requestId,method,args=payload}));
            using var doc=JsonDocument.Parse(await output.Next());
            Check(doc.RootElement.GetProperty("id").GetInt32()==requestId,"correlated_"+method);
            if(!doc.RootElement.GetProperty("ok").GetBoolean())throw new InvalidOperationException(doc.RootElement.GetProperty("error").GetString());
            return doc.RootElement.GetProperty("result").Clone();
        }
        var snapshot=JsonSerializer.SerializeToElement(profile,Json95.Options);bool current=true;
        var login=new LoginAttempt95(Rpc);
        Task<JsonElement?> Run()=>login.RunAsync(snapshot,"fixture-user","fixture-only-password",()=>current,_=>{});
        async Task Stop(){await Rpc("stop",null);Check(!engine.HasOwnedSession,"owned_child_confirmed_stopped");}
        await Rpc("initialize",null);
        try
        {
            network.AuthenticationAccepted=false;
            await Reject(async()=>{await Run();},"wrong_password_HTTP_refusal_does_not_start");
            Check(boundary.Starts==0&&!engine.HasOwnedSession,"wrong_password_creates_no_game");
            network.AuthenticationAccepted=true;
            trace.Clear();var state=await Run();
            Check(state!.Value.GetProperty("hasOwnedSession").GetBoolean()&&boundary.Starts==1,"one_click_prepares_probes_and_launches");
            Check(trace.SequenceEqual(new[]{"prepare","probe","launch"}),"original_RPC_order");
            var before=File.ReadAllBytes(Path.Combine(root,"client.ini"));
            await Reject(async()=>{await Run();},"occupied_owner_rejects_this_attempt");
            Check(boundary.Starts==1&&before.SequenceEqual(File.ReadAllBytes(Path.Combine(root,"client.ini"))),"occupied_owner_config_unchanged");
            boundary.Child.Unknown=true;
            await Reject(async()=>{await Run();},"unknown_owned_child_remains_protected");
            Check(engine.HasOwnedSession&&boundary.Starts==1,"no_timeout_unlock_unknown_owner");
            boundary.Child.Unknown=false;await Stop();
            // Missing resource rejection, then exact restoration and successful retry.
            var binary=Path.Combine(root,"95JP.dll");var bytes=File.ReadAllBytes(binary);File.WriteAllText(binary,"broken");
            await Reject(async()=>{await Run();},"preparation_failure_no_launch");
            Check(boundary.Starts==1,"broken_input_no_child");File.WriteAllBytes(binary,bytes);
            network.Ready=false;await Reject(async()=>{await Run();},"geometry_unavailable_no_launch");
            Check(boundary.Starts==1,"network_refusal_no_child");network.Ready=true;
            var unavailable=new TcpListener(IPAddress.Loopback,0);unavailable.Start();
            int closedPort=((IPEndPoint)unavailable.LocalEndpoint).Port;unavailable.Stop();
            foreach(var unreachable in new[]{profile with{DirectoryPort=closedPort},profile with{NativePort=closedPort}})
            {
                snapshot=JsonSerializer.SerializeToElement(unreachable,Json95.Options);
                await Reject(async()=>{await Run();},"TCP_entry_unreachable_no_launch");
                Check(boundary.Starts==1,"TCP_refusal_no_child");
            }
            snapshot=JsonSerializer.SerializeToElement(profile,Json95.Options);
            Check((await Run())!.Value.GetProperty("hasOwnedSession").GetBoolean(),"restored_conditions_retry_succeeds");await Stop();
            // Delay a genuine Host response, not a fabricated success; retain original attempt until drained.
            foreach(var stage in new[]{"prepare","probe"})
            {
                var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<JsonElement> Delayed(string method,object? payload)
                {var result=await Rpc(method,payload);if(method==stage){entered.TrySetResult();await release.Task;}return result;}
                var delayed=new LoginAttempt95(Delayed);current=true;int initial=boundary.Starts;trace.Clear();
                var pending=delayed.RunAsync(snapshot,"fixture-user","fixture-only-password",()=>current,_=>{});
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(await delayed.RunAsync(snapshot,"fixture-user","fixture-only-password",()=>true,_=>{}) is null,"double_click_ignored_during_"+stage);
                current=false;release.SetResult();
                await Reject(async()=>{await pending;},"old_"+stage+"_reply_cancels_normally");
                Check(!trace.Contains("launch")&&boundary.Starts==initial,"changed_directory_plugins_close_no_stale_launch_"+stage);
                current=true;await delayed.RunAsync(snapshot,"fixture-user","fixture-only-password",()=>current,_=>{});
                Check(boundary.Starts==initial+1,"cancelled_attempt_can_retry_"+stage);await Stop();
            }
            // Launch in flight is awaited, never abandoned/unlocked; Stop remains the original Host operation.
            var launched=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drain=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var launchPending=new LoginAttempt95(async(method,payload)=>{var result=await Rpc(method,payload);if(method=="launch"){launched.SetResult();await drain.Task;}return result;});
            current=true;var request=launchPending.RunAsync(snapshot,"fixture-user","fixture-only-password",()=>current,_=>{});
            await launched.Task;current=false;
            Check(launchPending.IsLaunching&&engine.HasOwnedSession,"inflight_launch_keeps_owner_until_original_reply");
            Check(await launchPending.RunAsync(snapshot,"fixture-user","fixture-only-password",()=>true,_=>{}) is null,"return_and_double_click_cannot_duplicate_inflight_launch");
            drain.SetResult();Check((await request)!.Value.GetProperty("hasOwnedSession").GetBoolean(),"launch_reply_retains_original_child");await Stop();
            Check(!File.Exists(Path.Combine(root,".95jp-launcher/rebuild95/claim.json")),"only_owned_claim_cleaned");
            await Wpf(Rpc,root,network.Port,boundary);
            Check(!diagnostics.ToString().Contains("fixture-only-password")&&!output.Captured.Contains("fixture-only-password"),"no_credentials_in_diagnostics_or_replies");
            Console.WriteLine($"cases={checks} passed={checks} failed=0");return 0;
        }
        finally{if(engine.HasOwnedSession){boundary.Child.Unknown=false;await Rpc("stop",null);}await Rpc("shutdown",null);await loop.WaitAsync(TimeSpan.FromSeconds(5));}
    }
    static Task Wpf(Func<string,object?,Task<JsonElement>> rpc,string root,int port,Boundary boundary)
    {
        var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            var dispatcher=System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            var app=new App();app.InitializeComponent();
            dispatcher.BeginInvoke(new Action(async()=>
            {
                try
                {
                    const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
                    var w=new MainWindow();
                    typeof(MainWindow).GetField("_userDataDirectory",flags)!.SetValue(w,Path.Combine(AppContext.BaseDirectory,"test-user"));
                    object Field(string name)=>typeof(MainWindow).GetField(name,flags)!.GetValue(w)!;
                    void Set(string name,object value)=>typeof(MainWindow).GetField(name,flags)!.SetValue(w,value);
                    object? Call(string name,params object?[] values)=>typeof(MainWindow).GetMethod(name,flags)!.Invoke(w,values);
                    System.Windows.Controls.TextBox Text(string name)=>(System.Windows.Controls.TextBox)Field(name);
                    System.Windows.Controls.Button Button(string name)=>(System.Windows.Controls.Button)Field(name);
                    var password=(System.Windows.Controls.PasswordBox)Field("PasswordInput");
                    Text("ClientPath").Text=root;Text("GameHost").Text="127.0.0.1";Text("DirectoryPort").Text=port.ToString();Text("GeometryUri").Text=$"http://127.0.0.1:{port}/client/displaycompat-world";
                    Set("_nativePort",port);Set("_webPort",port);Set("_ready",true);
                    void Credentials(){Text("AccountBox").Text="fixture-user";password.Password="fixture-only-password";Call("UpdateButtons");}
                    async Task Stop(){Call("ShowState",await rpc("stop",null),true);Call("UpdateButtons");}
                    // The WPF handlers feed the genuine HostLoop/Engine via the same controller delegate.
                    foreach(var mutation in new[]{"directory","plugin","closing"})
                    {
                        var plugins=await rpc("plugins",new{profile=new LauncherProfile(root,"127.0.0.1",port,port,port,$"http://127.0.0.1:{port}/client/displaycompat-world")});
                        Call("BuildPluginRows",plugins);Set("_pluginsLoaded",true);
                        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        Set("_login",new LoginAttempt95(async(method,payload)=>{var result=await rpc(method,payload);if(method=="prepare"){entered.TrySetResult();await release.Task;}return result;}));
                        Credentials();int initial=boundary.Starts;
                        var pending=(Task)Call("LoginAsync")!;await entered.Task;
                        Check(!Button("ChangePathButton").IsEnabled&&!Button("NavPluginsButton").IsEnabled&&!Text("AccountBox").IsEnabled,"WPF_inputs_locked_"+mutation);
                        Button("LaunchButton").RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                        var enter=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,new OffscreenSource(),0,System.Windows.Input.Key.Enter){RoutedEvent=System.Windows.Input.Keyboard.PreviewKeyDownEvent};
                        Call("OnWindowKeyDown",w,enter);Check(enter.Handled,"WPF_return_handled_during_"+mutation);
                        if(mutation=="directory")Text("ClientPath").Text=root+"-different";
                        else if(mutation=="plugin")
                        {
                            var rows=((System.Collections.IEnumerable)Field("_plugins")).Cast<object>();
                            var row=rows.Single(r=>(string)r.GetType().GetProperty("FileName")!.GetValue(r)! == "SupportCompanion.dll");
                            var box=(System.Windows.Controls.CheckBox)row.GetType().GetProperty("Box")!.GetValue(row)!;box.IsChecked=box.IsChecked!=true;
                        }
                        else{var close=new System.ComponentModel.CancelEventArgs();Call("OnClosing",w,close);Check(close.Cancel,"WPF_close_waits_for_original_reply");}
                        release.SetResult();await pending;
                        Check(boundary.Starts==initial&&!(bool)Field("_busy")&&password.Password.Length==0,"WPF_"+mutation+"_cancels_without_launch_and_recovers");
                        Text("ClientPath").Text=root;
                    }
                    var launchEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var launchRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Set("_login",new LoginAttempt95(async(method,payload)=>{var result=await rpc(method,payload);if(method=="launch"){launchEntered.SetResult();await launchRelease.Task;}return result;}));
                    Credentials();int count=boundary.Starts;var launching=(Task)Call("LoginAsync")!;await launchEntered.Task;
                    var closeLaunch=new System.ComponentModel.CancelEventArgs();Call("OnClosing",w,closeLaunch);
                    Button("LaunchButton").RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Check(closeLaunch.Cancel&&boundary.Starts==count+1,"WPF_close_during_launch_keeps_single_owner");
                    launchRelease.SetResult();await launching;
                    Check((bool)Field("_owned")&&!Button("LaunchButton").IsEnabled&&password.Password.Length==0,"WPF_original_launch_state_and_password_cleared");
                    Check(((System.Windows.Controls.TextBlock)Field("StatusText")).Text.StartsWith("游戏已启动"),"WPF_reports_actual_resumed_phase");
                    await Stop();
                    Set("_login",new LoginAttempt95(rpc));Credentials();await (Task)Call("LoginAsync")!;
                    Check(boundary.Starts==count+2,"WPF_retry_after_stop_succeeds");await Stop();
                    var remember=(System.Windows.Controls.CheckBox)Field("RememberAccount");remember.IsChecked=true;Call("SaveRememberedAccount","fixture-user");
                    var memory=Path.Combine(AppContext.BaseDirectory,"test-user","launcher-user.json");using(var stored=JsonDocument.Parse(File.ReadAllText(memory)))
                        Check(stored.RootElement.EnumerateObject().Select(x=>x.Name).SequenceEqual(new[]{"account"}),"remember_account_stores_no_password");
                    remember.IsChecked=false;Call("SaveRememberedAccount","");Check(!File.Exists(memory),"uncheck_remember_deletes_account_preference");
                    Call("SetRegistration",true);Check(((System.Windows.Controls.StackPanel)Field("RegisterFields")).Visibility==System.Windows.Visibility.Visible,"WPF_real_registration_tab");
                    completed.SetResult();
                }
                catch(Exception ex){completed.SetException(ex);}
                finally{dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);}
            }));
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();return completed.Task;
    }
}
sealed class OffscreenSource:System.Windows.PresentationSource
{
    public override System.Windows.Media.Visual RootVisual{get;set;}=null!;
    protected override System.Windows.Media.CompositionTarget GetCompositionTargetCore()=>null!;
    public override bool IsDisposed=>false;
}
sealed class Lines:TextReader
{
    readonly Channel<string> channel=Channel.CreateUnbounded<string>();
    public void Send(string line)=>channel.Writer.TryWrite(line);
    public override async Task<string?> ReadLineAsync()=>await channel.Reader.ReadAsync();
}
sealed class Replies:TextWriter
{
    readonly Channel<string> channel=Channel.CreateUnbounded<string>();public string Captured="";
    public override Encoding Encoding=>Encoding.UTF8;
    public override Task WriteLineAsync(string? value){Captured+=value;channel.Writer.TryWrite(value!);return Task.CompletedTask;}
    public async Task<string> Next()=>await channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
}
sealed class Boundary(string root):IProcessBoundary95
{
    public int Starts;public Child Child=new(root);
    public Spawn95 CreateSuspended(SpawnSpec95 spec){Starts++;Child=new(root);return new(Child);}
    public Presence95 Observe(ProcessIdentity95 expected)=>Child.Exited?Presence95.Gone:Child.Unknown?Presence95.Unknown:Presence95.MatchingAlive;
    public IChild95? AttachExact(ProcessIdentity95 expected)=>null;
}
sealed class Child(string root):IChild95
{
    public bool Exited,Unknown;
    public ProcessIdentity95 Identity{get;}=new(123,10,Path.Combine(root,"ARAD.exe"));
    public ChildState95 Probe()=>Exited?ChildState95.Exited:Unknown?ChildState95.Unknown:ChildState95.Alive;
    public Resume95 Resume()=>Resume95.Resumed;
    public bool TerminateAndConfirmExit(){Exited=true;return true;}
    public void Dispose(){}
}
sealed class Network:IDisposable
{
    readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;
    public bool Ready=true,AuthenticationAccepted=true;public int Port{get;}
    public Network(){listener.Start();Port=((IPEndPoint)listener.LocalEndpoint).Port;loop=Task.Run(Accept);}
    async Task Accept()
    {
        try{while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);_ = Handle(client);}}
        catch(Exception e)when(e is OperationCanceledException or SocketException){}
    }
    async Task Handle(TcpClient client)
    {
        using(client)try
        {
            var stream=client.GetStream();var buffer=new byte[4096];int n=await stream.ReadAsync(buffer,stop.Token);if(n==0)return;
            bool verify=Encoding.ASCII.GetString(buffer,0,n).StartsWith("POST /client/account/verify ");
            var body=verify?Encoding.UTF8.GetBytes(AuthenticationAccepted?"{\"ok\":true,\"code\":\"verified\"}":"{\"ok\":false,\"code\":\"invalid_credentials\"}"):(Ready?new byte[32]:new byte[1]);
            var head=$"HTTP/1.1 {(verify&&!AuthenticationAccepted?401:200)} Test\r\nContent-Type: {(verify?"application/json":"application/octet-stream")}\r\nContent-Length: {body.Length}\r\nX-95JP-Process-Id: 123\r\nX-95JP-Process-Start-Utc: 2026-11-14T00:00:00Z\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head),stop.Token);await stream.WriteAsync(body,stop.Token);
        }catch(Exception e)when(e is IOException or OperationCanceledException or SocketException){}
    }
    public void Dispose(){stop.Cancel();listener.Stop();loop.GetAwaiter().GetResult();stop.Dispose();}
}
