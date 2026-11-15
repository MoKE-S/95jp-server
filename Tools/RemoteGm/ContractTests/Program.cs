// 定级：一级（会话与断线合同真实HTTP fixture；不连接玩家库）。
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Dfo95.RemoteGm;
if(args.Length==2&&args[0]=="--tunnel-lifecycle")
{
 await using(var tunnel=OwnedTunnel.Start(args[1]))
 {
  await tunnel.WaitReadyAsync(default);using var wrong=new BridgeHandler(tunnel.Url,"fixture-key-for-no-remote-bridge");
  bool failed=false;try{await wrong.ConnectAsync(default);}catch(HttpRequestException){failed=true;}
  if(!failed)throw new Exception("Unexpected remote bridge exists; inspect before testing");
 }
 Console.WriteLine(JsonSerializer.Serialize(new{ssh_tunnel_started=true,owned_helper_exit_confirmed=true,missing_remote_bridge_recoverable=true,remote_config_modified=false,remote_bridge_deployed=false}));return;
}
string identity="fixture-game-one";int writes=0,checks=0,uncertain=0;
var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var builder=WebApplication.CreateSlimBuilder();builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");await using var app=builder.Build();
var gate=new SessionGate("fixture-key-32-characters-or-longer",()=>identity);app.Use(gate.Invoke);
app.MapGet("/api/v3/read",()=>Results.Json(new{success=true}));
app.MapPost("/api/v3/write",()=>{writes++;return Results.Json(new{success=true});});
app.MapPost("/api/v3/lost",async(HttpContext ctx)=>{writes++;started.TrySetResult();try{await Task.Delay(TimeSpan.FromSeconds(30),ctx.RequestAborted);}catch(OperationCanceledException){}return Results.Json(new{success=true});});
await app.StartAsync();var origin=new Uri(app.Urls.Single());
void Check(bool ok){checks++;if(!ok)throw new Exception("Contract assertion "+checks);}
using(var wrong=new BridgeHandler(origin,"wrong-key")){try{await wrong.ConnectAsync(default);throw new Exception("Expected auth rejection");}catch(HttpRequestException){Check(true);}}
using var h=new BridgeHandler(origin,"fixture-key-32-characters-or-longer");await h.ConnectAsync(default);using var http=new HttpClient(h){BaseAddress=origin};
h.UncertainWrite=()=>uncertain++;
Check((await http.GetAsync("/api/v3/read")).IsSuccessStatusCode);
Check((await http.PostAsJsonAsync("/api/v3/write",new{})).IsSuccessStatusCode&&writes==1);
identity="fixture-game-two";Check((await http.GetAsync("/api/v3/read")).StatusCode==HttpStatusCode.Conflict);Check(writes==1);
await h.ConnectAsync(default);Check((await http.GetAsync("/api/v3/read")).IsSuccessStatusCode);
using(var cancel=new CancellationTokenSource())
{
 var pending=http.PostAsJsonAsync("/api/v3/lost",new{},cancel.Token);await started.Task.WaitAsync(TimeSpan.FromSeconds(5));cancel.Cancel();
 try{await pending;throw new Exception("Expected lost write");}catch(Exception e)when(e is HttpRequestException or OperationCanceledException){Check(writes==2);}
 await Task.Delay(80);Check(writes==2&&uncertain==1);Check((await http.GetAsync("/api/v3/read")).IsSuccessStatusCode);
}
h.Cancel();try{await http.PostAsJsonAsync("/api/v3/write",new{});throw new Exception("Old handler sent request");}catch(Exception e)when(e is HttpRequestException or OperationCanceledException){Check(writes==2);}
using(var replacement=new BridgeHandler(origin,"fixture-key-32-characters-or-longer")){await replacement.ConnectAsync(default);using var client=new HttpClient(replacement){BaseAddress=origin};Check((await client.GetAsync("/api/v3/read")).IsSuccessStatusCode);}
using(var client=new HttpClient()){using var req=new HttpRequestMessage(HttpMethod.Post,new Uri(origin,"api/v3/write"));req.Headers.Add("X-GM-Bridge-Key","fixture-key-32-characters-or-longer");var response=await client.SendAsync(req);Check(response.StatusCode==HttpStatusCode.Conflict&&writes==2);}
await app.StopAsync();int tlsChecks=await TlsConnectionTests.RunAsync();Console.WriteLine(JsonSerializer.Serialize(new{passed=true,checks,tlsChecks,writes_observed=writes,unknown_write_not_retried=true,auth_recovery=true,old_instance_rejected=true,old_handler_cannot_write=true,real_HTTP=true,real_TLS=true,production_access=false}));
