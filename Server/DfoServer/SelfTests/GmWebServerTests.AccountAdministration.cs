// 定级：一级（真实SQLite CAS、离线owner、管理HTTP及失败后恢复）。
using System.Net;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    public static async Task RunAccountAdministrationAsync()
    {
        int before=Count;
        string root=Path.Combine(Path.GetTempPath(),"gm-account-cas-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        string path=Path.Combine(root,"game.db"),audit=Path.Combine(root,"audit.jsonl");
        const string first="e10adc3949ba59abbe56e057f20f883e",next="00000000000000000000000000000001";
        var repository=new AuthenticationRepository(path);var auth=new AuthenticationService(repository,100000);var owners=new AccountOwners();
        auth.Create("managed",first);
        var issued=auth.VerifyOrCreateLogin("managed",first,IPAddress.Loopback,"fixture",TimeSpan.FromMinutes(1)).Identity!;
        int port=FreeWebPort(),clientPort=FreeWebPort();while(clientPort==port)clientPort=FreeWebPort();
        using var stop=new CancellationTokenSource();var ready=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var data=new FakeData(audit){AccountManagement=new Infrastructure.GmAccountManagement(repository,owners)};
        var host=Network.Management.GmWebServer.RunWithRechargeAsync(port,clientPort,data,stop.Token,
            options:new ServerOptions{ListenAddress="127.0.0.1"},started:ready.SetResult,
            updateAccount:(account,revision,digest,disabled)=>auth.UpdateNativeAccount(owners,account,revision,digest,disabled));
        try
        {
            await AwaitWebStart(host,ready.Task);using var management=WebClient("127.0.0.1",port);using var client=WebClient("127.0.0.1",clientPort);
            async Task<(int Code,JsonElement Value)> Post(HttpClient http,string action,object body,bool header=true)
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,"/api/accounts/"+action)
                {Content=new StringContent(JsonSerializer.Serialize(body),Encoding.UTF8,"application/json")};
                if(header)request.Headers.Add("X-GM-Request","1");using var response=await http.SendAsync(request);
                string reply=await response.Content.ReadAsStringAsync();That(!reply.Contains(first)&&!reply.Contains(next),"管理响应不回显登录凭据");
                return((int)response.StatusCode,reply.Length==0?default:JsonSerializer.Deserialize<JsonElement>(reply));
            }
            object Status(long revision,bool disabled=true)=>new{account="MANAGED",revision,disabled,confirm=true};
            long original=repository.Find("managed")!.Revision;
            That((await Post(management,"status",Status(original),false)).Code==403,"缺管理请求头不能改账号");
            That((await Post(client,"status",Status(original))).Code==403,"公开客户端监听不能改账号");
            That((await Post(management,"status",Status(-1))).Code==400,"负版本无存储副作用");
            bool disconnected=false;
            using(var online=owners.Acquire("managed",()=>disconnected=true))
            {
                That((await Post(management,"status",Status(original))).Code==409,"在线账号拒绝管理变更");
                That(online.IsCurrent&&!disconnected&&repository.Find("managed")!.Revision==original,"管理拒绝不踢在线owner或改版本");
            }
            var disabled=await Post(management,"status",Status(original));
            That(disabled.Code==200&&disabled.Value.GetProperty("revision").GetInt64()==original+1&&repository.Find("managed")!.Disabled&&
                disabled.Value.GetProperty("data").GetProperty("account").GetString()=="managed"&&
                disabled.Value.GetProperty("data").GetProperty("revision").GetInt64()==original+1,"离线后同请求恢复，原桥和独立工具均收到已提交版本");
            That((await Post(management,"status",Status(original,false))).Code==409&&repository.Find("managed")!.Disabled,"旧版本不覆盖较新封禁");
            That((await Post(management,"status",Status(original+1,false))).Code==200,"刷新版本后可以解封");
            var changed=await Post(management,"password",new{account="managed",revision=original+2,digest=next.ToUpperInvariant(),confirm=true});
            That(changed.Code==200&&repository.Find("managed")!.Revision==original+3,"改密一次提交递增版本");
            That(!Login(auth,"managed",first)&&Login(auth,"managed",next)&&issued.AuthGeneration==original,"新登录只接受新凭据，不改写已发行身份元数据");
            using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString()))
            {
                db.Open();using var command=db.CreateCommand();
                command.CommandText="CREATE TRIGGER reject_admin_update AFTER UPDATE ON accounts WHEN NEW.account_id='managed' BEGIN SELECT RAISE(ABORT,'fixture-secret-must-not-log'); END";command.ExecuteNonQuery();
            }
            That((await Post(management,"status",Status(original+3))).Code==503,"SQL中途失败不返回成功");
            That(repository.Find("managed") is {Disabled:false} current&&current.Revision==original+3&&Login(auth,"managed",next),"真实SQL回滚保全密码、启停和版本");
            using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString()))
            {db.Open();using var command=db.CreateCommand();command.CommandText="DROP TRIGGER reject_admin_update";command.ExecuteNonQuery();}
            That((await Post(management,"status",Status(original+3))).Code==200,"存储故障解除后同版本可恢复");
            var race=await Task.WhenAll(Post(management,"status",Status(original+4,false)),Post(management,"status",Status(original+4,false)));
            That(race.Count(x=>x.Code==200)==1&&race.Count(x=>x.Code==409)==1&&repository.Find("managed")!.Revision==original+5,"并发同版本只有一个CAS成功");
            var plain=await Post(management,"password",new{account="managed",revision=original+5,password="123456",confirm=true});
            That(plain.Code==200&&plain.Value.GetProperty("ok").GetBoolean()&&repository.Find("managed")!.Revision==original+6&&Login(auth,"managed",first),
                "原摘要回调已装配时独立工具密码仍沿相同owner和真实CAS提交");
            That(owners.TrackedAccounts==0,"管理请求结束释放精确离线owner");
            string events=File.ReadAllText(audit);That(!events.Contains(first)&&!events.Contains(next)&&!events.Contains("fixture-secret-must-not-log"),"审计不记录凭据或可能携带凭据的异常消息");
        }
        finally{stop.Cancel();await host.WaitAsync(TimeSpan.FromSeconds(5));TestFiles.DeleteDirectory(root,true);}
        Console.WriteLine($"PASS management account CAS and owner ({Count-before} checks)");
    }
}
