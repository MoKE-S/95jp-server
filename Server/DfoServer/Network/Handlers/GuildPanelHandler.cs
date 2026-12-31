using DfoServer.Game.Guild;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection;

namespace DfoServer.Network.Handlers;

internal sealed class GuildPanelHandler(GuildPanelService service, ServerLog log, GuildNpcProjection? npcs = null,
    GuildDungeonProjection? dungeons = null, GuildRankingService? ranking = null) : IGameCommandModule
{
    const int RowsPerPacket = 128;

    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.REFRESH_GUILD_INFO, RequestAsync, nameof(GuildPanelHandler));
        commands.Register(CmdPacketType.GUILD_MEMER_LIST, RequestAsync, nameof(GuildPanelHandler));
        commands.Register(CmdPacketType.GUILD_ALL_MEMBER_LIST, RequestAsync, nameof(GuildPanelHandler));
        commands.Register(CmdPacketType.GUILD_ALL_MEMBER_GRADE, RequestAsync, nameof(GuildPanelHandler));
    }

    Task<CommandResult> RequestAsync(GameConnectionContext context, Packet request)
    {
        var opcode = (CmdPacketType)request.Opcode;
        bool all = opcode == CmdPacketType.GUILD_ALL_MEMBER_LIST;
        uint reference = 0;
        if (all || opcode == CmdPacketType.GUILD_MEMER_LIST
            ? !GuildRequests.TryMemberList(request.Body, all, out reference) : request.Body.Length != 0)
            return Task.FromResult(CommandResult.Unhandled);
        // 只在原命令门内捕获本人凭据。出门后仍按本连接读包顺序完成名册，不跨账号持门等待。
        if (context.Session.CaptureGuildPanelQuery() is { } query)
            context.AfterDispatch = () => PublishAsync(context, query, opcode, all, reference);
        return Task.FromResult(CommandResult.Handled);
    }

    async Task PublishAsync(GameConnectionContext context, GuildPanelQuery query, CmdPacketType command, bool all, uint reference)
    {
        if (!query.IsCurrent()) return;
        var panel = service.Read(context.Owner, query.CharacterId, context.Channel.ServerIndex);
        if (panel is null)
        {
            if (command != CmdPacketType.REFRESH_GUILD_INFO)
                await context.Reply(command, [0, 0, 0], "guild_panel_unavailable", query.IsCurrent);
            return;
        }
        if (command == CmdPacketType.GUILD_ALL_MEMBER_GRADE)
            await GradesAsync(context, query, panel);
        else
        {
            await RankingAsync(context, query.IsCurrent);
            await context.Notify(NotiPacketType.GUILD_INFO,
                GuildPackets.Information(panel.Guild, context.Channel.ServerIndex, panel), "guild_panel_information", query.IsCurrent);
            if (command != CmdPacketType.REFRESH_GUILD_INFO)
                await MembersAsync(context, query, panel, command, all, reference);
            npcs?.Post(context);
            if (command == CmdPacketType.REFRESH_GUILD_INFO) dungeons?.Post(context, panel, query.IsCurrent);
        }
        if (query.IsCurrent()) context.GuildActors?.Update(context, open: true);
    }

    async Task GradesAsync(GameConnectionContext context, GuildPanelQuery query, GuildPanel panel)
    {
        for (int offset = 0; offset < panel.Members.Length || offset == 0; offset += RowsPerPacket)
        {
            bool first = offset == 0;
            int count = Math.Min(RowsPerPacket, panel.Members.Length - offset);
            await context.Reply(first ? CmdPacketType.GUILD_ALL_MEMBER_GRADE : CmdPacketType.GUILD_ALL_MEMBER_GRADE_NEXT,
                GuildPackets.MemberGrades(panel, offset, count, first), "guild_member_grades", query.IsCurrent);
        }
        log.Write("guild_member_grades", new { Connection = context.Id, Character = query.CharacterId,
            Guild = panel.Guild.Id, Count = panel.Members.Length });
    }

    async Task MembersAsync(GameConnectionContext context, GuildPanelQuery query, GuildPanel panel, CmdPacketType command,
        bool all, uint reference)
    {
        for (int offset = 0; offset < panel.Members.Length || offset == 0; offset += RowsPerPacket)
        {
            bool first = offset == 0;
            var opcode = first ? command :
                all ? CmdPacketType.GUILD_ALL_MEMBER_LIST_NEXT : CmdPacketType.GUILD_MEMER_LIST_NEXT;
            int count = Math.Min(RowsPerPacket, panel.Members.Length - offset);
            await context.Reply(opcode, GuildPackets.Members(panel, offset, count, first, all),
                "guild_panel_members", query.IsCurrent);
        }
        log.Write("guild_panel", new { Connection = context.Id, Character = query.CharacterId,
            Guild = panel.Guild.Id, Count = panel.Members.Length, Reference = reference });
    }

    async Task RankingAsync(GameConnectionContext context, Func<bool> guard)
    {
        // 侧栏构造只读已安装的当前名次；1506回调仅复制缓存，不会重建已经打开的侧栏。
        if (ranking is null || context.Session.CaptureGuildManagement(false) is not { } actor ||
            ranking.Summary(actor) is not { } summary) return;
        await context.Reply(CmdPacketType.GET_JOINED_GUILD_RANKING_INFO, GuildRankingPackets.Summary(summary),
            "guild_panel_ranking", () => guard() && actor.IsCurrent());
    }
}
