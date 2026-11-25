// 定级：一级（发奖请求身份与持久回执）。请求冲突只拒绝本次，不锁住后续合法请求。
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DfoServer.Game.Mailbox;

internal sealed record MailRewardRequest(string Source, string RequestId, string Account, string Name, int CharacterId,
    string Kind, int ItemId = 0, int Count = 1, int Upgrade = 0, int Refine = 0, string? Amp = null,
    bool Unseal = false, int? Ability = null, bool ClearPeriod = false, int? Expire = null, int? Quality = null,
    long Gold = 0, string? Text = null, int SetIndex = 0, int[]? Members = null)
{
    internal MailRewardRequest Normalize()
    {
        if (Source is not ("gm" or "cdk") || !Guid.TryParseExact(RequestId, "N", out var id) || id == Guid.Empty ||
            CharacterId is < 1 or > ushort.MaxValue || string.IsNullOrWhiteSpace(Account) || string.IsNullOrWhiteSpace(Name) ||
            Account.Length > 32 || Name.Length > 32 || Account.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            Name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || Kind is not ("item" or "gold" or "set"))
            throw new ArgumentException("发奖来源、请求号或角色身份无效");
        if (Members is { Length: > 20 } || Members is not null && (Members.Any(i => i <= 0) || Members.Distinct().Count() != Members.Length))
            throw new ArgumentException("套装成员无效或重复");
        if (Kind == "gold" && (Gold is < 1 or > 2_000_000_000 || ItemId != 0 || SetIndex != 0 || Members is not null ||
                Count != 1 || Upgrade != 0 || Refine != 0 || Amp is not null || Unseal || Ability is not null || ClearPeriod || Expire is not null || Quality is not null) ||
            Kind != "gold" && (Gold != 0 || Text is not null) ||
            Kind == "item" && (ItemId <= 0 || SetIndex != 0 || Members is not null || Count is < 1 or > 99999) ||
            Kind == "set" && (SetIndex <= 0 || Members is not { Length: >= 2 } || ItemId != 0 || Count != 1 || Amp is not null ||
                Unseal || Ability is not null || ClearPeriod || Expire is not null || Quality is not null) ||
            Upgrade is < 0 or > 31 || Refine is < 0 or > 99 || Ability is < 0 or > 65535 ||
            Quality is < 1 or > 100 || Expire is < 1 || ClearPeriod && Expire is not null)
            throw new ArgumentException("发奖参数无效或含无关字段");
        string? text = Kind == "gold" ? (string.IsNullOrWhiteSpace(Text) ? "开发GM发放金币" : Text.Trim()) : null;
        if (text is { Length: > 60 } || text?.Any(char.IsControl) == true) throw new ArgumentException("邮件文字无效");
        return this with { RequestId = id.ToString("N"), Amp = Amp == "amp:0:0" ? null : Amp,
            Members = Members?.Order().ToArray(), Text = text };
    }
    internal string Digest => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this))));
    internal string DeliveryKey(int part) => "reward:" + Source + ":" + RequestId + ":" + part.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
internal sealed record MailRewardReceipt(string Source, string RequestId, string Account, string Name, int CharacterId,
    string Digest, ImmutableArray<uint> MailIds, long CommittedAt, bool Replayed = false)
{
    public string State => "committed";
    public string Target => "mail";
}
internal sealed class MailRewardConflict(string message) : InvalidOperationException(message);
internal interface IMailRewardStore
{
    MailRewardReceipt? ReadMailReward(string source, string requestId);
    MailRewardReceipt CommitMailReward(MailRewardRequest request, ImmutableArray<MailboxDelivery> plan);
}
internal sealed class MailRewardService(IMailRewardStore store, MailboxService mailbox,
    Func<MailRewardRequest, ImmutableArray<MailboxDelivery>> prepare)
{
    internal MailRewardReceipt Deliver(MailRewardRequest input)
    {
        var request = input.Normalize();
        if (store.ReadMailReward(request.Source, request.RequestId) is { } existing)
            return Match(request, existing) with { Replayed = true };
        // 资源、随机属性和期限规划在writer之外。并发同号允许各自规划，但事务只采用首个提交计划。
        var plan = prepare(request);
        if (plan.IsDefaultOrEmpty || plan.Length > 2) throw new InvalidDataException("发奖邮件计划不完整");
        foreach (var delivery in plan)
        {
            var error = mailbox.ValidateDelivery(delivery);
            if (error != MailboxError.None) throw new InvalidDataException("邮件附件校验失败：" + error);
        }
        return store.CommitMailReward(request, plan);
    }
    internal MailRewardReceipt? Read(string source, string requestId)
    {
        if (source is not ("gm" or "cdk") || !Guid.TryParseExact(requestId, "N", out var id) || id == Guid.Empty)
            throw new ArgumentException("发奖来源或请求号无效");
        return store.ReadMailReward(source, id.ToString("N"));
    }
    internal static MailRewardReceipt Match(MailRewardRequest request, MailRewardReceipt receipt) =>
        receipt.Digest == request.Digest && receipt.Source == request.Source && receipt.RequestId == request.RequestId &&
        receipt.Account == request.Account && receipt.Name == request.Name && receipt.CharacterId == request.CharacterId
            ? receipt : throw new MailRewardConflict("同一请求号的目标或奖励已变化；本次未发放");
}
