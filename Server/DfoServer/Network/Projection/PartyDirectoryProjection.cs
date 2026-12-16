using System.Threading.Channels;
using DfoServer.Game;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;
using DfoServer.Network.Parsers;

namespace DfoServer.Network.Projection;

// 只保存本连接成功写出的列表基线；队伍及在线身份仍由PartyService和Session持有。
internal sealed class PartyDirectoryProjection : IAsyncDisposable
{
    readonly GameConnectionContext context;
    readonly PartyService parties;
    sealed record Location(DirectoryPlace Place, long Epoch);
    Location? location;
    readonly ServerLog log;
    readonly Channel<bool> pending = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    readonly CancellationTokenSource stop;
    readonly Task worker;
    readonly Dictionary<ushort, PartySnapshot> known = [];
    long version;
    long retriedVersion = -1; // 仅由单读者 worker 更新
    long selectionEpoch = -1;
    sealed record QueryState(PartyDirectoryQuery Query, long Epoch);
    QueryState? queryState;

    public PartyDirectoryProjection(GameConnectionContext context, PartyService parties, ServerLog log)
    {
        this.context = context; this.parties = parties; this.log = log;
        stop = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
        parties.WatchDirectory(context.Channel, Changed, true);
        worker = RunAsync();
    }
    void Changed(DirectoryChange change)
    {
        var viewer = Volatile.Read(ref location);
        if (viewer is null) return;
        if (change.Roster || !change.PanelOnly && (change.OldPlace == viewer.Place || change.NewPlace == viewer.Place) ||
            Volatile.Read(ref queryState)?.Epoch == viewer.Epoch) Request();
    }

    public void PresenceChanged()
    {
        var current = context.Session.CaptureDirectoryIdentity(townOnly: true);
        var prior = Interlocked.Exchange(ref location, current is null ? null : new Location(current.Place, current.Epoch));
        parties.DirectoryMoved(context.Session, prior?.Place, current?.Place);
        Request();
    }

    public void Request()
    {
        DirectoryMetrics.Add("notifications");
        Interlocked.Increment(ref version);
        pending.Writer.TryWrite(true);
    }
    public void Query(PartyDirectoryQuery query)
    {
        Volatile.Write(ref queryState, new(query, context.Session.SelectionEpoch));
        Request();
    }
    static DirectoryIdentity? Light(PartyMember member)
    {
        var snapshot = member.Actor.Session.CaptureDirectoryIdentity();
        return snapshot is not null && snapshot.Epoch == member.Actor.Epoch &&
            snapshot.CharacterId == member.Actor.Character.Id && member.IsCurrent() ? snapshot : null;
    }

    static PublicCharacterSnapshot? Full(PartyMember member)
    {
        DirectoryMetrics.Add("full");
        return member.Actor.Session.PublicCharacter(member.Actor.Character.Id);
    }

    async Task RunAsync()
    {
        try
        {
            await foreach (bool _ in pending.Reader.ReadAllAsync(stop.Token))
            {
                long requested = Volatile.Read(ref version);
                var session = context.Session;
                using var measure = DirectoryMetrics.Begin("directory");
                DirectoryMetrics.Add("runs");
                var identity = session.CaptureDirectoryIdentity(townOnly: true);
                if (identity is null) continue;
                if (selectionEpoch != identity.Epoch)
                {
                    known.Clear();
                    selectionEpoch = identity.Epoch;
                }
                var scene = identity.Place;
                long epoch = context.Sender.Epoch;
                var all = parties.DirectoryRows(scene.Channel, out int total);
                DirectoryMetrics.Add("global", total);
                DirectoryMetrics.Add("channel", all.Length);
                var own = all.FirstOrDefault(p => p.Members.Any(m => ReferenceEquals(m.Actor.Session, session) && m.IsCurrent()));
                // 本人的名册已由PartyProjection提交；列表不能发action3误删刚加入的队伍。
                if (own is not null) known.Remove(own.Id);
                bool Guard() => identity.IsCurrent() && session.Phase == SessionPhase.Town && context.Sender.Epoch == epoch &&
                    requested == Volatile.Read(ref version) && !stop.IsCancellationRequested;
                var active = Volatile.Read(ref queryState);
                if (active is not null && active.Epoch == identity.Epoch)
                {
                    // 单轮按成员引用复用；跨域是稳定的行过滤，不是整页发布失败。
                    var captured = new Dictionary<PartyMember, DirectoryIdentity>(ReferenceEqualityComparer.Instance);
                    bool unstable = false;
                    bool Eligible(PartySnapshot party)
                    {
                        var settings = party.Settings;
                        if (!settings.DirectoryVisible ||
                            !(settings.Kind == active.Query.Kind || active.Query.Kind == 6 && settings.Kind == 0) ||
                            active.Query.Recruiting && party.Members.Length >= settings.Capacity) return false;
                        foreach (var member in party.Members)
                        {
                            var target = Light(member);
                            if (target is null || !target.IsCurrent()) { unstable = true; return false; }
                            if (target.Place.Channel != scene.Channel || target.Place.Raid != scene.Raid) return false;
                            if (member.Slot == party.Leader && (!target.VisibleTo(identity, panel: true) ||
                                active.Query.Keyword.Length != 0 && !settings.Title.Contains(active.Query.Keyword, StringComparison.OrdinalIgnoreCase) &&
                                !target.Name.Contains(active.Query.Keyword, StringComparison.OrdinalIgnoreCase))) return false;
                            captured[member] = target;
                        }
                        if (parties.IsCurrent(party)) return true;
                        unstable = true;
                        return false;
                    }
                    bool SameRequest() => Guard() && ReferenceEquals(active, Volatile.Read(ref queryState));
                    bool Retry()
                    {
                        if (retriedVersion == requested || !SameRequest()) return false;
                        retriedVersion = requested;
                        return pending.Writer.TryWrite(true); // 不递增版本，不能复活迟到查询
                    }
                    var candidates = all.Where(Eligible).OrderBy(p => p.Id).ToArray();
                    if (unstable && Retry()) continue;
                    // 014636B0每次查询重置本地页槽为0；01463B54按包内序号绘制三页缓存。
                    DirectoryMetrics.Add("visible", candidates.Length);
                    var rows = candidates.Skip(active.Query.Page * 10).Take(30).ToArray();
                    var members = rows.SelectMany(p => p.Members).DistinctBy(m => m.Actor.Character.Id).ToArray();
                    var remote = members.Where(m => captured[m].Place != scene &&
                        (own is null || own.Members.All(x => x.Actor.Character.Id != m.Actor.Character.Id)))
                        .Select(Full).ToArray();
                    bool QueryGuard() => SameRequest() && rows.All(parties.IsCurrent) &&
                        members.All(m => captured[m].IsCurrent()) &&
                        remote.All(m => m is not null && m.Channel == scene.Channel && m.IsCurrent());
                    if (!QueryGuard()) { Retry(); continue; }
                    foreach (var member in remote)
                        // 异区目录补齐公开资料；本队成员已安装，不能借查询重建引用。
                        await context.Notify(NotiPacketType.USERINFO, TownPackets.Actor(member!.Character, member.PvpGrade, member.Channel,
                                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), member.AdventureName,
                                member.Phase == SessionPhase.Town ? ActorSceneState.Town : ActorSceneState.Dungeon,
                                member.PremiumPcRoom, returningAdventurerType: member.ReturningAdventurerType, marriage: context.MarriageAppearance), "party_directory_actor", QueryGuard);
                    bool published = false;
                    await context.Notify(NotiPacketType.PARTY_INFO, PartyPackets.Directory(scene.Channel.ServerIndex,
                        checked((byte)scene.Channel.Number), rows, candidates.Length), "party_directory_query",
                        () => published = QueryGuard());
                    if (!published) Retry();
                    continue;
                }
                var visible = new Dictionary<ushort, PartySnapshot>();
                if (own is null && !scene.Scene.IsRoom)
                    foreach (var party in all)
                    {
                        var leader = party.Members.Single(m => m.Slot == party.Leader);
                        if (party.Settings.DirectoryVisible && Light(leader) is { } target &&
                            target.VisibleTo(identity, panel: false) && parties.IsCurrent(party)) visible.Add(party.Id, party);
                    }
                DirectoryMetrics.Add("visible", visible.Count);
                async Task<bool> Send(PartySnapshot party, bool removed)
                {
                    // 名册提交可能先于Changed通知。旧查询不能因IsCurrent过滤掉旧快照，
                    // 就把仍在当前场景的新版队伍误判成删除；删除也要核对本轮观察到的版本。
                    var captured = removed ? all.FirstOrDefault(p => p.Id == party.Id) ??
                        parties.ForeignOccupant(scene.Channel, party.Id) : null;
                    DirectoryIdentity? captain = null;
                    if (!removed)
                        foreach (var member in party.Members)
                        {
                            var light = Light(member);
                            if (light is null || light.Place.Channel != scene.Channel || light.Place.Raid != scene.Raid) return false;
                            if (member.Slot == party.Leader)
                            {
                                if (!light.VisibleTo(identity, panel: false)) return false;
                                captain = light;
                            }
                            if (light.Place == scene) continue;
                            var target = Full(member);
                            if (target is null || !light.IsCurrent()) return false;
                            await context.Notify(NotiPacketType.USERINFO, TownPackets.Actor(target.Character, target.PvpGrade, target.Channel,
                                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(), target.AdventureName,
                                    target.Phase == SessionPhase.Town ? ActorSceneState.Town : ActorSceneState.Dungeon,
                                    target.PremiumPcRoom, returningAdventurerType: target.ReturningAdventurerType, marriage: context.MarriageAppearance), "party_directory_member_actor", () => Guard() && light.IsCurrent() && target.IsCurrent() && parties.IsCurrent(party));
                        }
                    bool writing = false;
                    await context.Notify(NotiPacketType.PARTY_INFO, PartyPackets.Information(party.Id,
                        scene.Channel.ServerIndex, checked((byte)scene.Channel.Number),
                        party.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray(), party.Leader, removed, party.Settings),
                        removed ? "party_directory_removed" : "party_directory_updated", () => writing = Guard() &&
                            (removed ? parties.CanRemoveDirectory(session, party.Id, captured)
                                : captain?.IsCurrent() == true && parties.IsCurrent(party)));
                    if (writing) DirectoryMetrics.Add("sent");
                    return writing;
                }
                foreach (var old in known.Values.Where(p => !visible.ContainsKey(p.Id)).ToArray())
                    if (await Send(old, true)) known.Remove(old.Id);
                foreach (var party in visible.Values)
                    if ((!known.TryGetValue(party.Id, out var previous) || !ReferenceEquals(previous, party)) && await Send(party, false))
                        known[party.Id] = party;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            if (!stop.IsCancellationRequested)
            {
                log.Write("party_directory_failed", new { Connection = context.Id, Message = error.Message });
                context.Disconnect();
            }
        }
    }
    public async ValueTask DisposeAsync()
    {
        parties.WatchDirectory(context.Channel, Changed, false);
        stop.Cancel();
        pending.Writer.TryComplete();
        await worker;
        stop.Dispose();
    }
}
