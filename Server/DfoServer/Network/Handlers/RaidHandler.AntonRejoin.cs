using DfoServer.Game.Session;
using DfoServer.Game.Raids;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class RaidHandler
{
    async Task PublishAntonRejoinAsync(GameConnectionContext context, RaidActor actor, uint key, AntonRaidRecovery recovery)
    {
        var party = recovery.Party;
        var raid = registry.Find(actor);
        if (raid is null || town is null || parties is null) throw new InvalidOperationException("安徒恩重返缺少正式场景依赖");
        // 668 确认的是已安装的团身份。营地小队换代只使旧小队帧失效，不能吞掉已消费的重返回执。
        var original = context.Session.CurrentRaidBattle(actor);
        if (original is null || original.Instance != recovery.Instance) return;
        bool Installed() => actor.IsCurrent && registry.FindNative(actor) is { Key: var currentKey, Started: { } start } &&
            currentKey == key && start.InstanceId == original.Instance && ReferenceEquals(context.Session.CurrentRaidBattle(actor), original);
        long visit = context.Session.TownVisit;
        bool Current() => Installed() && (recovery.Run is { } run
            ? context.Session.PartyDungeon?.Id == run && party is not null && parties.IsCurrent(party)
            : context.Session.Phase == SessionPhase.Town && context.Session.TownVisit == visit &&
                context.Session.PartyDungeon is null && context.Session.Selected?.Position is { Town: 19, Area: 2 });
        using var publication = context.Sender.QueuePublication(Installed);
        // ACK只确认原成员能力已安装；27/28/29由本服场景重放负责，30仍等待真实37。
        await context.Reply(CmdPacketType.REJOIN_RAID, [1], "anton_rejoin_installed", Installed);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_LIST, RaidProjection.List(raid), "anton_rejoin_record", Installed);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, RaidProjection.Record(raid), "anton_rejoin_record_updated", Installed);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
            RaidPackets.OpenWithSquads(raid.Key, RaidProjection.Members(raid), RaidProjection.ClearCounts(raid),
                profiles: RaidProjection.Profiles(raid, null)), "anton_rejoin_members", Installed);
        // 幸存者只更新普通队伍成员及主机，不重建其场景或Actor。
        if (party is not null)
            parties.PublishRaidRejoin(party, actor, original, recovery.Run);
        if (!Current()) return;
        if (recovery.Scene is { } scene)
            await PartyDungeonProjection.PublishAsync([scene]);
        else if (context.Session.Selected is { } character)
        {
            town.QueueRaidDeparture(context, character, Current);
            town.QueueRaidArrival(context, character, Current);
        }
        var view = original.View;
        RaidCombatProjection.PostAntonSnapshot(context, original, view, Current, restore: true);
        RaidCombatProjection.Notice(context, view, actor);
        log.Write("raid_rejoin_installed", new { Connection = context.Id, Self = actor.Character, Key = key.ToString("X8"),
            Reason = "local-original-scene-replay", StateRestored = true, recovery.Instance, recovery.Run,
            LoadingBarrier = recovery.Scene is null ? "not-applicable" : "original-scene-awaiting-client-37" });
    }
}
