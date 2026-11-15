// 定级：一级（会话归属/取消/未知写入结果）。不自动重发管理写入。
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Dfo95.RemoteGm;
internal sealed record BridgeProfile(string AccessKey,string SshCredentialFile,string SshHostKeySha256,string PythonPath,string TunnelScript);
internal sealed record DirectConnectionProfile(string Host, int Port, string CertificateSha256);
internal sealed class OwnedTunnel:IAsyncDisposable
{
    private readonly Process process;
    public Uri Url {get;private set;}=new Uri("http://127.0.0.1:1/");
    private OwnedTunnel(Process process){this.process=process;}
    public static OwnedTunnel Start(string profilePath)
    {
        var profile=JsonSerializer.Deserialize<BridgeProfile>(File.ReadAllText(profilePath))??throw new InvalidDataException("连接配置为空");
        var start=new ProcessStartInfo(profile.PythonPath){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        start.ArgumentList.Add(profile.TunnelScript);start.ArgumentList.Add("--profile");start.ArgumentList.Add(Path.GetFullPath(profilePath));
        var p=Process.Start(start)??throw new IOException("未能启动私有连接");
        // 始终排空stderr；仅受控状态回报显示错误，不回显SSH认证异常或配置内容。
        _=p.StandardError.ReadToEndAsync();
        return new OwnedTunnel(p);
    }
    public async Task WaitReadyAsync(CancellationToken ct)
    {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(25));
            string line=await process.StandardOutput.ReadLineAsync(timeout.Token)??throw new IOException("私有连接提前退出");
            using var status=JsonDocument.Parse(line);
            if(!status.RootElement.TryGetProperty("ready",out var ready)||!ready.GetBoolean())throw new IOException("私有连接未建立，请检查连接配置后重试");
            var uri=new Uri(status.RootElement.GetProperty("url").GetString()!);
            if(uri.Scheme!="http"||uri.Host!="127.0.0.1"||uri.AbsolutePath!="/")throw new IOException("私有连接地址无效");
            Url=uri;
    }
    public async ValueTask DisposeAsync()
    {
        process.StandardInput.Close();using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // 超时保留精确进程句柄，下一次断开继续等待；未确认退出不启动第二条连接。
        await process.WaitForExitAsync(stop.Token);process.Dispose();
    }
}

internal sealed class BridgeHandler:DelegatingHandler
{
    private readonly string key,nonce=Guid.NewGuid().ToString("N");
    private readonly Uri origin;
    private readonly CancellationTokenSource lifetime=new();
    private string ticket="",instance="";private int disposed;
    public bool Current=>!lifetime.IsCancellationRequested;
    public Func<int?>? AmplifyBaseValue {get;set;}
    public bool ReadOnly {get;init;}
    public Action<string,string,int,bool?>? Observed {get;init;}
    public Action? UncertainWrite {get;set;}
    public BridgeHandler(Uri origin,string key,HttpMessageHandler? transport=null,string? certificateSha256=null):base(transport??CreateTransport(origin,certificateSha256))
    {ValidateOrigin(origin,certificateSha256);this.origin=origin;this.key=key;}
    static void ValidateOrigin(Uri origin,string? pin)
    {
        if(!origin.IsAbsoluteUri||origin.UserInfo.Length!=0||origin.AbsolutePath!="/"||origin.Query.Length!=0||origin.Fragment.Length!=0)
            throw new ArgumentException("管理服务地址无效");
        if(origin.Scheme=="http"&&origin.Host=="127.0.0.1")return;
        if(origin.Scheme!="https"||pin is null||pin.Length!=64||!pin.All(Uri.IsHexDigit))
            throw new ArgumentException("直连管理服务须使用HTTPS和已配置的证书身份");
    }
    static HttpMessageHandler CreateTransport(Uri origin,string? pin)
    {
        ValidateOrigin(origin,pin);
        var transport=new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(5),MaxConnectionsPerServer=8};
        if(origin.Scheme=="https")
        {
            byte[] expected=Convert.FromHexString(pin!);
            transport.SslOptions=new SslClientAuthenticationOptions{RemoteCertificateValidationCallback=(_,certificate,_,_)=>
            {
                if(certificate is null)return false;
                using var actual=X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                var now=DateTime.UtcNow;
                // 固定证书本身是本连接的信任锚；只在此handler接受该自签身份，不放宽全局TLS。
                return now>=actual.NotBefore.ToUniversalTime()&&now<=actual.NotAfter.ToUniversalTime()&&
                    CryptographicOperations.FixedTimeEquals(expected,SHA256.HashData(actual.RawData));
            }};
        }
        return transport;
    }
    public async Task ConnectAsync(CancellationToken ct)
    {
        using var combined=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        using var request=new HttpRequestMessage(HttpMethod.Post,new Uri(origin,"bridge/session")){Content=JsonContent.Create(new{Nonce=nonce})};
        request.Headers.Add("X-GM-Bridge-Key",key);request.Headers.ConnectionClose=true;
        using var response=await base.SendAsync(request,combined.Token);
        if(!response.IsSuccessStatusCode)throw new HttpRequestException(response.StatusCode==System.Net.HttpStatusCode.Unauthorized?"管理认证失败，请核对连接配置后重试":"游戏实例暂未就绪，请稍后重新连接");
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync(combined.Token));var root=doc.RootElement;
        instance=root.GetProperty("instance").GetString()!;ticket=root.GetProperty("ticket").GetString()!;
        if(instance.Length!=32||ticket.Length!=64)throw new IOException("管理会话回执无效");
    }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        bool write=request.Method!=HttpMethod.Get;
        if(write&&ReadOnly){Observed?.Invoke(request.Method.Method,request.RequestUri?.AbsolutePath??"",0,false);throw new HttpRequestException("本次只读验收不发送写入");}
        if(request.RequestUri is null||request.RequestUri.Scheme!=origin.Scheme||request.RequestUri.Authority!=origin.Authority)throw new HttpRequestException("管理请求目标与当前连接不一致");
        if(ticket.Length==0)throw new HttpRequestException("请先连接远端管理服务");
        if(write&&request.RequestUri.AbsolutePath=="/api/v3/grant"&&request.Content is not null)
        {
            var body=JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))?.AsObject()??throw new HttpRequestException("发放参数无效");
            var items=body.FirstOrDefault(p=>p.Key.Equals("items",StringComparison.OrdinalIgnoreCase)).Value as JsonArray;
            if(items is not null)foreach(var node in items)
            {
                if(node is not JsonObject item)continue;
                var amp=item.FirstOrDefault(p=>p.Key.Equals("amplify",StringComparison.OrdinalIgnoreCase)).Value;
                if(amp is not null&&amp.GetValue<int>()>0)
                {
                    int? basis=AmplifyBaseValue?.Invoke();if(basis is null or <1 or >65535)throw new HttpRequestException("发增幅装备前，请在窗口顶部填写异次元基础值1–65535。");
                    item["amplifyValue"]=basis.Value;
                }
            }
            request.Content.Dispose();request.Content=new StringContent(body.ToJsonString(),Encoding.UTF8,"application/json");
        }
        using var combined=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        request.Headers.Remove("X-GM-Bridge-Key");request.Headers.Add("X-GM-Bridge-Key",key);
        request.Headers.Add("X-GM-Session-Nonce",nonce);request.Headers.Add("X-GM-Session",ticket);request.Headers.ConnectionClose=true;
        HttpResponseMessage? response=null;
        try
        {
            response=await base.SendAsync(request,combined.Token);
            if(!response.Headers.TryGetValues("X-GM-Bridge-Instance",out var values)||values.Single()!=instance)throw new HttpRequestException("管理实例已经变化，请重新连接");
            // 在归属校验范围内收完整响应；半包/取消不会作为成功交给旧界面。
            await response.Content.LoadIntoBufferAsync(32*1024*1024,combined.Token);combined.Token.ThrowIfCancellationRequested();
            bool? success=null;if(response.Content.Headers.ContentType?.MediaType=="application/json")
            {try{using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync(combined.Token));if(doc.RootElement.ValueKind==JsonValueKind.Object&&doc.RootElement.TryGetProperty("success",out var s)&&s.ValueKind is JsonValueKind.True or JsonValueKind.False)success=s.GetBoolean();}catch(JsonException){}}
            Observed?.Invoke(request.Method.Method,request.RequestUri.AbsolutePath,(int)response.StatusCode,success);return response;
        }
        catch(Exception e)when(e is HttpRequestException or IOException or OperationCanceledException)
        {
            response?.Dispose();
            if(write&&Current)UncertainWrite?.Invoke();
            throw new HttpRequestException(write?"管理写入的结果尚未确认，未自动重试。请重新连接并刷新检查后再决定是否操作。":"管理连接中断，请重新连接后重试。",e);
        }
    }
    public void Cancel()=>lifetime.Cancel();
    protected override void Dispose(bool disposing){if(disposing&&Interlocked.Exchange(ref disposed,1)==0){lifetime.Cancel();lifetime.Dispose();}base.Dispose(disposing);}
}
