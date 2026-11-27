using DfoServer.Game.Session;
using DfoServer.GameWorld.Channels;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed class ChannelFollowHandler(OnlineSessionDirectory online) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands) => commands.Register(CmdPacketType.REQUEST_USER_CHANNEL,
        FollowAsync, nameof(ChannelFollowHandler), UserStateRequirement.WorldReady);

    async Task<CommandResult> FollowAsync(GameConnectionContext context, Packet packet)
    {
        // 合法WorldReady分派中的每条请求都回复；失败不让原生右键菜单一直等待。
        byte[] body = !ChannelFollowRequests.TryRead(packet.Body, out var request)
            ? ChannelFollowPackets.Failure(0)
            : Find(request.Name) is { } target ? ChannelFollowPackets.Found(target.Name, target.Channel)
            : ChannelFollowPackets.Failure(100);
        await context.Reply(CmdPacketType.REQUEST_USER_CHANNEL, body, "channel_follow");
        return CommandResult.Handled;
    }

    (string Name, ChannelIdentity Channel)? Find(string name)
    {
        // 索引快照只含轻量身份；逐个捕获原Session的账号锁，不持请求者账号锁或跨网络await。
        foreach (var candidate in online.Snapshot())
        {
            if (!candidate.Ready || !string.Equals(candidate.Name, name, StringComparison.Ordinal)) continue;
            var session = online.Find(candidate.Account);
            if (session?.ChannelEntry is not { } entry || session.OnlineCharacter() is not { Ready: true } current ||
                current.CharacterId != candidate.CharacterId || !string.Equals(current.Name, name, StringComparison.Ordinal) ||
                !ReferenceEquals(session, online.Find(candidate.Account))) continue;
            // 这是捕获时的频道查询结果；目标随后离线由客户端处理，不用跨账号发送守卫吞掉应答。
            return (current.Name, entry.Identity);
        }
        return null;
    }
}
