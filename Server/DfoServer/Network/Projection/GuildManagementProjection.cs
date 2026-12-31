using DfoServer.Game.Guild;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class GuildManagementProjection(GuildManagementService service, GuildPanelService panels,
    TownPresence? presence = null)
{
    public Action<GameConnectionContext>? AccountRefresh { get; set; }
    public GuildNpcProjection? Npcs { get; set; }
    public GuildDungeonProjection? Dungeons { get; set; }
    public GuildHallWaitService? GuildHallWait { get; set; }
    public void Post(GameConnectionContext context, GuildManagementNotice notice)
    {
        if (notice.Kind == GuildManagementNoticeKind.Progress)
        {
            if (context.Session.CaptureGuildProgress(notice.GuildId) is not { } query ||
                panels.Read(context.Owner, query.CharacterId, context.Channel.ServerIndex) is not { } progress ||
                progress.Guild.Id != notice.GuildId) return;
            context.Sender.Post(0, (ushort)NotiPacketType.GUILD_INFO,
                GuildPackets.Information(progress.Guild, context.Channel.ServerIndex, progress), "guild_progress_information", query.IsCurrent);
            Dungeons?.Post(context, progress, query.IsCurrent);
            return;
        }
        if (notice.Kind == GuildManagementNoticeKind.AccountRefresh)
        {
            AccountRefresh?.Invoke(context);
            Npcs?.Post(context, clearWithoutGuild: true);
            return;
        }
        if (notice.Kind == GuildManagementNoticeKind.Invite && notice.Invitation is { } invite)
        {
            context.Sender.Post(0, (ushort)NotiPacketType.CALL_GUILD_INVITE_TO_INVITED,
                GuildManagementPackets.Invitation(invite), "guild_invitation",
                () => !invite.Expired && invite.Target.IsCurrent() && invite.Inviter.IsCurrent());
            return;
        }
        if (notice.Kind == GuildManagementNoticeKind.InvitationResult)
        {
            context.Sender.Post(0, (ushort)NotiPacketType.REPLY_GUILD_INVITE_TO_CALLER,
                GuildManagementPackets.InvitationResult(notice.Result, notice.Name), "guild_invitation_result",
                notice.Invitation?.Inviter.IsCurrent);
            return;
        }
        if (context.Session.RefreshGuildManagement(service.Store, notice.GuildId, notice.Recipient) is not { } receipt) return;
        bool opened = false;
        try
        {
            GuildDungeonPartyBuffProjection.Post(context);
            var character = receipt.Character;
            bool Current() => receipt.IsCurrent();
            if (receipt.EvacuatedHall)
            {
                context.Owner.Execute(() => { if (Current()) presence?.Remove(context.Sender); return true; });
                using (context.Sender.QueuePublication(Current)) context.Sender.ClearScene().GetAwaiter().GetResult();
                context.Sender.Post(0, (ushort)NotiPacketType.USER_AREA,
                    TownPackets.Position(character, true), "guild_hall_departure", Current);
                context.Sender.Post(0, (ushort)NotiPacketType.AREA_USERS,
                    TownPackets.Transition(character), "guild_hall_departure_transition", Current);
                context.Owner.Execute(() => { if (Current()) presence?.Join(context.Owner, context.Sender, character, context.Channel,
                    context.Session.DisplayAdventureName(), pvpGrade: context.Session.ReadPvpGrade(character),
                    scope: context.Session.CaptureRaidTownScope(character)); return true; });
            }
            if (receipt.State is null)
            {
                context.Sender.Post(0, (ushort)NotiPacketType.GUILD_SECEDE_TO_USER, [], "guild_membership_cleared", Current);
                GuildHallWait?.Sync(context.Session);
                Npcs?.Post(context, clearWithoutGuild: true);
            }
            else if (receipt.Joined)
            {
                context.Sender.Post(0, (ushort)NotiPacketType.GUILD_ENTER,
                    GuildPackets.Entered(receipt.State.Guild.Id, character.Id, receipt.State.Guild.Name, character.Name), "guild_joined", Current);
                Npcs?.Post(context);
            }
            // 资格立即安装；场景中的人物投影仅在城镇发送，副本成员不会被误判为离线。
            bool ActorCurrent() => Current() && context.Session.Phase == SessionPhase.Town && ReferenceEquals(context.Session.Selected, character);
            if (receipt.ActorChanged && ActorCurrent())
            {
                var display = context.Owner.Execute(() => (Name: context.Session.DisplayAdventureName(), Grade: context.Session.ReadPvpGrade(character)));
                context.Sender.Post(0, (ushort)NotiPacketType.USERINFO,
                    TownPackets.Actor(character, display.Grade, context.Channel, adventureName: display.Name,
                        premiumPcRoom: context.Session.PremiumPcRoom, returningAdventurerType: context.Session.ReturningAdventurerType, marriage: context.MarriageAppearance), "guild_member_actor",
                    ActorCurrent);
                if (receipt.AuraChanged)
                    context.Sender.Post(0, (ushort)NotiPacketType.USERINFO,
                        TownPackets.GuildAura(character), "guild_member_aura",
                        ActorCurrent);
                context.Owner.Execute(() =>
                {
                    if (ActorCurrent()) presence?.Refresh(context.Owner, context.Sender, character, display.Name, pvpGrade: display.Grade);
                    return true;
                });
            }
            // 127带有会籍刷新副作用；普通公告/积分/成员查询不能重放，且本人Actor须先完成安装。
            if (receipt.GradeChanged || receipt.ActorChanged && context.Session.Phase == SessionPhase.Town)
                context.Sender.Post(0, (ushort)NotiPacketType.GUILD_MEMBER_INFO, [receipt.State?.Grade ?? (byte)100], "guild_member_grade", Current);
            if (receipt.State is not { } state || panels.Read(context.Owner, character.Id, context.Channel.ServerIndex) is not { } panel)
            {
                AccountRefresh?.Invoke(context);
                return;
            }
            context.Sender.Post(0, (ushort)NotiPacketType.GUILD_INFO,
                GuildPackets.Information(state.Guild, context.Channel.ServerIndex, panel), "guild_management_information", receipt.IsProgressCurrent);
            for (int offset = 0; offset < panel.Members.Length || offset == 0; offset += 128)
            {
                int count = Math.Min(128, panel.Members.Length - offset);
                context.Sender.Post(1, (ushort)(offset == 0 ? CmdPacketType.GUILD_ALL_MEMBER_LIST : CmdPacketType.GUILD_ALL_MEMBER_LIST_NEXT),
                    GuildPackets.Members(panel, offset, count, offset == 0, true), "guild_management_members", Current);
            }
            AccountRefresh?.Invoke(context);
            // 新进度只替换70/744，不淘汰同一会籍的职位与成员页。
            Dungeons?.Post(context, panel, receipt.IsProgressCurrent);
            opened = true;
        }
        finally
        {
            if (receipt.IsCurrent()) context.GuildActors?.Update(context, open: opened);
        }
    }
}
