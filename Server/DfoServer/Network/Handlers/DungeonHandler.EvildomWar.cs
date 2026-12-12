using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class DungeonHandler
{
    async Task<CommandResult> StartEvildomWarAsync(GameConnectionContext context, Packet request)
    {
        if (!EvildomWarRequests.IsStart(request.Body)) return CommandResult.Unhandled;
        var party = context.Session.CurrentParty?.Invoke();
        string? rejection = context.BlocksTownActions ? "town-action-blocked" :
            evildomWar is null || partyDungeons is null ? "resources-unavailable" :
            party is null || !party.Members.Any(member => member.Slot == party.Leader && ReferenceEquals(member.Actor.Session, context.Session))
                ? "party-leader-required" : null;
        using var peers = rejection is null ? await PartyDungeonProjection.AcquirePeersAsync(context, party!.Members) : null;
        if (rejection is null) rejection = partyDungeons!.StartEvildomWar(context.Session, evildomWar!);
        log.Write("evildom_war_start", new { Connection = context.Id, Accepted = rejection is null, Reason = rejection,
            Party = party?.Id, Members = party?.Members.Length, Mode = party?.Settings.KindArgument });
        long epoch = context.Session.SelectionEpoch;
        await context.Reply(CmdPacketType.START_EVILDOM_WAR, EvildomWarPackets.Start(rejection is null), "evildom_war_start_ack",
            () => context.Session.SelectionEpoch == epoch && (rejection is not null || context.Session.ReadEvildomWar() is not null));
        if (rejection is not null)
        {
            string reason = rejection switch
            {
                "party-leader-required" => "请由队长发起挑战。",
                "waiting-area-or-state-required" => "请确认所有队员已到达等待区并准备就绪。",
                "fatigue-required" => "有队员的疲劳值不足。",
                "incount-exhausted" => "有队员的每日或每周入场次数已用尽。",
                "guide-account-limit" => "账号引导模式角色名额已用尽。",
                "party-mode-or-member-limit" => "队伍人数或模式不符合入场要求。",
                "level-required" => "有队员未达到入场等级。",
                "already-started" => "有队员尚未结束上一次挑战。",
                "party-changed" => "队伍成员已变化，请重新确认。",
                _ => "当前无法开始挑战，请稍后重试。"
            };
            await context.Notify(NotiPacketType.AAS_TIPS, ServerNoticePackets.Build("魔界大战", reason),
                "evildom_war_start_reason", () => context.Session.SelectionEpoch == epoch);
        }
        if (rejection is null)
            await PartyDungeonProjection.PublishAsync(party!.Members.Select(member => new DfoServer.Game.Dungeons.PartyDungeonNotice(
                DfoServer.Game.Dungeons.PartyDungeonNoticeKind.EvildomWarStarted, member, party.Members,
                WarView: member.Actor.Session.ReadEvildomWar()?.Battle.View)));
        return CommandResult.Handled;
    }
}
