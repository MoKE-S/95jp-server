// 定级：一级（请求身份/实例绑定）。拒绝只针对当前请求；重新认证可恢复。
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;

internal sealed class SessionGate(string key, Func<string> gameIdentity)
{
    public string Instance {get;}=Guid.NewGuid().ToString("N");
    public string GameIdentity()=>gameIdentity();
    public bool Authorized(string supplied)=>CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    public string Ticket(string nonce,string identity)=>Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),Encoding.UTF8.GetBytes(Instance+"\n"+identity+"\n"+nonce)));
    public bool Valid(string nonce,string ticket,string identity)=>Guid.TryParseExact(nonce,"N",out _)&&CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(ticket),Encoding.UTF8.GetBytes(Ticket(nonce,identity)));
    public async Task Invoke(HttpContext ctx,RequestDelegate next)
    {
        ctx.Response.Headers.CacheControl="no-store";
        if(!Authorized(ctx.Request.Headers["X-GM-Bridge-Key"].ToString())){await Error(ctx,401,"管理连接认证失败，请核对后重新连接");return;}
        ctx.Response.Headers["X-GM-Bridge-Instance"]=Instance;
        if(ctx.Request.Path=="/bridge/health"&&ctx.Request.Method=="GET") {await ctx.Response.WriteAsJsonAsync(new{success=true,instance=Instance,version="gm95-02-r1"});return;}
        string identity;
        try{identity=GameIdentity();}
        catch(IOException){await Error(ctx,503,"游戏实例回执暂不可读，请稍后重新连接");return;}
        catch(JsonException){await Error(ctx,503,"游戏实例回执尚未就绪，请稍后重新连接");return;}
        if(ctx.Request.Path=="/bridge/session"&&ctx.Request.Method=="POST")
        {
            var request=await ctx.Request.ReadFromJsonAsync<SessionRequest>(ctx.RequestAborted);
            if(request is null||!Guid.TryParseExact(request.Nonce,"N",out _)){await Error(ctx,400,"连接标识无效");return;}
            await ctx.Response.WriteAsJsonAsync(new{success=true,instance=Instance,gameIdentity=identity,ticket=Ticket(request.Nonce,identity)});return;
        }
        if(!Valid(ctx.Request.Headers["X-GM-Session-Nonce"].ToString(),ctx.Request.Headers["X-GM-Session"].ToString(),identity))
        {await Error(ctx,409,"管理会话或游戏实例已经变化，请重新连接");return;}
        await next(ctx);
    }
    static Task Error(HttpContext ctx,int code,string reason){ctx.Response.StatusCode=code;return ctx.Response.WriteAsJsonAsync(new{success=false,error=reason});}
    internal sealed record SessionRequest(string Nonce);
}
