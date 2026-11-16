// Level 1: explicit prepared target and typed launch input. Credentials are never configuration.
using System.Text.Json;
using Dfo95.Contracts;
using Dfo95.Runtime.Core;

namespace Dfo95.Launcher.Engine;
public sealed record LauncherProfile(string ClientDirectory, string GameHost, int DirectoryPort, int NativePort, int WebPort, string GeometryUri,
    string[]? EnabledPlugins = null)
{
    public string? Validate()
    {
        var check = Profile95Validator.Validate(new("DNF95", GameHost, DirectoryPort, GeometryUri, null, null, ClientDirectory));
        if (!check.Ok) return string.Join("；", check.Errors);
        return NativePort is < 1 or > 65535 || WebPort is < 1 or > 65535 ? "Native或网页端口无效。" : PluginSelection95.Validate(EnabledPlugins);
    }
}
public sealed record WorkspacePolicy(string ClientRoot, string WorkspaceId, Dictionary<string,string> BinarySha256, string[] DisplayNpks,
    bool ColocatedClient = false)
{
    // 仅显式整合包模式在Host边界展开“.”；不放宽下层的绝对路径与目录身份校验。
    public WorkspacePolicy ResolveForHost(string policyPath, string hostDirectory)
    {
        if (!ColocatedClient) return this;
        string root = Path95.Canonical(hostDirectory);
        if (ClientRoot != "." || !Path95.Same(Path.GetDirectoryName(Path.GetFullPath(policyPath))!, root))
            throw new LauncherFailure("workspace_required", "请将登录器、策略与客户端放在同一目录。");
        return this with { ClientRoot = root };
    }
}
public sealed record PreparationReport(bool Ready, string Message, string? ProfileIdentity = null);
public sealed record RegistrationReport(bool Created, string Code, string Message);
public sealed record PasswordChangeReport(bool Changed, string Message);
public sealed record ServiceReport(bool Ready, bool DirectoryReachable, bool NativeReachable, bool GeometryReady, string Message, string? Version = null);
public sealed record LauncherState(string Phase, bool HasOwnedSession, string Message);
public sealed class LauncherFailure(string code, string message) : Exception(message) { public string Code { get; } = code; }
public static class Json95
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("配置为空。");
}
