namespace Dfo95.Contracts;

/// <summary>
/// 95 账号与凭据摘要的纯格式规则。
/// 依据：source/servers5a9-full@5632eb72 <c>Server/DfoServer/Game/Auth/LoginCredentials.cs</c>
/// （IsAccount 1..30 ASCII 字母/数字/下划线/连字符；IsDigest 恰好 32 位十六进制）。
/// 此处只做格式判断，不生成摘要、不校验真实凭据正确性。
/// </summary>
public static class AccountRules95
{
    public const int MinAccountLength = 1;
    public const int MaxAccountLength = 30;
    public const int DigestLength = 32;

    /// <summary>原生侧账号超过 30 个 UTF-16 单元会被替换为 invalid_id，故上限 30。</summary>
    public static bool IsAccount(string? account) =>
        account is not null &&
        account.Length is >= MinAccountLength and <= MaxAccountLength &&
        account.All(IsAccountChar);

    public static bool IsDigest(string? digest) =>
        digest is not null && digest.Length == DigestLength && digest.All(IsHexChar);

    public static bool IsAccountChar(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-';

    public static bool IsHexChar(char c) =>
        c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    /// <summary>账号检查，失败时返回不含原值的诊断原因（不回显账号内容）。</summary>
    public static bool TryCheckAccount(string? account, out string? error)
    {
        if (account is null)
        {
            error = "账号为空。";
            return false;
        }

        if (account.Length is < MinAccountLength or > MaxAccountLength)
        {
            error = $"账号长度必须在 {MinAccountLength}..{MaxAccountLength} 之间（实际 {account.Length}）。";
            return false;
        }

        foreach (var c in account)
        {
            if (IsAccountChar(c)) continue;
            error = "账号只能包含 ASCII 字母、数字、下划线和连字符。";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>摘要检查，失败时只报长度/字符类别，不回显摘要内容。</summary>
    public static bool TryCheckDigest(string? digest, out string? error)
    {
        if (digest is null)
        {
            error = "凭据摘要为空。";
            return false;
        }

        if (digest.Length != DigestLength)
        {
            error = $"凭据摘要必须为 {DigestLength} 位，实际 {digest.Length} 位。";
            return false;
        }

        foreach (var c in digest)
        {
            if (IsHexChar(c)) continue;
            error = "凭据摘要只能包含十六进制字符 0-9a-fA-F。";
            return false;
        }

        error = null;
        return true;
    }
}
