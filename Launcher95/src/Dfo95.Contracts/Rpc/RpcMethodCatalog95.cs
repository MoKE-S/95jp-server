namespace Dfo95.Contracts.Rpc;

/// <summary>
/// 方法目录：明确区分“已实现（纯离线合同）”与“尚未接入（可恢复错误）”。
/// 未接通的能力不得返回假成功，也不得包装成玩家可运行登录器。
/// 目录中的方法名是本工程受控常量，可以安全地出现在响应与诊断里；
/// 请求里的任意 method 字符串属于不可信输入，只允许用固定标记回显。
/// </summary>
public static class RpcMethodCatalog95
{
    public const string Mode = "offline-contract-only";

    /// <summary>未登记方法在诊断与响应中使用的固定标记（不反射原始输入）。</summary>
    public const string UnknownMethodLabel = "unknown";

    public static RpcMethodInfo[] Methods =>
    [
        new("initialize", true, "仅建立串行 RPC 会话状态；不启动游戏、不创建进程。"),
        new("capabilities", true, "返回已实现与未接入方法清单。"),
        new("validateProfile", true, "纯 profile 字段校验（产品/端点/IPv4/端口/目录），不读取磁盘、不联网。"),
        new("validateArguments", true, "纯 95 启动参数构造与形状校验；只返回脱敏结果。"),
        new("login", false, "未接入：95 公开账号接口合同未定，不套用 90 HTTP 登录或票据。"),
        new("launch", false, "未接入：进程创建、会话环境、认领与恢复均未实现。"),
        new("update", false, "未接入：95 更新源与签名清单合同未定。"),
        new("register", false, "未接入：95 无已验证的注册接口。"),
    ];

    public static RpcCapabilitiesResult Capabilities() => new(
        Product95.Tag,
        Product95.ProtocolVersion,
        Mode,
        Methods,
        [.. Methods.Where(m => !m.Supported).Select(m => m.Method)]);

    /// <summary>按精确名称查受控方法项；未登记返回 false（调用方必须改用固定标记）。</summary>
    public static bool TryGet(string? method, out RpcMethodInfo info)
    {
        foreach (var candidate in Methods)
        {
            if (string.Equals(candidate.Method, method, StringComparison.Ordinal))
            {
                info = candidate;
                return true;
            }
        }

        info = null!;
        return false;
    }
}
