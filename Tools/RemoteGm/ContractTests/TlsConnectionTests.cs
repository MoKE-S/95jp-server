// 定级：一级（真实TLS、口令与实例归属）；不连接远端玩家库。
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dfo95.RemoteGm;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

internal static class TlsConnectionTests
{
    public static async Task<int> RunAsync()
    {
        int checks=0,writes=0;string identity="tls-fixture-one";
        void Check(bool ok){checks++;if(!ok)throw new Exception("TLS contract assertion "+checks);}
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=GM95 fixture",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder();names.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(names.Build());
        using var created=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddDays(1));
        // Schannel服务端凭据从PKCS12按普通用户密钥加载，与实际证书文件路径一致；不绕过客户端证书校验。
        using var certificate=X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12,"fixture-pfx"),"fixture-pfx",X509KeyStorageFlags.Exportable);
        string pin=Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var builder=WebApplication.CreateSlimBuilder();builder.Logging.ClearProviders();builder.Logging.AddSimpleConsole();builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options=>options.Listen(IPAddress.Loopback,0,listener=>listener.UseHttps(certificate)));
        await using var app=builder.Build();app.Use(new SessionGate("tls-fixture-secret-with-32-characters",()=>identity).Invoke);
        app.MapGet("/api/v3/read",()=>Results.Json(new{success=true}));
        app.MapPost("/api/v3/write",()=>{writes++;return Results.Json(new{success=true});});
        await app.StartAsync();
        try
        {
            var origin=new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            foreach(var (secret,fingerprint) in new[]{("wrong-secret",pin),("tls-fixture-secret-with-32-characters",new string('0',64))})
            {
                using var wrong=new BridgeHandler(origin,secret,certificateSha256:fingerprint);
                bool rejected=false;try{await wrong.ConnectAsync(default);}catch(HttpRequestException){rejected=true;}
                Check(rejected&&writes==0);
            }
            using var handler=new BridgeHandler(origin,"tls-fixture-secret-with-32-characters",certificateSha256:pin);
            await handler.ConnectAsync(default);using var http=new HttpClient(handler){BaseAddress=origin};
            Check((await http.GetAsync("/api/v3/read")).IsSuccessStatusCode);
            Check((await http.PostAsJsonAsync("/api/v3/write",new{})).IsSuccessStatusCode&&writes==1);
            identity="tls-fixture-two";
            Check((await http.GetAsync("/api/v3/read")).StatusCode==HttpStatusCode.Conflict&&writes==1);
            await handler.ConnectAsync(default);Check((await http.GetAsync("/api/v3/read")).IsSuccessStatusCode);
            handler.Cancel();bool cancelled=false;
            try{await http.PostAsJsonAsync("/api/v3/write",new{});}catch(HttpRequestException){cancelled=true;}
            Check(cancelled&&writes==1);
            bool plaintext=false;
            try{using var invalid=new BridgeHandler(new Uri("http://203.0.113.20:23105/"),"fixture");}
            catch(ArgumentException){plaintext=true;}
            Check(plaintext);
            bool missingPin=false;try{using var invalid=new BridgeHandler(origin,"fixture");}catch(ArgumentException){missingPin=true;}
            Check(missingPin);
        }
        finally{await app.StopAsync();}
        return checks;
    }
}
