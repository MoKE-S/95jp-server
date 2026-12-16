using DfoServer.Game.Session;

namespace DfoServer.Game.Social;

internal sealed class SocialService(ISocialStore store, OnlineSessionDirectory online, TimeProvider? clock = null)
{
    public SocialView? Capture(GameSession session) => session.CaptureSocialActor() is { } actor ? Capture(actor, null) : null;

    SocialPeer Peer(string account, GameSession session, PublicCharacterSnapshot identity) =>
        new(session, identity, session.PartyEndpoint, session.PeerAccount,
            () => ReferenceEquals(online.Find(account), session) && identity.IsCurrent());

    SocialView? Capture(SocialActor actor, Dictionary<ushort, SocialPeer>? peers)
    {
        var identity = actor.Session.PublicCharacter(actor.Character.Id);
        if (identity is null) return null;
        var characters = store.CharacterLinks(actor.Character.Id, false);
        var accounts = store.AccountFriends(actor.Owner.Account);
        var lastSeen = store.AccountLastSeenUnix(accounts.Select(link => link.Person.Account));
        long now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        // 所有目录查询、数据库读取及构包均在收发双方账号锁外完成。
        var current = online.Snapshot().Where(row => row.Ready).ToArray();
        SocialRow Row(SocialLink link, bool account)
        {
            var found = current.FirstOrDefault(row => account ? row.Account == link.Person.Account : row.CharacterId == link.Person.Id);
            var peerSession = found is null ? null : online.Find(found.Account);
            var peer = found is null ? null : peerSession?.PublicCharacter(found.CharacterId);
            if (peer is null)
            {
                long elapsed = lastSeen.TryGetValue(link.Person.Account, out long observed) && observed > 0
                    ? Math.Max(0, now - observed) : 0;
                return new(link, identity.Channel.ServerIndex, 0, false, elapsed);
            }
            var c = peer.Character;
            if (c.Id != actor.Character.Id)
                peers?.TryAdd(c.Id, Peer(found!.Account, peerSession!, peer));
            var person = link.Person with { Id = c.Id, Name = c.Name, Level = c.Level, Job = c.Job, Grow = c.GrowType,
                Adventure = account ? link.Person.Adventure : peer.AdventureName, AdventureLevel = peer.AdventureLevel };
            return new(link with { Person = person }, peer.Channel.ServerIndex, peer.Channel.Number, true);
        }
        return new(characters.Select(link => Row(link, false)).ToArray(), accounts.Select(link => Row(link, true)).ToArray(),
            store.AccountRequests(actor.Owner.Account), actor.IsCurrent);
    }

    public void Refresh(string account)
    {
        var friendsCurrent = store.CaptureFriendPublications();
        if (online.Find(account)?.CaptureSocialActor() is { } recipient)
            Refresh(recipient, friendsCurrent);
    }

    void Refresh(SocialActor recipient, Func<string, bool> friendsCurrent, ushort? changedCharacter = null,
        bool departed = false, Func<bool>? sourceCurrent = null, string? changedAccount = null)
    {
        Dictionary<ushort, SocialPeer> peers = [];
        if (Capture(recipient, peers) is not { } view) return;
        bool Current() => recipient.IsCurrent() && (sourceCurrent?.Invoke() ?? true);
        bool CanPublishFriends() => Current() && friendsCurrent(recipient.Owner.Account);
        if (!CanPublishFriends()) return;
        // 同角色已由新连接上线时，只刷新列表。
        if (departed && changedCharacter is { } gone && peers.ContainsKey(gone)) changedCharacter = null;
        var onlinePeers = changedAccount is null ? peers.Values.ToArray() :
            peers.Values.Where(peer => peer.Identity.Character.Id == changedCharacter).ToArray();
        recipient.Session.SocialNoticeArrived?.Invoke(view with { ChangedCharacter = changedCharacter, IsCurrent = Current,
            ChangedAccount = changedAccount, AccountSnapshot = changedAccount is null, Departed = departed });
        if (onlinePeers.Length != 0) recipient.Session.SocialEndpointsArrived?.Invoke(onlinePeers, CanPublishFriends);
    }

    IEnumerable<SocialActor> Observers(ushort character, string account)
    {
        foreach (var group in store.SocialObservers(character, account).GroupBy(row => row.Account))
            if (group.Key != account && online.Find(group.Key)?.CaptureSocialActor() is { } recipient &&
                group.Any(row => row.OwnerId is null || row.OwnerId == recipient.Character.Id))
                yield return recipient;
    }

    public void SocialPresenceOnline(GameSession session)
    {
        if (session.CaptureSocialActor() is { } actor) PresenceChanged(actor.Character.Id, actor.Owner.Account);
    }

    public void EndpointChanged(GameSession session)
    {
        if (session.CaptureSocialActor() is not { } actor || session.PublicCharacter(actor.Character.Id) is not { } identity) return;
        var peer = Peer(actor.Owner.Account, session, identity);
        if (peer.Endpoint is null) return;
        var friendsCurrent = store.CaptureFriendPublications();
        foreach (var recipient in Observers(actor.Character.Id, actor.Owner.Account))
            recipient.Session.SocialEndpointsArrived?.Invoke([peer],
                () => recipient.IsCurrent() && friendsCurrent(recipient.Owner.Account));
    }

    public void PresenceChanged(ushort character, string account, bool departed = false)
    {
        // 必须先于Capture固定源身份；离线时也固定目录的空值，防止在途离线覆盖随后上线。
        var source = online.Find(account);
        var sourceCurrent = source?.CaptureSocialPresenceGuard();
        bool Current() => ReferenceEquals(online.Find(account), source) && (sourceCurrent?.Invoke() ?? true);
        var friendsCurrent = store.CaptureFriendPublications();
        foreach (var recipient in Observers(character, account))
            Refresh(recipient, friendsCurrent, character, departed, Current, account);
    }
}
