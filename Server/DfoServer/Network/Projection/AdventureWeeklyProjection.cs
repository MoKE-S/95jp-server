using System.Collections.Immutable;
using DfoServer.Game.Adventure;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

// 每周地下城配置下发：就绪后与791保存成功后都先清列表（720）再回放5槽（721）。
// 读库失败降级为全未选择并记日志，不阻塞入城，也不把旧排列当默认值。
// Full 模式在721之后再主动下发整份719（key取本频道服务器序号）；Slots 模式由客户端789/790自行拉取。
internal sealed class AdventureWeeklyProjection(AdventureWeeklyMode mode, ServerLog log)
{
    public AdventureWeeklyMode Mode => mode;
    internal RaidWeeklyCycle? LukeCycle { get; set; }

    // 718 不带次数，仅 719 重读。确认的是写泵实际写出而非成功入队；790 保留原 key 与点名集合。
    internal static async Task PublishRosterAsync(GameConnectionContext context, RaidWeeklyCycle? cycle, byte key,
        string action, Func<bool> guard, IReadOnlyList<string>? names = null, WeeklyRosterReceipt? receipt = null)
    {
        if (!guard()) return;
        var initial = receipt ?? context.Session.CaptureWeeklyRoster(cycle);
        var request = new WeeklyReply(cycle, key, action, guard, names, initial.Epoch);
        var pending = request.SendAsync(context, initial);
        if (context.DispatchGates is not null)
        {
            // 原位置入队，保证业务 FIFO；释放分派门禁再等慢连接，重读不占用共享门禁，也不在写泵读库。
            var previous = context.AfterDispatch;
            context.AfterDispatch = async () =>
            {
                if (previous is not null) await previous();
                await ConfirmAsync();
            };
        }
        else await ConfirmAsync();

        async Task ConfirmAsync()
        {
            var captured = initial;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                if (await pending || !request.Current(context) || context.Session.WeeklyCurrent(captured)) return;
                if (attempt == 3)
                {
                    context.DeferWeekly(request);
                    return;
                }
                if (attempt == 2) await Task.Delay(100, context.Stop);
                if (!request.Current(context)) return;
                captured = context.Session.CaptureWeeklyRoster(cycle);
                pending = request.SendAsync(context, captured);
            }
        }
    }

    public async Task DeliverAsync(GameConnectionContext context, bool includeReset = false)
    {
        if (mode == AdventureWeeklyMode.Off) return;
        var selected = context.Session.Selected;
        if (selected is null) return;
        long epoch = context.Session.SelectionEpoch;
        bool Guard() => context.Session.SelectionEpoch == epoch && ReferenceEquals(context.Session.Selected, selected) &&
            context.Session.Ready;
        ImmutableArray<byte> slots;
        bool degraded = false;
        try
        {
            slots = context.Session.ReadAdventureWeeklyConfig();
        }
        catch (Exception error)
        {
            degraded = true;
            slots = AdventureWeekly.EmptySlots;
            log.Write("adventure_weekly_config_read_failed", new { Connection = context.Id, Error = error.GetType().Name });
        }
        if (includeReset || degraded || slots.All(slot => slot == AdventureWeekly.Empty))
            await context.Notify(NotiPacketType.WEEKLY_DUNGEON_INFO_RESETDAILY, AdventurePackets.WeeklyReset(),
                "adventure_weekly_reset", Guard);
        await context.Notify(NotiPacketType.WEEKLY_DUNGEON_INFO_CONFIG, AdventurePackets.WeeklyConfig(slots),
            "adventure_weekly_config", Guard);
        if (mode != AdventureWeeklyMode.Full) return;
        try
        {
            await PublishRosterAsync(context, LukeCycle, context.Channel.ServerIndex, "adventure_weekly_info", Guard);
        }
        catch (Exception error)
        {
            log.Write("adventure_weekly_roster_read_failed", new { Connection = context.Id, Error = error.GetType().Name });
        }
    }
}
