namespace Dfo95.Contracts;

/// <summary>
/// 95 产品身份常量。全部 95 独立工程以此区分于 90（DNF90/PurpleMagic）产物，
/// 避免 profile、状态目录或 RPC 回执被 90 值误填。
/// </summary>
public static class Product95
{
    public const string Tag = "DNF95";
    public const string DisplayName = "DNF95 Launcher";
    public const string VersionText = "0.1.0-a0";

    /// <summary>RPC 协议版本。仅本工程内部使用，不代表 95 客户端或服务端协议。</summary>
    public const int ProtocolVersion = 1;

    /// <summary>
    /// 独立状态目录名（本单不创建任何目录，仅登记名字供后续合同使用）。
    /// 与 90 的 DNF90Launcher 区分。
    /// </summary>
    public const string StateDirectoryName = "DNF95Launcher";
}
