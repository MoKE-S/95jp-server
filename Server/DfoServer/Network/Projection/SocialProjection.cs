using DfoServer.Game.Social;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class SocialProjection(SocialService service, ISocialStore store)
{
    public void Initialize(GameConnectionContext context)
    {
        // 12B6830会创建并加载隐藏好友面板，1702填充分组；否则右键5DB窗口读取空下拉项。
        if (context.Session.CaptureSocialActor() is not { } actor) return;
        var groups = store.AccountGroups(actor);
        context.Sender.Post(0, (ushort)NotiPacketType.ACCOUNT_FRIEND_GROUP_INFO, SocialPackets.AccountGroups(groups),
            "account_friend_groups", actor.IsCurrent);
        service.Refresh(context.Owner.Account);
        service.SocialPresenceOnline(context.Session);
    }

    public static void Endpoints(GameConnectionContext context, SocialPeer[] peers, Func<bool> current)
    {
        long epoch = context.Session.SelectionEpoch;
        bool ActorCurrent(SocialPeer peer) => current() && peer.IsCurrent() &&
            context.Session.Phase == SessionPhase.Town && CanProjectActor(context, peer.Identity.Character.Id);
        bool EndpointCurrent(SocialPeer peer) => current() && peer.IsCurrent() &&
            peer.Identity.Channel == context.Channel && !SharesParty(context, peer.Identity.Character.Id) &&
            ReferenceEquals(peer.Session.PartyEndpoint, peer.Endpoint);
        var endpointPeers = peers.Where(peer => peer.Endpoint is not null && EndpointCurrent(peer)).ToArray();
        byte[]? PrepareEndpoints()
        {
            var active = endpointPeers.Where(EndpointCurrent).ToArray();
            if (active.Length == 0) return null;
            var now = DateTimeOffset.UtcNow;
            var stamina = active.ToDictionary(p => p.Identity.Character.Id, p => Game.Inventory.Services.StaminaRecoveryService.Percent(
                p.Identity.Character.Inventory, now));
            return PartyPackets.Endpoints(active.Select(p => new PartyEndpointRow(p.Identity.Character.Id, p.Endpoint!, p.PeerAccount)).ToArray(),
                id => stamina[id]);
        }
        if (endpointPeers.Length != 0)
            context.Sender.PostPrepared(0, (ushort)NotiPacketType.USER_UDP_IP_PORT, 1 + 22 * endpointPeers.Length,
                PrepareEndpoints, "friend_endpoints", current, allowShorter: true);
        foreach (var peer in peers.Where(ActorCurrent))
        {
            var identity = peer.Identity;
            ushort id = identity.Character.Id;
            bool Guard() => ActorCurrent(peer);
            RemoveActor(context, id, oldChannel => Guard() && oldChannel != identity.Channel);
            context.Sender.Post(0, (ushort)NotiPacketType.USERINFO,
                TownPackets.Actor(identity.Character, identity.PvpGrade, identity.Channel, adventureName: identity.AdventureName,
                    premiumPcRoom: identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType,
                    marriage: context.MarriageAppearance), "friend_actor", Guard, () =>
                {
                    if (context.FriendActorEpoch != epoch)
                    {
                        context.WrittenFriendActors.Clear();
                        context.FriendActorEpoch = epoch;
                    }
                    context.WrittenFriendActors[id] = identity.Channel;
                });
        }
    }

    static bool SharesParty(GameConnectionContext context, ushort id) =>
        context.Session.CurrentParty?.Invoke()?.Members.Any(member => member.Actor.Character.Id == id) == true;

    static bool CanProjectActor(GameConnectionContext context, ushort id) =>
        context.Session.Selected is { } selected && selected.Id != id &&
        context.SharesTownScene?.Invoke(selected.Id, id) != true && !SharesParty(context, id);

    static void RemoveActor(GameConnectionContext context, ushort id, Func<GameWorld.Channels.ChannelIdentity, bool> current)
    {
        bool Guard() => context.FriendActorEpoch == context.Session.SelectionEpoch &&
            context.WrittenFriendActors.TryGetValue(id, out var channel) && current(channel) && CanProjectActor(context, id);
        context.Sender.Post(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(id),
            "friend_actor_leave", Guard, () => context.WrittenFriendActors.Remove(id));
    }

    public static void Notice(GameConnectionContext context, SocialView view)
    {
        context.Sender.Post(0, (ushort)NotiPacketType.UNITED_SERVER_FRIEND_INFO, SocialPackets.CharacterFriends(view.Characters),
            "character_friends", view.IsCurrent);
        // 273子命令0静默恢复含频道的完整列表；274会直接显示上下线提示，只能回放本次事件目标。
        foreach (var row in view.Characters.Where(row => row.Link.Person.Id == view.ChangedCharacter))
            context.Sender.Post(0, (ushort)NotiPacketType.INOUT_UNITED_SERVER_FRIEND, SocialPackets.CharacterPresence(row),
                "character_friend_presence", view.IsCurrent);
        if (view.Departed && view.ChangedCharacter is { } gone && gone != context.Session.Selected?.Id &&
            !view.Characters.Any(row => row.Link.Person.Id == gone && row.Online) &&
            !view.Accounts.Any(row => row.Link.Person.Id == gone && row.Online))
            RemoveActor(context, gone, _ => view.IsCurrent());
        var accounts = view.AccountSnapshot ? view.Accounts :
            view.Accounts.Where(row => row.Link.Person.Account == view.ChangedAccount).ToArray();
        if (view.AccountSnapshot || accounts.Length != 0)
            context.Sender.Post(0, (ushort)NotiPacketType.ACCOUNT_FRIEND_INFO, SocialPackets.AccountFriends(accounts),
                "account_friends", view.IsCurrent);
        context.Sender.Post(0, (ushort)NotiPacketType.ACCOUNT_FRIEND_REQUEST_INFO, SocialPackets.Requests(view.Requests),
            "account_friend_requests", view.IsCurrent);
    }
}
