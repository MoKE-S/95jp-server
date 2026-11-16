using System.IO;
using Expression = System.Linq.Expressions.Expression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Dfo95.Launcher;
using DfoServer.Game.Auth;
using DfoServer.Persistence;

static class Program
{
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
    static int passed;
    static void Check(bool condition,string name){if(!condition)throw new Exception(name);passed++;Console.WriteLine("PASS "+name);}
    static void Pump(Task task)
    {
        var end=DateTime.UtcNow.AddSeconds(20);
        while(!task.IsCompleted){if(DateTime.UtcNow>end)throw new TimeoutException();var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);}
        task.GetAwaiter().GetResult();
    }
    [STAThread] static int Main(string[] args)
    {
        string root=Path.GetFullPath(args[0]);Directory.CreateDirectory(root);
        var accounts=new AuthenticationService(new AuthenticationRepository(Path.Combine(root,"game.db")),100000);
        string Digest(string value)=>Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        accounts.RegisterNativeAccount("player",Digest("old-only"));
        int port;using(var probe=new TcpListener(IPAddress.Loopback,0)){probe.Start();port=((IPEndPoint)probe.LocalEndpoint).Port;}
        using var stop=new CancellationTokenSource();var ready=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var assembly=typeof(AuthenticationService).Assembly;
        var ownerType=assembly.GetType("DfoServer.Game.Accounts.AccountOwners")!;
        var ownerConstructor=ownerType.GetConstructors(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Single();
        var owners=ownerConstructor.Invoke(ownerConstructor.GetParameters().Select(p=>p.HasDefaultValue?p.DefaultValue:null).ToArray());
        var serverMethod=assembly.GetType("DfoServer.Network.Management.GmWebServer")!.GetMethod("RunWithRechargeAsync",BindingFlags.Static|BindingFlags.Public)!;
        var parameters=serverMethod.GetParameters().Select(p=>p.HasDefaultValue?p.DefaultValue:null).ToArray();
        void Arg(string name,object value)=>parameters[Array.FindIndex(serverMethod.GetParameters(),p=>p.Name==name)]=value;
        var data=Activator.CreateInstance(assembly.GetType("DfoServer.GmWebServerTests+FakeData")!,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,[Path.Combine(root,"audit.jsonl")],null)!;
        var options=Activator.CreateInstance(assembly.GetType("DfoServer.ServerOptions")!,nonPublic:true)!;
        options.GetType().GetProperty("ListenAddress")!.SetValue(options,"127.0.0.1");
        Arg("port",0);Arg("rechargePort",port);Arg("data",data);Arg("stop",stop.Token);Arg("options",options);Arg("started",new Action<bool>(v=>ready.TrySetResult(v)));
        var delegateType=serverMethod.GetParameters().Single(p=>p.Name=="changePassword").ParameterType;
        var names=new[]{Expression.Parameter(typeof(string),"account"),Expression.Parameter(typeof(string),"old"),Expression.Parameter(typeof(string),"next")};
        var body=Expression.Call(Expression.Constant(accounts),typeof(AuthenticationService).GetMethod("ChangeNativePassword",BindingFlags.Instance|BindingFlags.NonPublic)!,
            Expression.Constant(owners),names[0],names[1],names[2]);
        Arg("changePassword",Expression.Lambda(delegateType,body,names).Compile());
        var web=(Task)serverMethod.Invoke(null,parameters)!;Pump(ready.Task);Check(ready.Task.Result,"real_password_server_ready");
        var app=new App();app.InitializeComponent();SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var window=new MainWindow();
        object Field(string name)=>typeof(MainWindow).GetField(name,Flags)!.GetValue(window)!;
        void Set(string name,object value)=>typeof(MainWindow).GetField(name,Flags)!.SetValue(window,value);
        object? Call(string name,params object?[] values)=>typeof(MainWindow).GetMethod(name,Flags)!.Invoke(window,values);
        Set("_userDataDirectory",Path.Combine(root,"user"));
        ((TextBox)Field("ClientPath")).Text=root;((TextBox)Field("GameHost")).Text="127.0.0.1";((TextBox)Field("DirectoryPort")).Text="23100";((TextBox)Field("GeometryUri")).Text=$"http://127.0.0.1:{port}/client/displaycompat-world";
        Set("_nativePort",23120);Set("_webPort",port);
        string policy=Path.Combine(root,"policy.json");File.WriteAllText(policy,JsonSerializer.Serialize(new{clientRoot=root,workspaceId="password-ui",binarySha256=new Dictionary<string,string>(),displayNpks=Array.Empty<string>()}));
        var host=(HostClient95)Field("_host");host.Start(policy);Pump(host.Call("initialize"));Set("_ready",true);Call("SetAccountPage",2);
        var account=(TextBox)Field("ChangeAccountBox");var old=(PasswordBox)Field("ChangeCurrentBox");var next=(PasswordBox)Field("ChangeNewBox");var confirm=(PasswordBox)Field("ChangeConfirmBox");
        try
        {
            account.Text="player";old.Password="old-only";next.Password="new-only";confirm.Password="mismatch";Call("UpdateButtons");
            Check(!((Button)Field("ChangePasswordButton")).IsEnabled,"mismatched_new_password_disabled");
            Pump((Task)Call("ChangePasswordAsync")!);
            Check(old.Password=="old-only"&&confirm.Password=="mismatch","mismatch_keeps_input_without_submission");
            old.Password="wrong-only";confirm.Password="new-only";Pump((Task)Call("ChangePasswordAsync")!);
            Check(((TextBlock)Field("ChangeResult")).Text.Contains("原密码错误"),"real_WPF_Host_HTTP_wrong_original_password");
            Check(old.Password.Length==0&&next.Password.Length==0&&confirm.Password.Length==0,"failed_submission_clears_all_passwords");
            Check(accounts.VerifyNativeCredentials("player",Digest("old-only"))==AuthenticationFailure.None,"wrong_original_password_does_not_change_account");
            old.Password="old-only";next.Password="new-only";confirm.Password="new-only";Pump((Task)Call("ChangePasswordAsync")!);
            Check(((TextBlock)Field("ChangeResult")).Text.Contains("修改成功"),"real_WPF_Host_HTTP_password_change_committed");
            Check(((TextBox)Field("AccountBox")).Text=="player"&&((PasswordBox)Field("PasswordInput")).Password.Length==0,"success_fills_login_account_without_stale_password");
            Check(accounts.VerifyNativeCredentials("player",Digest("new-only"))==AuthenticationFailure.None&&accounts.VerifyNativeCredentials("player",Digest("old-only"))==AuthenticationFailure.InvalidCredentials,"committed_new_password_works_and_old_fails");
            var result=((TextBlock)Field("ChangeResult")).Text;Call("UpdateButtons");Check(((TextBlock)Field("ChangeResult")).Text==result,"password_change_result_persists");
            Call("SetAccountPage",0);((PasswordBox)Field("PasswordInput")).Password="visible-only";Call("RevealPasswordClick",window,new RoutedEventArgs());
            Check(((TextBox)Field("PasswordVisible")).Text=="visible-only","password_reveal_uses_current_input");
            ((TextBox)Field("PasswordVisible")).Text="edited-only";Check(((PasswordBox)Field("PasswordInput")).Password=="edited-only","revealed_password_edit_syncs_private_input");
            ((PasswordBox)Field("PasswordInput")).Clear();Check(((TextBox)Field("PasswordVisible")).Text.Length==0,"password_clear_also_clears_visible_copy");
            Call("SetAccountPage",2);Check(((TextBox)Field("PasswordVisible")).Text.Length==0&&((PasswordBox)Field("ChangeNewBox")).Password.Length==0,"tab_change_does_not_leave_password_copy");
            string path=Path.Combine(root,"news.json");File.WriteAllText(path,"{");Check(LauncherNews95.Read(path).Items.Count==0,"bad_news_does_not_throw_or_lock_account_flow");
            File.WriteAllText(path,"{\"items\":[{\"id\":\"a\",\"category\":\"指南\",\"title\":\"Actual\",\"body\":\"Body\"}]}");
            Check(LauncherNews95.Read(path).Items.Single().Title=="Actual","corrected_news_recovers");
            Console.WriteLine($"cases={passed} passed={passed} failed=0");return 0;
        }
        finally{Pump(host.CloseIdle());stop.Cancel();Pump(web);}
    }
}
