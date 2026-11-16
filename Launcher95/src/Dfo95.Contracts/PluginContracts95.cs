namespace Dfo95.Contracts;

/// <summary>
/// 插件元数据合同（仅 DTO + 校验）。本 A0 不加载任何插件，不调用 Host API，不实现失败回收。
///
/// 关键约束：
/// - <see cref="StageStartupPlugins"/> 与 <see cref="StagePlugins"/> 必须分别表达。
///   依据 R95-08：95JP 启动回调内 StartupPlugins 与后续建线程的 Plugins 是两个阶段，
///   不能合成统一的“延迟注入”。
/// - 未知 ABI 只能标记为未探测（Probed=false 且版本/size 为 0），不得填猜测的版本号、
///   指针或地址。
/// </summary>
public static class PluginStage95
{
    public const string StartupPlugins = "startupPlugins";
    public const string Plugins = "plugins";
}

public static class PluginArchitecture95
{
    public const string X86 = "x86";
    public const string X64 = "x64";
}

public static class PluginRequirement95
{
    public const string Required = "required";
    public const string Optional = "optional";
}

public static class PluginDiagnosticState95
{
    public const string NotConfigured = "notConfigured";
    public const string Configured = "configured";
    public const string FileMissing = "fileMissing";
    public const string Disabled = "disabled";
    public const string Unknown = "unknown";
}

/// <summary>插件 API 合同。Probed=false 表示“尚未核出 ABI”，此时版本/size 必须为 0。</summary>
public sealed record PluginAbi95(int ApiVersion, int ApiSize, bool Probed)
{
    public static PluginAbi95 Unknown { get; } = new(0, 0, false);
}

public sealed record PluginConfigField95(string Name, string Kind, bool Required, string? DefaultValue);

/// <summary>插件配置 schema 形状；实际配置读写与文件路径责任不在本单。</summary>
public sealed record PluginConfigSchema95(string Name, int Version, PluginConfigField95[] Fields);

public sealed record PluginDescriptor95(
    string Id,
    string FileName,
    string Architecture,
    string Stage,
    string Requirement,
    string[] DependsOn,
    PluginAbi95? Abi,
    PluginConfigSchema95? ConfigSchema,
    string DiagnosticState);

public sealed record PluginCatalog95(PluginDescriptor95[] Plugins);

public sealed record PluginCatalogValidation95(bool Ok, string[] Errors, int StartupPluginsCount, int PluginsCount);

public static class PluginCatalogValidator
{
    private const int MaxApiSize = 64 * 1024;

    /// <summary>只做元数据一致性检查：不探测文件、不加载、不检查目标进程。</summary>
    public static PluginCatalogValidation95 Validate(PluginCatalog95? catalog)
    {
        var errors = new List<string>();
        var plugins = catalog?.Plugins ?? [];
        if (plugins.Length == 0)
        {
            return new PluginCatalogValidation95(false, ["插件目录为空。"], 0, 0);
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in plugins)
        {
            var label = string.IsNullOrEmpty(plugin.Id) ? "<no-id>" : plugin.Id;

            if (!IsValidId(plugin.Id))
            {
                errors.Add($"{label}：插件 ID 必须为 1..32 位小写字母/数字/连字符（首字符非连字符）。");
            }
            else if (!ids.Add(plugin.Id))
            {
                errors.Add($"{label}：插件 ID 重复。");
            }

            if (!IsSafeFileName(plugin.FileName))
            {
                errors.Add($"{label}：fileName 必须是相对路径、以 .dll 结尾，且不含 .. 或根路径。");
            }
            else if (!files.Add(plugin.FileName))
            {
                errors.Add($"{label}：fileName 与其他插件重复。");
            }

            if (plugin.Architecture is not (PluginArchitecture95.X86 or PluginArchitecture95.X64))
            {
                errors.Add($"{label}：architecture 只能是 x86 或 x64。");
            }

            if (plugin.Stage is not (PluginStage95.StartupPlugins or PluginStage95.Plugins))
            {
                errors.Add($"{label}：stage 必须显式为 startupPlugins 或 plugins。");
            }

            if (plugin.Requirement is not (PluginRequirement95.Required or PluginRequirement95.Optional))
            {
                errors.Add($"{label}：requirement 只能是 required 或 optional。");
            }

            if (plugin.DiagnosticState is not (PluginDiagnosticState95.NotConfigured
                or PluginDiagnosticState95.Configured
                or PluginDiagnosticState95.FileMissing
                or PluginDiagnosticState95.Disabled
                or PluginDiagnosticState95.Unknown))
            {
                errors.Add($"{label}：diagnosticState 取值不在已登记集合内。");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dependency in plugin.DependsOn ?? [])
            {
                if (!seen.Add(dependency))
                {
                    errors.Add($"{label}：依赖 {dependency} 重复声明。");
                }

                if (string.Equals(dependency, plugin.Id, StringComparison.Ordinal))
                {
                    errors.Add($"{label}：不允许依赖自身。");
                }
            }

            var abi = plugin.Abi ?? PluginAbi95.Unknown;
            if (!abi.Probed)
            {
                if (abi.ApiVersion != 0 || abi.ApiSize != 0)
                {
                    errors.Add($"{label}：ABI 未探测时 apiVersion/apiSize 必须为 0，不得填猜测值。");
                }
            }
            else
            {
                if (abi.ApiVersion < 1)
                {
                    errors.Add($"{label}：已探测 ABI 的 apiVersion 必须 >= 1。");
                }

                if (abi.ApiSize is < 1 or > MaxApiSize)
                {
                    errors.Add($"{label}：已探测 ABI 的 apiSize 必须在 1..{MaxApiSize} 之间。");
                }
            }

            if (plugin.ConfigSchema is { } schema)
            {
                ValidateSchema(label, schema, errors);
            }
        }

        foreach (var plugin in plugins)
        {
            foreach (var dependency in plugin.DependsOn ?? [])
            {
                if (!ids.Contains(dependency))
                {
                    errors.Add($"{plugin.Id}：依赖 {dependency} 不在本插件目录内。");
                }
            }
        }

        var startup = plugins.Count(p => p.Stage == PluginStage95.StartupPlugins);
        var normal = plugins.Count(p => p.Stage == PluginStage95.Plugins);
        return new PluginCatalogValidation95(errors.Count == 0, [.. errors], startup, normal);
    }

    private static void ValidateSchema(string label, PluginConfigSchema95 schema, List<string> errors)
    {
        if (!IsValidId(schema.Name))
        {
            errors.Add($"{label}：配置 schema 名称必须为 1..32 位小写字母/数字/连字符。");
        }

        if (schema.Version < 1)
        {
            errors.Add($"{label}：配置 schema 版本必须 >= 1。");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in schema.Fields ?? [])
        {
            if (!IsValidId(field.Name))
            {
                errors.Add($"{label}：配置字段名 {field.Name} 不合法。");
                continue;
            }

            if (!names.Add(field.Name))
            {
                errors.Add($"{label}：配置字段 {field.Name} 重复。");
            }

            if (field.Kind is not ("string" or "int" or "bool" or "path" or "enum"))
            {
                errors.Add($"{label}：配置字段 {field.Name} 的类型 {field.Kind} 不在已登记集合内。");
            }
        }
    }

    private static bool IsValidId(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.Length <= 32 &&
        value[0] != '-' &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static bool IsSafeFileName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!value.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Contains(':')) return false;
        var segments = value.Split(['\\', '/'], StringSplitOptions.None);
        if (segments.Length == 0) return false;
        return segments.All(segment => segment.Length > 0 && segment != "." && segment != "..");
    }
}
