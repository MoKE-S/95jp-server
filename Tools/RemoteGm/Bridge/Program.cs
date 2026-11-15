// 定级：一级。私有管理桥复用原GM后端，经真实loopback调用游戏owner，不直接写玩家库。
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
AssemblyLoadContext.Default.Resolving+=(_,n)=>File.Exists(Path.Combine(AppContext.BaseDirectory,n.Name+".dll"))?AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,n.Name+".dll")):null;
if(args.Length==2&&args[0]=="--storage-probe")
{
 var library=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,"GmTool95Lite.dll"));var t=library.GetType("GmTool95CN.S5A9.S5A9Config",true)!;var seedConfig=Activator.CreateInstance(t)!;t.GetProperty("DataDir")!.SetValue(seedConfig,args[1]);
 var open=library.GetType("GmTool95CN.S5A9.S5A9Sqlite",true)!.GetMethod("Open",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)!;
 using var connection=(System.Data.Common.DbConnection)open.Invoke(null,[seedConfig])!;using var command=connection.CreateCommand();command.CommandText="UPDATE characters SET level=level WHERE id<0";
 bool refused=false;try{command.ExecuteNonQuery();}catch(System.Data.Common.DbException error){refused=Convert.ToInt32(error.GetType().GetProperty("SqliteErrorCode")!.GetValue(error))==8;}
 if(!refused)throw new Exception("Read-only storage contract failed");Console.WriteLine(JsonSerializer.Serialize(new{read_only_SQLite=true,write_refused_error_code=8,player_rows_modified=0}));return;
}
bool probe=args.Contains("--probe");
BridgeConfig config;
if(probe){var d=Path.Combine(Path.GetTempPath(),"GM95-02-bridge-probe-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(d);config=new("127.0.0.1",49001,49002,d,d,"",Path.Combine(d,"Script.pvf"),0,"fixture-key-only");}
else {if(args.Length!=2||args[0]!="--config")throw new ArgumentException("--config <private.json>");config=JsonSerializer.Deserialize<BridgeConfig>(File.ReadAllText(args[1]),new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??throw new Exception("Missing config");if(config.Host!="127.0.0.1"||config.AccessKey.Length<24)throw new Exception("Private loopback/key configuration invalid");}
// 原组件整体带Windows标注；后端按固定反射合同加载，跨平台能力另以实际Linux探针验证。
var lite=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,"GmTool95Lite.dll"));
var configType=lite.GetType("GmTool95CN.S5A9.S5A9Config",true)!;var seed=Activator.CreateInstance(configType)!;
foreach(var property in new Dictionary<string,object>{{"Host",config.Host},{"GmPort",config.GmPort},{"WebPort",config.WebPort},{"DataDir",config.DataDir},{"ServerDir",config.ServerDir},{"NpkPath",config.NpkPath},{"PvfPath",config.PvfPath},{"LevelCap",95},{"Delivery","mail"}})configType.GetProperty(property.Key)!.SetValue(seed,property.Value);
var original=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,"95JP-Launcher.dll"));
var type=original.GetType("Launcher95.Wpf.Gm.MoJieHost",true)!;
var start=type.GetMethod("StartWithConfig",BindingFlags.NonPublic|BindingFlags.Static)??throw new Exception("Original GM backend entry missing");
object backend;
try{backend=start.Invoke(null,[seed])??throw new Exception("Backend did not start");}catch(TargetInvocationException e){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException??e).Throw();throw;}
await using var lifetime=(IAsyncDisposable)backend;
string url=(string)type.GetProperty("Url")!.GetValue(backend)!;
using var upstream=new HttpClient(new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false}){BaseAddress=new Uri(url),Timeout=TimeSpan.FromSeconds(65)};
if(probe){using var reply=await upstream.GetAsync("/api/status");string text=await reply.Content.ReadAsStringAsync();using var json=JsonDocument.Parse(text);
var originalApp=(WebApplication)type.GetFields(BindingFlags.Instance|BindingFlags.NonPublic).Single(f=>f.FieldType==typeof(WebApplication)).GetValue(backend)!;
var endpoints=((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)originalApp).DataSources.SelectMany(s=>s.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().Select(e=>new{path=e.RoutePattern.RawText,methods=e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods}).ToArray();
Console.WriteLine(JsonSerializer.Serialize(new{probe=true,backend_started=true,http_status=(int)reply.StatusCode,json_reply=true,endpoints,original_app_main_executed=false,game_started=false,production_db_written=false}));return;}
if(string.IsNullOrEmpty(config.GameReadyPath)||string.IsNullOrEmpty(config.ExpectedCommit))throw new Exception("Game instance binding is required");
var builder=WebApplication.CreateSlimBuilder(new WebApplicationOptions{Args=[],ContentRootPath=AppContext.BaseDirectory,ApplicationName=typeof(BridgeConfig).Assembly.GetName().Name});builder.Logging.ClearProviders();
if(config.DirectTls)
{
 if(string.IsNullOrWhiteSpace(config.CertificatePath)||!File.Exists(config.CertificatePath))throw new InvalidDataException("Direct management requires an installed TLS certificate");
 builder.WebHost.ConfigureKestrel(options=>options.ListenAnyIP(config.ListenPort,listener=>listener.UseHttps(config.CertificatePath,config.CertificatePassword)));
}
else builder.WebHost.UseUrls("http://0.0.0.0:"+config.ListenPort);
builder.WebHost.ConfigureKestrel(o=>o.Limits.MaxRequestBodySize=128*1024);
var app=builder.Build();
using var gameOwner = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
{ BaseAddress = new Uri($"http://127.0.0.1:{config.WebPort}"), Timeout = TimeSpan.FromSeconds(65) };
var sqliteType = lite.GetType("GmTool95CN.S5A9.S5A9Sqlite", true)!;
var resolveId = sqliteType.GetMethod("TryResolveCharacterId", BindingFlags.Static | BindingFlags.Public)!;
var openReadOnly = sqliteType.GetMethod("Open", BindingFlags.Static | BindingFlags.Public)!;
GmCharacter? ResolveTarget(string key)
{
 object?[] values = [seed, key, 0];
 if (!(bool)resolveId.Invoke(null, values)!) return null;
 int id = (int)values[2]!;
 using var connection = (System.Data.Common.DbConnection)openReadOnly.Invoke(null, [seed])!;
 using var command = connection.CreateCommand();
 command.CommandText = "SELECT account,name FROM characters WHERE id=$id";
 var parameter = command.CreateParameter(); parameter.ParameterName = "$id"; parameter.Value = id; command.Parameters.Add(parameter);
 using var row = command.ExecuteReader();
 return row.Read() ? new(id, row.GetString(0), row.GetString(1)) : null;
}
var honorOwner = new HonorOwnerAdapter(gameOwner, ResolveTarget);
var capacityOwner = new CapacityOwnerAdapter(gameOwner, ResolveTarget);
var accountRegistration = new AccountRegistrationAdapter(gameOwner);
var accountAdministration = new AccountAdministrationAdapter(gameOwner);
var gate=new SessionGate(config.AccessKey,()=>{
 using var ready=JsonDocument.Parse(File.ReadAllText(config.GameReadyPath));var value=ready.RootElement;
 if(value.GetProperty("Commit").GetString()!=config.ExpectedCommit||value.GetProperty("GmPort").GetInt32()!=config.GmPort||value.GetProperty("GmWebPort").GetInt32()!=config.WebPort)throw new IOException("Game binding mismatch");
 return value.GetProperty("ProcessStartedUtc").GetString()+"/"+config.ExpectedCommit;
});
app.Use(gate.Invoke);
app.Run(async ctx=>{
 try{
  string path=ctx.Request.Path.Value??"";
  if(path=="/api/v3/character-appearance"&&ctx.Request.Method=="GET")
  {
   string id=ctx.Request.Query["id"].ToString();int split=id.IndexOf(':');
   if(split<=0||split==id.Length-1){ctx.Response.StatusCode=400;await ctx.Response.WriteAsJsonAsync(new{success=false,error="角色标识无效"});return;}
   using var source=await gameOwner.GetAsync("/api/characters/"+Uri.EscapeDataString(id[..split])+"/"+Uri.EscapeDataString(id[(split+1)..])+"/appearance",ctx.RequestAborted);
   ctx.Response.StatusCode=(int)source.StatusCode;ctx.Response.ContentType="application/json";
   await source.Content.CopyToAsync(ctx.Response.Body,ctx.RequestAborted);return;
  }
  if (path == "/api/v3/honor" && ctx.Request.Method is "GET" or "POST")
  { await (await honorOwner.HandleAsync(ctx)).ExecuteAsync(ctx); return; }
  if (path == "/api/v3/character/limits" && ctx.Request.Method is "GET" or "POST")
  { await (await capacityOwner.HandleAsync(ctx)).ExecuteAsync(ctx); return; }
  if (path == "/api/v3/accounts/register" && ctx.Request.Method == "POST")
  { await (await accountRegistration.HandleAsync(ctx)).ExecuteAsync(ctx); return; }
  if (path is "/api/v3/accounts/password" or "/api/v3/accounts/status" && ctx.Request.Method == "POST")
  { await (await accountAdministration.HandleAsync(ctx, path.EndsWith("/password", StringComparison.Ordinal))).ExecuteAsync(ctx); return; }
  if(ctx.Request.Method=="POST"&&new[]{"/api/v3/guild","/api/v3/guild/rename","/api/v3/guild/npcs/max","/api/v3/marriage/max","/api/v3/skin-unlock","/api/v3/pvp"}.Contains(path,StringComparer.Ordinal))
  {ctx.Response.StatusCode=422;await ctx.Response.WriteAsJsonAsync(new{success=false,error="该功能的原实现直接修改存档，正在迁移到游戏服务；本次未写入，可继续使用其它功能"});return;}
  if(ctx.Request.Method=="POST"&&path is "/api/launcher/raid-start" or "/api/launcher/drop-control" or "/api/launcher/monster-ai")
  {ctx.Response.StatusCode=422;await ctx.Response.WriteAsJsonAsync(new{success=false,error="该配置的运行实例与文件重载尚未完成远端验收，本次未修改"});return;}
  // 原本地安装/源路径修改及本地重启不属于远端GM管理，不能把它们执行在桥容器中。
  if((ctx.Request.Method=="POST"&&path is "/api/v3/settings" or "/api/v3/settings/probe" or "/api/v3/server/restart-gm")||path.StartsWith("/api/v3/debug/",StringComparison.Ordinal))
  {ctx.Response.StatusCode=422;await ctx.Response.WriteAsJsonAsync(new{success=false,error="该操作属于原一体端本地安装配置，请使用独立管理连接设置；远端服务由独立部署维护"});return;}
  if(!(path.StartsWith("/api/v3/",StringComparison.Ordinal)||path.StartsWith("/api/launcher/",StringComparison.Ordinal)||path=="/api/status")||ctx.Request.Method is not ("GET" or "POST"))
  {ctx.Response.StatusCode=404;await ctx.Response.WriteAsJsonAsync(new{success=false,error="未知管理接口"});return;}
  var uri=ctx.Request.Path+ctx.Request.QueryString;
  using var request=new HttpRequestMessage(new HttpMethod(ctx.Request.Method),new Uri(upstream.BaseAddress!,uri));
  if(ctx.Request.ContentLength is >0||ctx.Request.Headers.ContainsKey("Transfer-Encoding"))
  {
   if(ctx.Request.Method=="POST"&&path=="/api/v3/grant")
   {
    using var grant=await JsonDocument.ParseAsync(ctx.Request.Body,cancellationToken:ctx.RequestAborted);
    if(grant.RootElement.TryGetProperty("items",out var items)&&items.ValueKind==JsonValueKind.Array)
     foreach(var item in items.EnumerateArray())
      if(item.TryGetProperty("amplify",out var stat)&&stat.ValueKind==JsonValueKind.Number&&stat.GetInt32()>0&&(!item.TryGetProperty("amplifyValue",out var basis)||!basis.TryGetInt32(out int value)||value<1||value>65535))
      {ctx.Response.StatusCode=400;await ctx.Response.WriteAsJsonAsync(new{success=false,error="请显式填写异次元基础值1–65535；增幅等级与基础值分别保存"});return;}
    request.Content=new StringContent(grant.RootElement.GetRawText(),Encoding.UTF8,"application/json");
   }
   else request.Content=new StreamContent(ctx.Request.Body);
  }
  // 不转发Origin/Forwarded/Host、认证头或任意绝对目标；只保留原接口需要的内容类型和确认头。
  foreach(var name in new[]{"Accept","X-GM-Request"})if(ctx.Request.Headers.TryGetValue(name,out var value))request.Headers.TryAddWithoutValidation(name,value.ToArray());
  if(request.Content is not null&&request.Content.Headers.ContentType is null&&ctx.Request.ContentType is not null)request.Content.Headers.TryAddWithoutValidation("Content-Type",ctx.Request.ContentType);
  request.Headers.ConnectionClose=true;
  using var response=await upstream.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ctx.RequestAborted);ctx.Response.StatusCode=(int)response.StatusCode;
  foreach(var h in response.Headers.Concat(response.Content.Headers)){if(h.Key.Equals("Transfer-Encoding",StringComparison.OrdinalIgnoreCase)||h.Key.Equals("Connection",StringComparison.OrdinalIgnoreCase))continue;ctx.Response.Headers[h.Key]=h.Value.ToArray();}
  await response.Content.CopyToAsync(ctx.Response.Body,ctx.RequestAborted);
 }catch(OperationCanceledException)when(ctx.RequestAborted.IsCancellationRequested){}
 catch(HttpRequestException){if(!ctx.Response.HasStarted){ctx.Response.StatusCode=502;await ctx.Response.WriteAsJsonAsync(new{success=false,error="管理后端连接中断，请刷新确认结果"});}}
 catch(Exception e){Console.Error.WriteLine(e.GetType().FullName+"\n"+e.StackTrace);if(!ctx.Response.HasStarted){ctx.Response.StatusCode=500;await ctx.Response.WriteAsJsonAsync(new{success=false,error="管理内部错误，请检查回执确认结果后重试"});}}
});
Console.WriteLine(JsonSerializer.Serialize(new{ready=true,bridge="gm95-02-r8",listenPort=config.ListenPort,directTls=config.DirectTls,sessionRequired=true}));
await app.RunAsync();
internal sealed record BridgeConfig(string Host,int GmPort,int WebPort,string DataDir,string ServerDir,string NpkPath,string PvfPath,int ListenPort,string AccessKey,string GameReadyPath="",string ExpectedCommit="",bool DirectTls=false,string CertificatePath="",string CertificatePassword="");
