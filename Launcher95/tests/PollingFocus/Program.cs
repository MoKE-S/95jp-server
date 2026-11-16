// 定级：二级。真实 WPF 和私有 Host 的轮询控件回归；不 Show、不输入真实凭据、不启动游戏。
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Dfo95.Launcher;

static class Program
{
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
    static int passed,failed;
    static void Check(bool ok,string name){if(ok){passed++;Console.WriteLine("PASS "+name);}else{failed++;Console.WriteLine("FAIL "+name);}}
    static void Pump(Task task)
    {
        var end=DateTime.UtcNow.AddSeconds(10);
        while(!task.IsCompleted)
        {
            if(DateTime.UtcNow>end)throw new TimeoutException("fixture wait");
            var frame=new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }
    [STAThread] static int Main()
    {
        var app=new App();app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var window=new MainWindow();
        typeof(MainWindow).GetField("_userDataDirectory",Flags)!.SetValue(window,Path.Combine(AppContext.BaseDirectory,"test-user"));
        object Field(string name)=>typeof(MainWindow).GetField(name,Flags)!.GetValue(window)!;
        void Set(string name,object value)=>typeof(MainWindow).GetField(name,Flags)!.SetValue(window,value);
        object? Invoke(string name,params object?[] values)=>typeof(MainWindow).GetMethod(name,Flags)!.Invoke(window,values);
        var client=Path.Combine(AppContext.BaseDirectory,"empty-fixture-client");Directory.CreateDirectory(client);
        var policy=Path.Combine(AppContext.BaseDirectory,"focus-policy.json");
        File.WriteAllText(policy,JsonSerializer.Serialize(new{clientRoot=client,workspaceId="focus-fixture",binarySha256=new Dictionary<string,string>(),displayNpks=Array.Empty<string>()}));
        var host=(HostClient95)Field("_host");host.Start(policy);
        try
        {
            Pump(host.Call("initialize"));Set("_ready",true);
            var account=(TextBox)Field("AccountBox");var password=(PasswordBox)Field("PasswordInput");
            account.Text="fixture-account";password.Password="fixture-only";
            ((TextBox)Field("RegisterAccountBox")).Text="fixture-registration";
            ((PasswordBox)Field("RegisterPasswordBox")).Password="fixture-only";
            ((PasswordBox)Field("RegisterConfirmBox")).Password="fixture-only";
            Invoke("UpdateButtons");
            var inputs=new[]{"AccountBox","PasswordInput","RegisterAccountBox","RegisterPasswordBox","RegisterConfirmBox","PasswordVisible","ChangeAccountBox","ChangeCurrentBox","ChangeNewBox","ChangeConfirmBox"};
            int disabled=0;
            foreach(var name in inputs)((UIElement)Field(name)).IsEnabledChanged+=(_,e)=>{if(e.NewValue is false)disabled++;};
            foreach(var input in inputs)
            {
                FocusManager.SetFocusedElement(window,(IInputElement)Field(input));
                account.Select(3,4);int start=disabled;
                var refresh=(Task)Invoke("Refresh")!;
                // 输入事件会重新求按钮状态；轮询在途也不能让这个动作禁用当前编辑框。
                Invoke("UpdateButtons");
                Check(inputs.All(name=>((UIElement)Field(name)).IsEnabled),"inputs_enabled_during_poll_"+input);
                Pump(refresh);
                Check(disabled==start,"no_disable_enable_focus_break_"+input);
                Check(account.SelectionStart==3&&account.SelectionLength==4&&account.Text=="fixture-account"&&password.Password=="fixture-only","input_selection_and_contents_preserved_"+input);
            }
            int before=disabled;
            var timer=(DispatcherTimer)Field("_timer");timer.Interval=TimeSpan.FromMilliseconds(30);
            var idField=typeof(HostClient95).GetField("_id",Flags)!;int initial=(int)idField.GetValue(host)!;
            timer.Start();
            var elapsed=new TaskCompletionSource();
            var wait=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(10)};
            wait.Tick+=(_,_)=>{if((int)idField.GetValue(host)!>=initial+3&&!(bool)Field("_busy")){wait.Stop();elapsed.SetResult();}};
            wait.Start();Pump(elapsed.Task);timer.Stop();
            Check(disabled==before,"actual_dispatcher_timer_keeps_inputs_enabled");
            Check(!(bool)Field("_busy"),"poll_returns_to_idle");
            // 前台提交仍沿原忙状态禁用输入，避免本修复放开实际提交门禁。
            var release=new TaskCompletionSource();
            var foreground=(Task)Invoke("Work",new Func<Task>(()=>release.Task))!;
            Check(inputs.All(name=>!((UIElement)Field(name)).IsEnabled),"foreground_operation_still_locks_inputs");
            release.SetResult();Pump(foreground);
            Check(inputs.All(name=>((UIElement)Field(name)).IsEnabled),"foreground_completion_restores_inputs");
            before=disabled;Pump(host.CloseIdle());Pump((Task)Invoke("Refresh")!);
            Check(disabled==before&&inputs.All(name=>((UIElement)Field(name)).IsEnabled),"failed_poll_does_not_interrupt_input");
            Check(!(bool)Field("_busy"),"failed_poll_not_permanent_busy");
            Console.WriteLine($"cases={passed+failed} passed={passed} failed={failed}");
            return failed==0?0:1;
        }
        finally{((DispatcherTimer)Field("_timer")).Stop();if(host.IsRunning)Pump(host.CloseIdle());}
    }
}
