using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Dfo95.Contracts;

/// <summary>
/// 95 原生命令行启动参数（最小 5 段）：<c>99?IPv4?port?account?32hexDigest</c>。
///
/// 依据：
/// - 95 <c>Docs/协议/原生登录.md</c>：启动对象按 <c>?</c> 分隔并丢弃空段；第 4、5 段分别进入账号与凭据；
///   账号超过 30 个 UTF-16 单元被替换；客户端原样提交凭据、不做 MD5。
/// - 本机 95 启动器取证：成品生成 <c>99?IPv4?端口?账号?32hex</c> 并作为单个带引号参数传入。
///
/// 明确不复制 90：<c>de509f65</c> 票据、16 段模板、其余常量段。该类只做构造与形状校验，
/// 不持有进程、不创建会话、不产生“启动成功”回执。
/// </summary>
public sealed class GameLaunchArguments95
{
    /// <summary>原生可识别的第一段（模式）。</summary>
    public const string NativePrefix = "99";

    /// <summary>本 A0 只实现并接受的最小段数；原生侧会自行补齐到 16 项。</summary>
    public const int SegmentCount = 5;

    private GameLaunchArguments95(string payload, string maskedPayload)
    {
        Payload = payload;
        MaskedPayload = maskedPayload;
        QuotedArgument = "\"" + payload + "\"";
    }

    /// <summary>完整原始参数正文（含账号与摘要），只允许在进程内存与真实启动句柄之间流转。</summary>
    public string Payload { get; }

    /// <summary>作为单个整体参数传入 CommandLine/ProcessStartInfo 时使用的带引号形式。</summary>
    public string QuotedArgument { get; }

    /// <summary>默认对外形式：账号与摘要均已脱敏。</summary>
    public string MaskedPayload { get; }

    /// <summary>构造最小 5 段参数。失败返回 false 并给出不含凭据原文的原因。</summary>
    public static bool TryCreate(
        string? account,
        string? digest,
        string? gameHost,
        int channelPort,
        out GameLaunchArguments95? value,
        out string? error)
    {
        value = null;

        if (!AccountRules95.TryCheckAccount(account, out error)) return false;
        if (!AccountRules95.TryCheckDigest(digest, out error)) return false;
        if (!TryCheckIpv4Literal(gameHost, out error)) return false;
        if (channelPort is < 1 or > 65535)
        {
            error = $"频道端口必须在 1..65535 之间（实际 {channelPort}）。";
            return false;
        }

        var payload = string.Join('?', NativePrefix, gameHost, channelPort.ToString(CultureInfo.InvariantCulture), account, digest);
        var masked = string.Join('?', NativePrefix, gameHost, channelPort.ToString(CultureInfo.InvariantCulture),
            DiagnosticMask95.Account(account), DiagnosticMask95.Digest(digest));
        value = new GameLaunchArguments95(payload, masked);
        error = null;
        return true;
    }

    /// <summary>
    /// 校验一个已经构造好的整体参数（可带外层引号）。用于回归“5 段与 90 16 段模板区分”，
    /// 不接受把未知段位静默丢弃。
    /// </summary>
    public static bool TryValidate(string? argument, out GameLaunchArguments95? value, out string? error)
    {
        value = null;
        var raw = argument?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            error = "启动参数为空。";
            return false;
        }

        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') raw = raw[1..^1];
        if (raw.Contains('"'))
        {
            error = "启动参数包含不允许的内嵌引号。";
            return false;
        }

        var segments = raw.Split('?');
        if (segments.Length != SegmentCount)
        {
            error = $"启动参数必须为 {SegmentCount} 段（实际 {segments.Length} 段）；不接受 90 的 16 段模板或额外段位。";
            return false;
        }

        if (!string.Equals(segments[0], NativePrefix, StringComparison.Ordinal))
        {
            error = $"启动参数首段必须为 {NativePrefix}（实际长度 {segments[0].Length}，不回显内容）。";
            return false;
        }

        if (!int.TryParse(segments[2], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            error = "启动参数第 3 段不是十进制端口。";
            return false;
        }

        return TryCreate(segments[3], segments[4], segments[1], port, out value, out error);
    }

    /// <summary>按 <c>?</c> 拆分原始正文，供诊断与测试核对段结构（不脱敏，调用方不得输出）。</summary>
    public static string[] SplitPayload(string? payload) =>
        string.IsNullOrEmpty(payload) ? [] : payload.Split('?');

    /// <summary>
    /// 只接受规范点分十进制 IPv4 字面值：拒绝主机名、IPv6、省略段（1.2.3）、前导零和空白。
    /// 95 原生入口证据为 IPv4 字面值，重建层不猜测域名解析。
    /// </summary>
    public static bool TryCheckIpv4Literal(string? host, out string? error)
    {
        if (string.IsNullOrEmpty(host))
        {
            error = "游戏入口地址为空。";
            return false;
        }

        foreach (var c in host)
        {
            if (char.IsAsciiDigit(c) || c == '.') continue;
            error = "游戏入口只接受 IPv4 字面值（不允许主机名、IPv6 或空白字符）。";
            return false;
        }

        var parts = host.Split('.');
        if (parts.Length != 4)
        {
            error = "游戏入口必须是 4 段点分 IPv4 地址。";
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length is < 1 or > 3)
            {
                error = "IPv4 每段必须是 1..3 位十进制数字。";
                return false;
            }

            if (part.Length > 1 && part[0] == '0')
            {
                error = "IPv4 每段不允许前导零。";
                return false;
            }

            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var octet) || octet > 255)
            {
                error = "IPv4 每段数值必须在 0..255 之间。";
                return false;
            }
        }

        if (!IPAddress.TryParse(host, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            error = "游戏入口不是合法 IPv4 地址。";
            return false;
        }

        if (!string.Equals(parsed.ToString(), host, StringComparison.Ordinal))
        {
            error = "游戏入口不是规范 IPv4 文本形式。";
            return false;
        }

        error = null;
        return true;
    }
}
