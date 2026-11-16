using System.Text.Json;

namespace Dfo95.Contracts.Rpc;

/// <summary>
/// 串行 RPC 分派。一次只处理一行请求，不并发调度、不取消在途请求、不维护后台任务。
/// 任何失败都只影响当次请求，后续合法请求仍可处理（不置永久失败位）。
///
/// 安全契约：请求参数里的账号/摘要不得出现在响应、stdout 或 stderr。
/// 诊断只记录 method/id/ok/errorCode。
/// </summary>
public sealed class RpcSession
{
    public const int MaxRequestChars = 16384;

    private readonly TextWriter _diagnostics;

    public RpcSession(TextWriter? diagnostics = null)
    {
        _diagnostics = diagnostics ?? TextWriter.Null;
    }

    public bool Initialized { get; private set; }

    public int HandledCount { get; private set; }

    /// <summary>处理一行输入，永不抛出。返回 null 表示空行被忽略。</summary>
    public RpcResponse? Handle(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        // 非空行一律计一次处理，包括超长/坏格式请求，便于诊断“坏请求后是否还能继续”。
        HandledCount++;

        if (line.Length > MaxRequestChars)
        {
            return Trace(BadRequest("请求过大。"));
        }

        RpcRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(line, Dfo95Json.Default.RpcRequest);
        }
        catch (JsonException)
        {
            return Trace(BadRequest("请求格式无效。"));
        }

        if (request is null || string.IsNullOrEmpty(request.Method) || request.Id < 0)
        {
            return Trace(BadRequest("请求格式无效。"));
        }

        RpcResponse response;
        try
        {
            response = Dispatch(request);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            response = new RpcResponse(request.Id, false, "请求处理失败，可重试或修正参数后再试。", "internal_error", null);
        }

        // 诊断只允许出现受控常量方法名；未登记方法统一写固定标记，不回显请求里的原始字符串。
        var label = RpcMethodCatalog95.TryGet(request.Method, out var knownMethod)
            ? knownMethod.Method
            : RpcMethodCatalog95.UnknownMethodLabel;
        return Trace(response, label);
    }

    private RpcResponse Dispatch(RpcRequest request) => request.Method switch
    {
        "initialize" => Initialize(request),
        "capabilities" => Result(request.Id, RpcMethodCatalog95.Capabilities(), Dfo95Json.Default.RpcCapabilitiesResult),
        "validateProfile" => ValidateProfile(request),
        "validateArguments" => ValidateArguments(request),
        _ => UnknownMethod(request),
    };

    /// <summary>
    /// 未接入/未登记方法的统一拒绝。已登记方法可回显受控常量名；未登记方法只给固定标记，
    /// 避免把不可信输入（可能含换行、假摘要）反射到 stdout/stderr。
    /// 保留原请求 ID 与 method_not_supported，不写黑名单、不置永久失败位。
    /// </summary>
    private static RpcResponse UnknownMethod(RpcRequest request)
    {
        if (RpcMethodCatalog95.TryGet(request.Method, out var knownMethod))
        {
            return new RpcResponse(request.Id, false, $"该操作尚未接入：{knownMethod.Method}。", "method_not_supported", null);
        }

        return new RpcResponse(request.Id, false, "该操作尚未接入（未登记的方法）。", "method_not_supported", null);
    }

    private RpcResponse Initialize(RpcRequest request)
    {
        // 重复 initialize 幂等；不因重复调用产生副作用。
        Initialized = true;
        return Result(
            request.Id,
            new RpcInitializeResult(Product95.Tag, Product95.ProtocolVersion, RpcMethodCatalog95.Mode, Product95.VersionText, RuntimeConnected: false),
            Dfo95Json.Default.RpcInitializeResult);
    }

    private RpcResponse ValidateProfile(RpcRequest request)
    {
        if (request.Args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return new RpcResponse(request.Id, false, "缺少 profile 参数。", "bad_request", null);
        }

        Profile95? profile;
        try
        {
            profile = request.Args.Deserialize(Dfo95Json.Default.Profile95);
        }
        catch (JsonException)
        {
            return new RpcResponse(request.Id, false, "profile 字段格式无效。", "bad_request", null);
        }

        if (profile is null)
        {
            return new RpcResponse(request.Id, false, "profile 为空。", "bad_request", null);
        }

        var validation = Profile95Validator.Validate(profile);
        return Result(request.Id, validation, Dfo95Json.Default.ProfileValidation95);
    }

    private RpcResponse ValidateArguments(RpcRequest request)
    {
        if (request.Args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return new RpcResponse(request.Id, false, "缺少启动参数输入。", "bad_request", null);
        }

        RpcValidateArgumentsInput? input;
        try
        {
            input = request.Args.Deserialize(Dfo95Json.Default.RpcValidateArgumentsInput);
        }
        catch (JsonException)
        {
            return new RpcResponse(request.Id, false, "启动参数输入格式无效。", "bad_request", null);
        }

        if (input is null)
        {
            return new RpcResponse(request.Id, false, "缺少启动参数输入。", "bad_request", null);
        }

        // 只返回脱敏结果：原文摘要不进入任何响应字段。
        var ok = GameLaunchArguments95.TryCreate(
            input.Account,
            input.Digest,
            input.GameHost,
            input.ChannelPort,
            out var arguments,
            out var error);

        var payload = new RpcArgumentsResult(ok, error, GameLaunchArguments95.SegmentCount, arguments?.MaskedPayload);
        return Result(request.Id, payload, Dfo95Json.Default.RpcArgumentsResult);
    }

    private static RpcResponse Result<T>(int id, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        new(id, true, null, null, JsonSerializer.SerializeToElement(value, info));

    private static RpcResponse BadRequest(string message) =>
        new(0, false, message, "bad_request", null);

    private RpcResponse Trace(RpcResponse response, string? method = null)
    {
        // 只有方法名、ID 与错误码；绝不写请求参数或摘要。
        _diagnostics.WriteLine(
            $"rpc method={method ?? "-"} id={response.Id} ok={response.Ok} code={response.ErrorCode ?? "-"}");
        return response;
    }
}
