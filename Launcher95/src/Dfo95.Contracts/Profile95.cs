namespace Dfo95.Contracts;

/// <summary>
/// 95 公开 profile（玩家可见配置）。字段刻意分开三类地址，禁止互相顶替：
/// 游戏原生入口（IPv4 + 频道端口）、客户端几何 HTTP、可选公开账号 API、可选更新源。
///
/// 当前 A0 未实现受管身份/更新清单，也不设置“整份 PVF 哈希”这类运行强门槛；
/// 后续 EXE/DLL 身份与签名清单按 Codex 合同接入（本记录不是对未来文件身份合同的禁止）。
/// 本文件不含账号、摘要、数据库连接或管理接口地址。
/// </summary>
public sealed record Profile95(
    string Product,
    string GameHost,
    int ChannelPort,
    string ClientGeometryUri,
    string? PublicAccountApiUri,
    string? UpdateSourceUri,
    string ClientDirectory)
{
    /// <summary>开发样例：仅 localhost + 占位目录，不含真实凭据、私有 profile 或真实安装路径。</summary>
    public static Profile95 DevelopmentFixture() => new(
        Product95.Tag,
        "127.0.0.1",
        23100,
        "http://127.0.0.1:8080/client/displaycompat-world",
        null,
        null,
        @"C:\Dfo95Fixture\client");
}

/// <summary>profile 校验结果；<see cref="Summary"/> 只含可公开回显的字段（不含查询串）。</summary>
public sealed record ProfileValidation95(bool Ok, string[] Errors, ProfileSummary95? Summary);

/// <summary>
/// profile 的可回显摘要：只列主机/端口/产品，便于诊断端点是否被串用。
/// <see cref="IsLoopbackFixture"/> 只是描述性标记：必须同时覆盖游戏 IPv4 与全部已配置 HTTP 端点；
/// 它不授权任何旁路，也不作为权限判断依据。
/// </summary>
public sealed record ProfileSummary95(
    string Product,
    string GameHost,
    int ChannelPort,
    string ClientGeometryHost,
    int ClientGeometryPort,
    string? PublicAccountApiHost,
    string? UpdateSourceHost,
    string ClientDirectory,
    bool IsLoopbackFixture);

public static class Profile95Validator
{
    /// <summary>纯字段校验。任何失败都只是本次拒绝，修正后可再次校验，不置永久失败位。</summary>
    public static ProfileValidation95 Validate(Profile95? profile)
    {
        var errors = new List<string>();
        if (profile is null)
        {
            return new ProfileValidation95(false, ["profile 为空。"], null);
        }

        if (!string.Equals(profile.Product, Product95.Tag, StringComparison.Ordinal))
        {
            errors.Add($"产品标识必须为 {Product95.Tag}，不得复用 90 profile。");
        }

        if (!GameLaunchArguments95.TryCheckIpv4Literal(profile.GameHost, out var hostError))
        {
            errors.Add("gameHost：" + hostError);
        }

        if (profile.ChannelPort is < 1 or > 65535)
        {
            errors.Add($"channelPort 必须在 1..65535 之间（实际 {profile.ChannelPort}）。");
        }

        // 几何签名 endpoint 按已核 95 原生消费处理：http/https 都合法（远程 HTTP 是现网形态），
        // 但必须是 base URI——不接受 userinfo、查询串或片段。
        var geometry = CheckGeometryUri(profile.ClientGeometryUri, errors);

        // 可选账号/更新端点当前采用“远程必须 https”的产品暂定规则，不代表 95 已有同形状账号 HTTP 合同，
        // 也不构成路径白名单；95 账号路由取证后再由 Codex 合同替换。
        var accountApi = CheckOptionalServiceUri(profile.PublicAccountApiUri, "publicAccountApiUri", errors);
        var update = CheckOptionalServiceUri(profile.UpdateSourceUri, "updateSourceUri", errors);

        if (string.IsNullOrWhiteSpace(profile.ClientDirectory))
        {
            errors.Add("clientDirectory 不能为空。");
        }
        else if (!Path.IsPathFullyQualified(profile.ClientDirectory))
        {
            errors.Add("clientDirectory 必须是绝对路径。");
        }
        else if (profile.ClientDirectory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Any(segment => segment == ".."))
        {
            errors.Add("clientDirectory 不允许包含 .. 段。");
        }

        if (errors.Count > 0) return new ProfileValidation95(false, [.. errors], null);

        // 无错误时几何 URI 必然已解析成功（为空时上面已记录错误并提前返回）。
        var geometryUri = geometry!;

        // 标记必须覆盖全部端点：游戏 IPv4 + 每个已配置的 HTTP URI；任何一项是公网地址即不为 true。
        var isLoopback = IsLoopbackIpv4(profile.GameHost) &&
                         geometryUri.IsLoopback &&
                         (accountApi is null || accountApi.IsLoopback) &&
                         (update is null || update.IsLoopback);

        return new ProfileValidation95(true, [], new ProfileSummary95(
            profile.Product,
            profile.GameHost,
            profile.ChannelPort,
            geometryUri.Host,
            geometryUri.Port,
            accountApi?.Host,
            update?.Host,
            profile.ClientDirectory,
            isLoopback));
    }

    private static Uri? CheckGeometryUri(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add("clientGeometryUri 不能为空。");
            return null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            errors.Add("clientGeometryUri 必须是绝对 URI。");
            return null;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            errors.Add("clientGeometryUri 只允许 http/https。");
            return null;
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            errors.Add("clientGeometryUri 缺少主机名。");
            return null;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errors.Add("clientGeometryUri 不允许包含用户名/密码。");
            return null;
        }

        if (uri.Query.Length > 0)
        {
            errors.Add("clientGeometryUri 是 base URI，不允许包含查询串。");
            return null;
        }

        if (uri.Fragment.Length > 0)
        {
            errors.Add("clientGeometryUri 是 base URI，不允许包含片段。");
            return null;
        }

        return uri;
    }

    private static Uri? CheckOptionalServiceUri(string? value, string field, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            errors.Add($"{field} 必须是绝对 URI。");
            return null;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            // 拒绝 mysql/tcp/sqlite 等连接串混入公开 profile。
            errors.Add($"{field} 只允许 http/https，不接受 {uri.Scheme} 等连接串。");
            return null;
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            errors.Add($"{field} 缺少主机名。");
            return null;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errors.Add($"{field} 不允许包含用户名/密码。");
            return null;
        }

        if (uri.Scheme == "http" && !uri.IsLoopback)
        {
            errors.Add($"{field} 当前产品规则要求远程地址使用 https（暂定策略，非 95 已核协议约束）。");
            return null;
        }

        return uri;
    }

    private static bool IsLoopbackIpv4(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        return System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address);
    }
}
