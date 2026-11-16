using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dfo95.Contracts.Rpc;

/// <summary>逐行 NDJSON 请求。形状参考 90 Host/Engine 的分层，但只保留本单所需的纯校验方法。</summary>
public sealed record RpcRequest(int Id, string Method, JsonElement Args);

/// <summary>响应必须回带原请求 ID。失败仍返回本行，下一请求继续处理。</summary>
public sealed record RpcResponse(int Id, bool Ok, string? Error, string? ErrorCode, JsonElement? Result);

/// <summary>事件形状保留给后续合同；本单不产出任何 event，避免把未实现阶段包装成进展。</summary>
public sealed record RpcEvent(string Type, JsonElement? Data);

public sealed record RpcMethodInfo(string Method, bool Supported, string Detail);

public sealed record RpcCapabilitiesResult(
    string Product,
    int ProtocolVersion,
    string Mode,
    RpcMethodInfo[] Methods,
    string[] Unimplemented);

public sealed record RpcInitializeResult(
    string Product,
    int ProtocolVersion,
    string Mode,
    string Version,
    bool RuntimeConnected);

public sealed record RpcValidationResult(bool Ok, string[] Errors);

public sealed record RpcArgumentsResult(
    bool Ok,
    string? Error,
    int SegmentCount,
    string? MaskedPayload);

public sealed record RpcValidateArgumentsInput(
    string? Account,
    string? Digest,
    string? GameHost,
    int ChannelPort);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(RpcRequest))]
[JsonSerializable(typeof(RpcResponse))]
[JsonSerializable(typeof(RpcEvent))]
[JsonSerializable(typeof(RpcMethodInfo))]
[JsonSerializable(typeof(RpcMethodInfo[]))]
[JsonSerializable(typeof(RpcCapabilitiesResult))]
[JsonSerializable(typeof(RpcInitializeResult))]
[JsonSerializable(typeof(RpcValidationResult))]
[JsonSerializable(typeof(RpcArgumentsResult))]
[JsonSerializable(typeof(RpcValidateArgumentsInput))]
[JsonSerializable(typeof(Profile95))]
[JsonSerializable(typeof(ProfileValidation95))]
[JsonSerializable(typeof(ProfileSummary95))]
[JsonSerializable(typeof(PluginCatalog95))]
[JsonSerializable(typeof(PluginCatalogValidation95))]
[JsonSerializable(typeof(PluginDescriptor95))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class Dfo95Json : JsonSerializerContext;
