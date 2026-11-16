namespace Dfo95.Contracts;

/// <summary>
/// 诊断脱敏。默认任何输出（JSON/stdout/stderr/日志）都只能携带脱敏形式；
/// 原始账号/摘要只允许存在于调用方内存中的启动参数对象里。
/// </summary>
public static class DiagnosticMask95
{
    /// <summary>账号保留首字符与长度级信息，不输出可还原的完整账号。</summary>
    public static string Account(string? account)
    {
        if (string.IsNullOrEmpty(account)) return "<empty>";
        return account.Length <= 2 ? "**" : account[0] + "***";
    }

    /// <summary>摘要只输出长度占位，绝不输出任何十六进制位。</summary>
    public static string Digest(string? digest) =>
        string.IsNullOrEmpty(digest) ? "<empty>" : "<" + digest.Length + "hex>";
}
