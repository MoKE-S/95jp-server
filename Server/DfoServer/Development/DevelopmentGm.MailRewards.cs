// 定级：一级（服务进程内发奖规划）。复用现有grant创建/套装校验，规划不占writer、不分配UID。
using System.Collections.Immutable;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer.Development;
internal static partial class DevelopmentGm
{
    internal static ImmutableArray<MailboxDelivery> PrepareMailReward(MailRewardRequest request, MailboxService mailbox,
        ItemCatalog items, GoldLimitCatalog goldLimits, DateTimeOffset now)
    {
        var recipient = mailbox.FindRecipient(request.Name);
        if (recipient is null || recipient.Account != request.Account || recipient.Id != request.CharacterId || recipient.Name != request.Name)
            throw new InvalidDataException("收件人账号、角色名或编号已变化，请重新读取");
        long created = now.ToUnixTimeSeconds();
        MailboxDelivery Mail(ImmutableArray<InventoryItem> items, string text, int part, uint gold = 0) =>
            new(request.DeliveryKey(part), recipient, "开发GM", text, gold, items, created,
                Math.Min(created + 15 * 86400, items.Where(i => i.ExpireTime > 0).Select(i => (long)i.ExpireTime).DefaultIfEmpty(long.MaxValue).Min()));
        if (request.Kind == "gold")
        {
            if (request.Gold > goldLimits.CarryLimit(recipient.Level))
                throw new InvalidDataException("邮件金币超过收件人等级携带上限");
            return [Mail([], request.Text!, 0, checked((uint)request.Gold))];
        }
        if (request.Kind == "set")
        {
            var templates = SetMembers(items, request.SetIndex, recipient.Job, (byte)(recipient.GrowType & 15),
                "members:" + string.Join(',', request.Members!));
            var batches = ImmutableArray.CreateBuilder<MailboxDelivery>();
            foreach (var chunk in templates.Chunk(10))
            {
                var attachmentsForSet = chunk.Select(t =>
                {
                    int upgrade = t.Kind == ItemKind.Equipment ? request.Upgrade : 0;
                    int refine = t.Kind == ItemKind.Equipment && t.EquipmentSlot == 12 ? request.Refine : 0;
                    RequireEquipmentOptions(t, upgrade, refine);
                    return InventoryRewardGrantService.CreateItem(t, FirstSlot(t), InventoryRewardGrantService.Create(t,
                        utcNow: now, upgrade: (byte)upgrade, refinement: (byte)refine));
                }).ToImmutableArray();
                batches.Add(Mail(attachmentsForSet, "开发GM发放套装 #" + request.SetIndex, batches.Count));
            }
            return batches.ToImmutable();
        }
        var template = items.Get(request.ItemId);
        RequireEquipmentOptions(template, request.Upgrade, request.Refine);
        var amplify = ParseAmplify(request.Amp, false);
        if (amplify.Type != 0 && template.Kind != ItemKind.Equipment || request.Ability is not null && template.Kind != ItemKind.Avatar)
            throw new InvalidDataException("增幅仅适用于普通装备，属性选项仅适用于装扮");
        if (request.Unseal && !(template.Kind == ItemKind.Equipment && template.AttachType.Contains("[sealing]", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("仅封装普通装备可以指定解封");
        var core = InventoryRewardGrantService.Create(template, utcNow: now, upgrade: (byte)request.Upgrade,
            refinement: (byte)request.Refine, quality: template.Kind == ItemKind.Equipment && request.Quality is { } quality ? EquipmentQualityBox.SeedForPercent(quality) : null);
        if (core.IsStackable ? request.Count > template.StackLimit : request.Count > 10)
            throw new InvalidDataException("数量超过道具堆叠上限或每封10件非堆叠上限");
        if (core.IsStackable) core = core with { Value = request.Count };
        core = WithAmplify(core, amplify);
        if (request.Unseal) core = core with { SealFlag = 0 };
        if (request.Ability is { } ability) core = core with { Durability = checked((ushort)ability) };
        if (request.ClearPeriod || request.Expire is not null)
            core = core with { ExpireTime = request.ClearPeriod ? ClearedExpire(template, now) : request.Expire!.Value };
        var attachments = Enumerable.Range(0, core.IsStackable ? 1 : request.Count)
            .Select(_ => InventoryRewardGrantService.CreateItem(template, FirstSlot(template), core)).ToImmutableArray();
        return [Mail(attachments, "开发GM发放：" + template.Name + " × " + request.Count, 0)];
    }
}
