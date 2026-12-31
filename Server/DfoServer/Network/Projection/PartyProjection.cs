using DfoServer.Game.Party;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;
using DfoServer.Network.Relay;

namespace DfoServer.Network.Projection;

internal static class PartyProjection
{
    static Func<ushort, byte> Stamina(PartySnapshot party)
    {
        var now = DateTimeOffset.UtcNow;
        return id =>
        {
            var actor = party.Members.Single(m => m.Actor.Character.Id == id).Actor;
            return actor.Session is { Phase: SessionPhase.Town, Selected: { } c } && actor.IsCurrent() && c.Id == id
                ? StaminaRecoveryService.Percent(c.Inventory, now) : (byte)100;
        };
    }

    internal static byte[] Realtime(PartySnapshot? party) => party is null ? PartyPackets.Realtime([]) :
        PartyPackets.Realtime(party.Members.Select(m => (m.Actor.Character.Id, m.Slot)).ToArray(), Stamina(party));

    internal static byte[]? EndpointsFor(GameConnectionContext context, PartySnapshot party,
        out Action? written, out Func<bool>? current)
    {
        written = null;
        current = null;
        PartyEndpointRow[]? rows = party.Members.Where(member => member.Actor.Session.PartyEndpoint is not null)
            .Select(member => new PartyEndpointRow(member.Actor.Character.Id, member.Actor.Session.PartyEndpoint!,
                member.Actor.Session.PeerAccount)).ToArray();
        if (context.PartyRelay is { } relay)
            rows = relay.RewriteParty(party.Id, party.Revision, context.Session, party.Members.Select(m =>
                new UdpRelayMemberIdentity(m.Actor.Session, m.Actor.Character.Id, m.Actor.Epoch)).ToArray(), rows, out written, out current);
        return rows is null ? null : PartyPackets.Endpoints(rows, Stamina(party));
    }

    internal static GameConnectionSender.BatchFrame[] RosterFrames(byte[] endpoints, byte[] roster, string before, string middle,
        string after, Action? written, Action? completed = null, Action? rosterWritten = null) =>
    [
        new(0, (ushort)NotiPacketType.USER_UDP_IP_PORT, endpoints, before, AfterWritten: written),
        new(0, (ushort)NotiPacketType.PARTY_INFO, roster, middle, AfterWritten: rosterWritten),
        new(0, (ushort)NotiPacketType.USER_UDP_IP_PORT, endpoints, after, AfterWritten: completed is null ? written : () =>
        {
            written?.Invoke();
            completed();
        })
    ];

    internal static void PostRelayHint(GameConnectionContext context, PartySnapshot? party, Func<bool> current, bool returning = false)
    {
        var session = context.Session;
        if (session.Phase != SessionPhase.Town || context.PartyRelay is not { } relay) return;
        long visit = session.TownVisit;
        long membership = session.PartyMembershipVersion;
        if (party is not null && !party.Members.Any(m => m.Slot == party.Leader && ReferenceEquals(m.Actor.Session, session))) return;
        var candidate = returning ? relay.ReturnHint(session, session.SelectionEpoch, visit, party?.Id, membership) : null;
        if (candidate is null && party is not null)
            candidate = relay.AutoHint(party.Id, session);
        if (candidate is not { } hint) return;
        context.Sender.TryPost(0, (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE,
            ServerNoticePackets.Chat("检测到队伍内直连不稳定。重新组队后可尝试 UDP 中继。"), "party_relay_auto_hint",
            () => current() && session.Phase == SessionPhase.Town && session.TownVisit == visit &&
                session.PartyMembershipVersion == membership && (party is null || context.PartyPublished?.Invoke(party) != false) &&
                hint.Current(), afterWritten: hint.Written);
    }

    // 名册本身是业务通知。展示过期不能取消成员/队长更新；写后仅唤醒本连接补发最新增量。
    internal static void RepairPanel(GameConnectionContext context, PartySnapshot party, PartyPanel? panel)
    {
        if (PartyPanel.Contract(context.Session.ChannelEntry?.Type).Type != 0 && context.Owner.IsCurrent &&
            context.PartyPublished?.Invoke(party) == true && panel?.IsCurrent(party) != true)
            context.Session.RequestPartyPanel();
    }

    // 每个连接只向自己的队列发布；GM/退票/用券改变单个成员时，另唤醒同队连接。
    internal static void RefreshPanel(GameConnectionContext context, bool wakePeers = false)
    {
        var session = context.Session;
        if (PartyPanel.Contract(session.ChannelEntry?.Type).Type == 0 || session.CurrentParty?.Invoke() is not { } party) return;
        if (wakePeers)
            foreach (var member in party.Members)
                if (member.IsCurrent() && !ReferenceEquals(member.Actor.Session, session)) member.Actor.Session.RequestPartyPanel();
        long epoch = session.SelectionEpoch;
        var panel = PartyPanel.Capture(party);
        // 捕获中途跨日/切换版本时只重取一次，退队或代次已失效不重读。
        if (panel is null && context.PartyPublished?.Invoke(party) == true && party.Members.All(m => m.IsCurrent()))
            panel = PartyPanel.Capture(party);
        if (panel is null) return;
        var channel = context.Channel;
        var body = PartyPackets.Members(party.Id, channel.ServerIndex, checked((byte)channel.Number),
            party.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray(), party.Leader, party.Settings, panel);
        bool Current()
        {
            if (!context.Owner.IsCurrent || session.SelectionEpoch != epoch || context.PartyPublished?.Invoke(party) != true) return false;
            if (panel.IsCurrent(party)) return true;
            if (party.Members.All(m => m.IsCurrent())) session.RequestPartyPanel();
            return false;
        }
        context.Sender.TryPost(0, (ushort)NotiPacketType.PARTY_INFO, body, "party_panel_refresh", Current,
            afterWritten: () => RepairPanel(context, party, panel));
    }

    public static void Notice(GameConnectionContext context, PartyNotice notice, TownProjection? town = null)
    {
        PublicCharacterSnapshot? Profile(PartyMember member) => notice.RoundProfile is { } capture
            ? capture(member) : member.Actor.Session.PublicCharacter(member.Actor.Character.Id);
        bool Guard() => notice.Recipient.Actor.IsCurrent() && (notice.Guard?.Invoke() ?? true);
        void Post(NotiPacketType opcode, byte[] body, string action) => context.Sender.Post(0, (ushort)opcode, body, action, Guard);
        byte[] ActorBody(PublicCharacterSnapshot identity) =>
            TownPackets.Actor(identity.Character, identity.PvpGrade, identity.Channel, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), identity.AdventureName,
                identity.Phase is SessionPhase.Dungeon or SessionPhase.Settlement ? ActorSceneState.Dungeon : ActorSceneState.Town,
                identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType, marriage: context.MarriageAppearance);
        void Actor(PublicCharacterSnapshot identity) => Post(NotiPacketType.USERINFO, ActorBody(identity), "party_actor");
        if (notice.Kind == PartyNoticeKind.SettlementCard && notice.Dungeon is { } dungeon)
        {
            if (context.Stop.IsCancellationRequested || context.PartyCardScene is not { } scene ||
                !ReferenceEquals(scene.Instance, dungeon) || !ReferenceEquals(context.Session.PartyDungeon, dungeon)) return;
            IReadOnlyList<DfoServer.Game.Dungeons.DungeonCardView?> cards = notice.CardEvent.IsDefault
                ? dungeon.CardSnapshot() : notice.CardEvent;
            var own = cards[scene.Receipt.PartySlot] ?? new DfoServer.Game.Dungeons.DungeonCardView(null, false, null) { Slot = scene.Receipt.PartySlot };
            bool Current() => Guard() && !context.Stop.IsCancellationRequested &&
                ReferenceEquals(context.Session.PartyDungeon, dungeon) && context.Session.CanPublishPartyCards(scene.Receipt) &&
                (notice.CardEvent.IsDefault ? dungeon.IsCardSnapshotCurrent(cards) : dungeon.CanPublishCardSnapshot(cards));
            context.Sender.Post(1, (ushort)CmdPacketType.SELECT_CARD,
                DungeonSettlementPackets.CardSelected(own, cards), "party_card_selected", Current);
            return;
        }
        if (notice.Kind == PartyNoticeKind.Refused)
        {
            context.Sender.Post(1, (ushort)CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(133), "party_refused", Guard);
            return;
        }
        if (notice.Kind is PartyNoticeKind.Invite or PartyNoticeKind.Accepted && notice.Peer is { } peer)
        {
            PartyInviteDisplay? display = notice.Kind == PartyNoticeKind.Invite
                ? notice.InviteDisplay ?? throw new InvalidOperationException("组队邀请缺少显示资料") : null;
            Actor(peer.Identity);
            Post(notice.Kind == PartyNoticeKind.Invite ? NotiPacketType.REQUEST_PEER : NotiPacketType.RESPONSE_PEER,
                PartyPackets.Peer(peer.Actor.Character.Id, 0, notice.PeerId, display), "party_peer");
        }
        else if (notice.Party is { } party)
        {
            var channel = party.Members[0].Identity.Channel;
            var members = party.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray();
            PartyPanel? captured = null;
            PartyPanel? Panel() => captured = notice.RoundPanel is { } round ? round(party) : PartyPanel.Capture(party);
            bool stale = false;
            bool RosterCurrent()
            {
                if (!Guard()) return false;
                // 业务名册的准入只取决于原守卫。过期展示记账，实际写出后再排补刷，不能抢到名册前面。
                if (captured is not null && !captured.IsCurrent(party)) stale = true;
                return true;
            }
            void Repair() => RepairPanel(context, party, stale ? null : captured);
            void PostRoster(byte[] body, string action, Func<bool>? extra = null) =>
                context.Sender.TryPost(0, (ushort)NotiPacketType.PARTY_INFO, body, action,
                    () => (extra?.Invoke() ?? true) && RosterCurrent(), afterWritten: Repair);
            byte[] Information(bool removed = false) => PartyPackets.Information(party.Id, channel.ServerIndex,
                checked((byte)channel.Number), members, party.Leader, removed, party.Settings, removed ? null : Panel());
            void EndpointsWritten(byte[] body, Action? written)
            {
                written?.Invoke();
                if (ReferenceEquals(context.WrittenPartyRoster?.Members, party.Members))
                    context.WrittenPartyRoster = new(party.Members, body);
            }
            if (notice.Kind == PartyNoticeKind.FrameChanged && notice.Peer is { } changed)
            {
                // 仓库回执不更新Data+488；先安装变化者，再由名册消费者重绘边框。
                // 不重发完整Player、血蓝、端点或主机，避免干扰正在进行的战斗与面板。
                // 远端慢队列不能因源角色移动或无关库存revision而吞掉唯一刷新；出队时读取最新不可变角色。
                bool actorPrepared = false;
                byte[]? PrepareActor()
                {
                    if (changed.Actor.Session.Selected is not { } current || current.Id != changed.Identity.Character.Id) return null;
                    var body = TownPackets.Actor(current, changed.Identity.PvpGrade, changed.Identity.Channel,
                            adventureName: changed.Identity.AdventureName,
                            sceneState: changed.Identity.Phase is SessionPhase.Dungeon or SessionPhase.Settlement
                                ? ActorSceneState.Dungeon : ActorSceneState.Town, premiumPcRoom: changed.Identity.PremiumPcRoom, returningAdventurerType: changed.Actor.Session.ReturningAdventurerType, marriage: context.MarriageAppearance);
                    actorPrepared = true;
                    return body;
                }
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.USERINFO, 65520, PrepareActor,
                    "party_frame_actor", Guard, allowShorter: true);
                PostRoster(PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings, Panel()), "party_frame_members", () => actorPrepared);
                return;
            }
            if (notice.Kind == PartyNoticeKind.SceneChanged)
            {
                foreach (var member in party.Members)
                {
                    ushort id = member.Actor.Character.Id;
                    ushort recipient = notice.Recipient.Actor.Character.Id;
                    if (id == recipient || context.SharesTownScene?.Invoke(recipient, id) == true ||
                        Profile(member) is not { } identity) continue;
                    context.Sender.Post(0, (ushort)NotiPacketType.USERINFO, ActorBody(identity), "party_scene_actor",
                        () => Guard() && identity.IsCurrent() && context.SharesTownScene?.Invoke(recipient, id) != true);
                }
                // 只恢复切区者的队伍栏；重复Actor会替换客户端成员引用并触发入队音效。
                PostRoster(Information(), "party_scene_info");
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO, Realtime(party), "party_scene_realtime");
                PostRelayHint(context, party, Guard);
                return;
            }
            if (notice.Kind == PartyNoticeKind.LeaderChanged)
            {
                var leaderEndpoints = EndpointsFor(context, party, out var endpointsWritten, out var endpointsCurrent);
                var published = context.WrittenPartyRoster;
                if (published is null || !ReferenceEquals(published.Members, party.Members))
                {
                    if (leaderEndpoints is null) return;
                    List<GameConnectionSender.BatchFrame> frames = [];
                    foreach (var member in party.Members)
                        if (Profile(member) is { } identity)
                            frames.Add(new(0, (ushort)NotiPacketType.USERINFO, ActorBody(identity), "party_actor"));
                    frames.AddRange(RosterFrames(leaderEndpoints, Information(), "party_endpoints", "party_info",
                        "party_endpoints_after_roster", endpointsWritten, () => context.WrittenPartyRoster = new(party.Members, leaderEndpoints), Repair));
                    frames.Add(new(0, (ushort)NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_host"));
                    frames.Add(new(0, (ushort)NotiPacketType.PARTY_MEMBER_REALTIME_INFO, Realtime(party), "party_leader_realtime"));
                    // 旧批次失效时接管首次发布，队友 Actor 须先于完整名册安装。
                    context.Sender.PostBatch(frames, Guard, () => RosterCurrent() && (endpointsCurrent?.Invoke() ?? true), recoverExpiredScope: true);
                    return;
                }
                if (leaderEndpoints is not null)
                    context.Sender.TryPost(0, (ushort)NotiPacketType.USER_UDP_IP_PORT, leaderEndpoints, "party_leader_endpoints",
                        () => Guard() && (endpointsCurrent?.Invoke() ?? true) && context.WrittenPartyRoster is { } latest &&
                            ReferenceEquals(latest.Members, party.Members) && !PartyPackets.SameRoutes(latest.Endpoints, leaderEndpoints),
                        afterWritten: () => EndpointsWritten(leaderEndpoints, endpointsWritten));
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_host");
                PostRoster(PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings, Panel()), "party_leader_info");
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO, Realtime(party), "party_leader_realtime");
                return;
            }
            if (notice.Kind == PartyNoticeKind.Updated && notice.Recipient.Actor.Session.PartyDungeon is not null)
            {
                // 副本中离队只更新名册，不能重建幸存者Actor或用城镇虚弱值覆盖战斗血蓝。
                PostRoster(PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings, Panel()), "party_dungeon_members");
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_dungeon_members_host");
                return;
            }
            if (notice.Kind == PartyNoticeKind.Updated)
            {
                if (context.Session.Selected?.Position is { Town: 67 or 124, Area: 2 } && Guard()) town?.RefreshPartyScope(context);
                foreach (var member in party.Members)
                    if (Profile(member) is { } current) Actor(current);
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
                    Realtime(party), "party_realtime");
            }
            byte[]? endpoints = null;
            Action? written = null;
            Func<bool>? rosterCurrent = null;
            if (notice.Kind is PartyNoticeKind.Updated or PartyNoticeKind.Endpoints)
            {
                endpoints = EndpointsFor(context, party, out written, out rosterCurrent);
                if (endpoints is null) return;
                if (notice.Kind == PartyNoticeKind.Endpoints)
                    context.Sender.TryPost(0, (ushort)NotiPacketType.USER_UDP_IP_PORT, endpoints, "party_endpoints",
                        () => Guard() && (rosterCurrent?.Invoke() ?? true), afterWritten: () => EndpointsWritten(endpoints, written));
            }
            if (notice.Kind == PartyNoticeKind.Endpoints) return;
            // 原生WALKOUT先按旧槽查Actor；清名册后再通知会静默。两帧共用原接收者守卫。
            if (notice.Kind == PartyNoticeKind.Removed && notice.RemovalReason == PartyRemovalReason.Kicked)
                Post(NotiPacketType.WALKOUT, PartyPackets.Kicked(notice.Recipient.Slot), "party_kicked");
            var roster = Information(notice.Kind == PartyNoticeKind.Removed);
            if (endpoints is not null)
                context.Sender.PostBatch(RosterFrames(endpoints, roster, "party_endpoints", "party_info",
                    "party_endpoints_after_roster", written, () => context.WrittenPartyRoster = new(party.Members, endpoints), Repair),
                    Guard, () => RosterCurrent() && (rosterCurrent?.Invoke() ?? true), recoverExpiredScope: true);
            else if (notice.Kind == PartyNoticeKind.Removed)
                Post(NotiPacketType.PARTY_INFO, roster, "party_info");
            else PostRoster(roster, "party_info");
            if (notice.TownReturn is { } returned) town?.QueueStreetArrival(context, returned);
            if (notice.Kind == PartyNoticeKind.Updated)
            {
                // 成员增减后的名册可替换成员对象，端点和血条必须安装到最终对象。
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
                    Realtime(party), "party_realtime_after_roster");
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_host");
            }
        }
    }
}
