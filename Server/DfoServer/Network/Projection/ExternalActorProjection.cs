using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Game.Social;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

// 公会名册订阅只索引连接，不拥有在线身份。源只在自己的 owner 下捕获；目录锁内只交换引用。
internal sealed class GuildActorDirectory(OnlineSessionDirectory online, SocialService? social = null)
{
    readonly object gate = new();
    readonly Dictionary<uint, Dictionary<GameConnectionContext, SocialPeer>> groups = [];
    long revision;

    internal void Update(GameConnectionContext source, bool open = false, bool closing = false)
    {
        var session = source.Session;
        var view = source.ExternalActors;
        long epoch = session.SelectionEpoch;
        long membership = session.GuildMembershipEpoch;
        var character = session.Selected;
        if (closing) view.Close();
        else if (!session.Ready) view.ResetSelection();
        var priorIdentity = session.SocialIdentity;
        var identity = !closing && session.Ready && character is not null &&
            (character.Guild is not null || view.DisplayPending || priorIdentity is not null && !session.DisplayMatches(priorIdentity))
            ? session.PublishSocialIdentity(character.Id) : null;
        // 目录的摘除、快照与广播不依赖好友查库成功。即使目录提前返回/投递异常，好友仍有独立的发布机会。
        try { UpdateGuild(source, open, closing, epoch, membership, identity); }
        finally
        {
            if (social is not null && identity is not null)
                view.PublishDisplay(social, identity, epoch, priorIdentity is not null && identity.Appearance != priorIdentity.Appearance);
        }
    }

    void UpdateGuild(GameConnectionContext source, bool open, bool closing, long epoch, long membership,
        PublicCharacterSnapshot? identity)
    {
        var session = source.Session;
        var view = source.ExternalActors;
        var peer = identity is not null &&
            identity.Character.Guild is not null ? new SocialPeer(session, identity, session.PartyEndpoint, session.PeerAccount,
                () => !view.Closed && identity.Online() && !source.Stop.IsCancellationRequested && session.SelectionEpoch == epoch &&
                    ReferenceEquals(online.Find(source.Owner.Account), session) &&
                    session.GuildMembershipEpoch == membership && session.Selected?.Guild?.Id == identity.Character.Guild.Id) : null;
        uint guild = peer?.Identity.Character.Guild?.Id ?? 0;
        List<(GameConnectionContext Viewer, SocialPeer[] Peers, long Epoch, long Membership)> publish = [];
        List<ExternalActorProjection> passive = [];
        long version;
        lock (gate)
        {
            if (view.Closed || !closing && (session.SelectionEpoch != epoch || session.GuildMembershipEpoch != membership ||
                peer is not null && (!peer.IsCurrent() || !session.DisplayMatches(peer.Identity) ||
                    !ReferenceEquals(peer.Endpoint, session.PartyEndpoint)))) return;
            view.Closed = closing;
            if (guild == 0 && view.Guild == 0) return;
            version = ++revision;
            uint prior = view.Guild;
            if (prior != 0 && prior != guild)
            {
                var previous = groups[prior];
                previous.Remove(source);
                if (previous.Count == 0) groups.Remove(prior);
                else Snapshot(previous);
            }
            if (prior != guild || view.GuildEpoch != epoch || view.Membership != membership) view.Subscribed = false;
            view.Membership = membership;
            view.Guild = guild;
            view.GuildEpoch = epoch;
            if (guild != 0)
            {
                if (!groups.TryGetValue(guild, out var group)) groups.Add(guild, group = []);
                bool changed = !group.TryGetValue(source, out var old) || !old.IsCurrent() ||
                    !ReferenceEquals(peer!.Endpoint, old.Endpoint) || peer.Identity.Appearance != old.Identity.Appearance;
                group[source] = peer!;
                view.Subscribed |= open;
                if (changed) Snapshot(group);
                else if (open) publish.Add((source, group.Values.ToArray(), epoch, membership));
            }
            if (!closing && prior != guild && !view.Subscribed) publish.Add((source, [], epoch, membership));
        }
        foreach (var row in publish) row.Viewer.ExternalActors.GuildSnapshot(row.Peers, row.Epoch, row.Membership, version);

        // 未开面板时不主动安装整会成员；此前好友已安装的 Actor 仍要在最后一条关系消失时清理。
        foreach (var viewer in passive) viewer.RecheckSource(session);

        void Snapshot(Dictionary<GameConnectionContext, SocialPeer> group)
        {
            SocialPeer[]? rows = null;
            foreach (var viewer in group.Keys)
                if (viewer.ExternalActors.Subscribed)
                    publish.Add((viewer, rows ??= group.Values.ToArray(), viewer.ExternalActors.GuildEpoch, viewer.ExternalActors.Membership));
                else if (!ReferenceEquals(viewer, source)) passive.Add(viewer.ExternalActors);
        }
    }
}

// 好友（角色/账号并集）和公会各有一个引用。输入按连接串行交换；实际写出基线仅由本连接写泵维护。
internal sealed class ExternalActorProjection(GameConnectionContext context)
{
    internal uint Guild;
    internal long GuildEpoch, Membership;
    internal volatile bool Subscribed, Closed;
    bool stopped;
    readonly object gate = new();
    long epoch = -1, guildRevision;
    sealed record Link(SocialPeer Peer, Func<bool> Current);
    readonly Dictionary<ushort, Link> friends = [], members = [];
    readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, (SocialPeer Peer, long Epoch, PartyEndpoint? Endpoint)> written = new();
    long writtenEpoch = -1;

    // 只在合法的目录更新时重试一次，无后台轮询。旧轮完成不得清掉后一轮失败的责任。
    object? pendingDisplay;
    internal bool DisplayPending => Volatile.Read(ref pendingDisplay) is not null;
    internal void PublishDisplay(SocialService social, PublicCharacterSnapshot identity, long selection, bool changed)
    {
        object pending;
        lock (gate)
        {
            if (stopped || context.Session.SelectionEpoch != selection || !context.Session.DisplayMatches(identity)) return;
            if (changed) pendingDisplay = new object();
            if (pendingDisplay is null) return;
            pending = pendingDisplay;
        }
        try
        {
            social.DisplayChanged(context.Session, context.Owner.Account, identity.Character.Id);
            Interlocked.CompareExchange(ref pendingDisplay, null, pending);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException or
            Game.Accounts.AccountOwners.Lease.StaleGenerationException))
        {
            context.LogSocialDisplayError(identity.Character.Id, selection, error);
        }
    }

    internal int ReferenceCount { get { lock (gate) return friends.Count + members.Count + written.Count; } }

    internal void Close() => ResetSelection(closing: true);
    internal void ResetSelection(bool closing = false)
    {
        lock (gate)
        {
            stopped |= closing;
            pendingDisplay = null;
            Subscribed = false;
            epoch = writtenEpoch = -1;
            friends.Clear(); members.Clear(); written.Clear();
        }
    }

    // 选角门内只用在线身份；过期资料离开命令门之后才向来源 owner 重取。
    internal void RefreshStaleFriends(long selection)
    {
        SocialPeer[] stale;
        lock (gate) stale = epoch == selection ? friends.Values.Select(link => link.Peer)
            .Where(peer => peer.IsCurrent() && !peer.Session.DisplayMatches(peer.Identity)).ToArray() : [];
        foreach (var peer in stale)
        {
            var id = peer.Identity.Character.Id;
            if (!peer.IsCurrent() || peer.Session.PublicCharacter(id) is not { } fresh) continue;
            lock (gate)
            {
                if (epoch != selection || !friends.TryGetValue(id, out var link) || !ReferenceEquals(link.Peer, peer)) continue;
                friends[id] = link with { Peer = peer with { Identity = fresh } };
            }
            Project(id, selection);
        }
    }

    internal void Friends(SocialPeer[] peers, Func<bool> current, bool replace)
        => Update(friends, peers, context.Session.SelectionEpoch, current, replace);

    internal void GuildSnapshot(SocialPeer[] peers, long selection, long membership, long version)
    {
        Update(members, peers, selection, () => context.Session.SelectionEpoch == selection &&
            context.Session.GuildMembershipEpoch == membership, true, version);
    }

    internal void RecheckSource(GameSession source)
    {
        long selection;
        ushort[] ids;
        lock (gate)
        {
            selection = epoch;
            ids = friends.Where(row => ReferenceEquals(row.Value.Peer.Session, source)).Select(row => row.Key)
                .Union(written.Where(row => ReferenceEquals(row.Value.Peer.Session, source)).Select(row => row.Key)).ToArray();
        }
        foreach (var id in ids) Project(id, selection);
    }

    void Update(Dictionary<ushort, Link> links, SocialPeer[] peers, long selection, Func<bool> current, bool replace, long version = 0)
    {
        var session = context.Session;
        HashSet<ushort> changed = [];
        lock (gate)
        {
            if (stopped || !current() || !session.Ready || session.SelectionEpoch != selection || version != 0 && version <= guildRevision) return;
            if (version != 0) guildRevision = version;
            if (epoch != selection)
            {
                epoch = selection;
                friends.Clear(); members.Clear(); written.Clear();
            }
            var removed = replace ? links.Keys.ToHashSet() : null;
            if (version != 0 && peers.Length == 0) changed.UnionWith(written.Keys);
            foreach (var peer in peers)
            {
                var id = peer.Identity.Character.Id;
                if (id == session.Selected?.Id || !peer.IsCurrent()) continue;
                if (peer.Identity.Channel != context.Channel)
                {
                    // 新频道的上线可能先于旧连接 finally；部分更新也要撤销旧频道引用。
                    if (!replace && links.Remove(id)) changed.Add(id);
                    continue;
                }
                removed?.Remove(id);
                if (version == 0 || !written.ContainsKey(id) || !links.TryGetValue(id, out var prior) || !prior.Current() || !prior.Peer.IsCurrent() ||
                    !ReferenceEquals(prior.Peer.Session, peer.Session) || prior.Peer.Endpoint != peer.Endpoint ||
                    prior.Peer.Identity.Appearance != peer.Identity.Appearance)
                    changed.Add(id);
                links[id] = new(peer, current);
            }
            if (removed is not null) foreach (ushort id in removed)
            {
                links.Remove(id);
                changed.Add(id);
            }
        }
        foreach (var id in changed) Project(id, selection);
    }

    internal void Depart(ushort id, Func<bool> current)
    {
        long selection = context.Session.SelectionEpoch;
        lock (gate)
        {
            if (!current() || epoch != selection) return;
            friends.Remove(id);
        }
        Project(id, selection);
    }

    internal void Refresh()
    {
        ushort[] ids; long selection;
        lock (gate) { selection = epoch; ids = friends.Keys.Union(members.Keys).Union(written.Keys).ToArray(); }
        foreach (var id in ids) Project(id, selection);
    }

    // TownPresence 确实删除同屏实体时，旧的跨区写出基线也随之失效。
    internal void TownRemoved(ushort id)
    {
        written.TryRemove(id, out _);
        lock (gate) if (!friends.ContainsKey(id) && !members.ContainsKey(id)) return;
        Project(id, context.Session.SelectionEpoch);
    }

    // 泵已写成 USER_AREA 或本人 Preserve：承接已存在的同屏 Actor，不把坐标加入外部目录。
    internal void TownPreserved(ushort id, TownActorStamp stamp) =>
        Handoff(id, stamp, context.Session.SelectionEpoch, null);

    // 本人切区：在清场入队前固定关系，不并发枚举写泵私有 known；实际移交仍只遍历写成的同屏对象。
    internal Action<ushort, TownActorStamp>? CapturePreserve()
    {
        lock (gate)
        {
            if (stopped || epoch != context.Session.SelectionEpoch || members.Count + friends.Count == 0) return null;
            long selection = epoch;
            Dictionary<ushort, (SocialPeer Peer, long Epoch)> departing = [];
            foreach (var id in members.Keys.Union(friends.Keys))
                if (Resolve(id, selection) is { } peer) departing[id] = (peer, peer.Session.SelectionEpoch);
            return (id, stamp) =>
            {
                departing.TryGetValue(id, out var previous);
                Handoff(id, stamp, selection, previous.Peer, previous.Epoch);
            };
        }
    }

    // 只捕获出发时的关联引用。若 USER_AREA 排队期间已经退会/下线，仍能清除已写成的旧实体。
    internal Action<TownActorStamp>? CaptureDeparture(ushort id)
    {
        lock (gate)
        {
            var peer = members.GetValueOrDefault(id)?.Peer ?? friends.GetValueOrDefault(id)?.Peer;
            if (peer is null) return null;
            long selection = epoch;
            long departingEpoch = peer.Session.SelectionEpoch;
            return stamp => Handoff(id, stamp, selection, peer, departingEpoch);
        }
    }

    void Handoff(ushort id, TownActorStamp stamp, long selection, SocialPeer? departing, long departingEpoch = -1)
    {
        lock (gate)
        {
            if (stopped || epoch != selection || context.Session.SelectionEpoch != selection) return;
            var current = Resolve(id, selection);
            if ((current ?? departing) is not { } peer) return;
            var identity = Display(peer);
            if (peer.Session.OwnsTownActor(stamp.Generation, stamp.Selection, current is null ? departingEpoch : null) &&
                (current is null || stamp.Appearance == identity.Appearance))
            {
                writtenEpoch = selection;
                written[id] = (peer with { Identity = identity }, stamp.Selection, null);
            }
        }
        Project(id, selection);
    }

    static PublicCharacterSnapshot Display(SocialPeer peer) =>
        peer.Session.SocialIdentity is { } published && published.Online() && peer.Session.DisplayMatches(published)
            ? published : peer.Identity;

    SocialPeer? Resolve(ushort id, long selection)
    {
        lock (gate)
        {
            if (epoch != selection || stopped) return null;
            var sameGuild = members.TryGetValue(id, out var member) && member.Current() && member.Peer.IsCurrent() &&
                context.Session.Selected?.Guild?.Id is { } guild && member.Peer.Session.Selected?.Guild?.Id == guild ? member.Peer : null;
            if (sameGuild is not null && sameGuild.Session.DisplayMatches(sameGuild.Identity)) return sameGuild;
            if (friends.TryGetValue(id, out var friend) && friend.Current() && friend.Peer.IsCurrent()) return friend.Peer;
            if (sameGuild is not null) return sameGuild;
            // 仅保留已写出的同会对象。未请求名册也不能因删除好友误删；下线、离会和切角都失效。
            if (writtenEpoch == selection && written.TryGetValue(id, out var old) && old.Peer.IsCurrent() &&
                context.Session.Selected?.Guild?.Id is { } mine && old.Peer.Session.Selected?.Guild?.Id == mine) return old.Peer;
            return null;
        }
    }

    void Project(ushort id, long selection)
    {
        var viewer = context.Session;
        bool Active() => context.Owner.IsCurrent && !context.Stop.IsCancellationRequested && viewer.Ready &&
            viewer.SelectionEpoch == selection && viewer.Phase == SessionPhase.Town && viewer.Selected is { } actor && actor.Id != id &&
            context.SharesTownScene?.Invoke(actor.Id, id) != true &&
            viewer.CurrentParty?.Invoke()?.Members.Any(m => m.Actor.Character.Id == id) != true;
        if (!Active()) return;
        if (Resolve(id, selection) is not { } peer)
        {
            context.Sender.PostScene((ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(id), "external_actor_leave",
                () => Active() && writtenEpoch == selection && written.ContainsKey(id) && Resolve(id, selection) is null,
                () => written.TryRemove(id, out _));
            return;
        }
        var identity = Display(peer);
        if (!peer.Session.DisplayMatches(identity)) return;
        peer = peer with { Identity = identity };
        long sourceEpoch = peer.Session.SelectionEpoch;
        var endpoint = peer.Session.PartyEndpoint;
        bool Current() => Active() && identity.Channel == context.Channel && peer.Session.SelectionEpoch == sourceEpoch &&
            peer.IsCurrent() && peer.Session.DisplayMatches(identity) && ReferenceEquals(Resolve(id, selection)?.Session, peer.Session);
        bool Known() => writtenEpoch == selection && written.TryGetValue(id, out var prior) &&
            ReferenceEquals(prior.Peer.Session, peer.Session) && prior.Epoch == sourceEpoch && prior.Peer.Identity.Appearance == identity.Appearance;
        context.Sender.PostScene((ushort)NotiPacketType.USERINFO,
            TownPackets.Actor(identity.Character, identity.PvpGrade, identity.Channel, adventureName: identity.AdventureName,
                premiumPcRoom: identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType,
                marriage: context.MarriageAppearance), "friend_actor", () => Current() && !Known(), () =>
            {
                lock (gate)
                {
                    if (epoch != selection) return;
                    writtenEpoch = selection;
                    var sentEndpoint = written.TryGetValue(id, out var prior) && prior.Epoch == sourceEpoch &&
                        ReferenceEquals(prior.Peer.Session, peer.Session) ? prior.Endpoint : null;
                    written[id] = (peer, sourceEpoch, sentEndpoint);
                }
            });
        if (endpoint is null) return;
        context.Sender.PostScene((ushort)NotiPacketType.USER_UDP_IP_PORT,
            PartyPackets.Endpoints([new(id, endpoint, peer.PeerAccount)], _ =>
                Game.Inventory.Services.StaminaRecoveryService.Percent(identity.Character.Inventory, DateTimeOffset.UtcNow)),
            "friend_endpoints", () => Current() && Known() && ReferenceEquals(endpoint, peer.Session.PartyEndpoint) &&
                written.TryGetValue(id, out var sent) && sent.Endpoint != endpoint, () =>
            {
                lock (gate) if (epoch == selection) written[id] = (peer, sourceEpoch, endpoint);
            });
    }
}
