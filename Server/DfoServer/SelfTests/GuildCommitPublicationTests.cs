using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.Game.Session;
using DfoServer.Game.Social;
using DfoServer.Network.Builders;
using System.Reflection;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GuildCommitPublicationTests
{
    // 只注入一次观察者读取超时，仍由真实仓储解析关系并执行全部公会事务。
    public class ObserverProxy : DispatchProxy
    {
        internal ISocialStore Inner = null!;
        internal ushort Target;
        internal int Reads;
        internal Func<bool> Outside = null!;
        internal bool GateReleased;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(ISocialStore.SocialObservers) && args is [ushort id, _] && id == Target && ++Reads == 1)
            {
                GateReleased = Outside();
                throw new TimeoutException("observer query");
            }
            return method.Invoke(Inner, args);
        }
    }

    enum Fault { KickWrite, ApprovalTakeover, ListBusy }

    internal static async Task RunAsync(string root)
    {
        foreach (var fault in Enum.GetValues<Fault>()) await Verify(Path.Combine(root, $"guild-{fault}.db"), fault);
    }

    sealed class ApplicationStore(IGuildApplicationsStore store, bool busy) : IGuildApplicationsStore
    {
        public int Decisions, Lists;
        public GuildApplicationList ReadGuildApplications(GuildManagementIdentity actor)
        {
            Lists++;
            return busy ? throw new SqliteException("post-commit list busy", 5) : store.ReadGuildApplications(actor);
        }
        public GuildApplicationCommit DecideGuildApplication(GuildManagementIdentity actor, ushort targetId, byte region,
            bool approve, Func<long> now, int memberLimit)
        {
            Decisions++;
            return store.DecideGuildApplication(actor, targetId, region, approve, now, memberLimit);
        }
        public GuildSearchPage SearchGuilds(GuildSearchFilter filter) => throw new NotSupportedException();
        public GuildDirectoryEntry? FindApplicationGuild(string name) => throw new NotSupportedException();
        public GuildAccountDirectory ReadAccountGuildDirectory(AccountOwners.Lease owner, ushort selectedId, byte region) => throw new NotSupportedException();
        public GuildApplicationCommit ApplyToGuild(GuildManagementIdentity actor, string name, string message,
            byte region, Func<long> now, int memberLimit) => throw new NotSupportedException();
        public GuildApplicationCommit CancelGuildApplication(GuildManagementIdentity actor, uint guildId) => throw new NotSupportedException();
    }

    static async Task Verify(string path, Fault fault)
    {
        var repo = new CharacterRepository(path);
        var owners = new AccountOwners();
        using var master = owners.Acquire("commitmaster", () => { });
        using var viewer = owners.Acquire("commitviewer", () => { });
        using var target = owners.Acquire("committarget", () => { });
        var point = new Location(38, 1, 450, 234, 0);
        var towns = new TownCatalog([], point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
        var a = repo.Create(master, new("Master", point, point));
        var b = repo.Create(viewer, new("Viewer", point, point));
        var c = repo.Create(target, new("Target", point, point));
        bool kick = fault == Fault.KickWrite;
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var sql = db.CreateCommand();
            sql.CommandText = $"""
                INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix) VALUES(1,'TestGuild','test',{a.Id},1000);
                INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES(1,{a.Id},0,1000),(1,{b.Id},0,1000);
                """ + (kick ? $"INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES(1,{c.Id},4,1000);" : "");
            sql.ExecuteNonQuery();
        }
        var online = new OnlineSessionDirectory();
        var observers = DispatchProxy.Create<ISocialStore, ObserverProxy>();
        var probe = (ObserverProxy)observers;
        probe.Inner = repo;
        var social = new SocialService(observers, online);
        var actors = new GuildActorDirectory(online, social);
        using var invitations = new GuildInvitations();
        var management = new GuildManagementService(repo, online, invitations, new GuildPermitRegistry());
        var projection = new GuildManagementProjection(management, new(repo, online));
        var logs = Directory.CreateDirectory(path + "-logs");
        using var log = new ServerLog(logs.FullName);
        using var stop = new CancellationTokenSource(); using var active = new CancellationTokenSource();
        using var held = new GameSenderBudgetTests.HeldStream { FailWrite = kick };
        using var sink = new MemoryStream();
        await using var writer = new GameConnectionSender(master, held, stop, 0, (_, _, _, _, _) => { });
        List<string> frames = [];
        List<ushort> leaves = [];
        await using var other = new GameConnectionSender(viewer, sink, active, 0, (_, op, _, body, action) =>
        {
            frames.Add(action);
            if (op == 6) leaves.Add(BitConverter.ToUInt16(body.Span));
        });
        using var targetLife = new CancellationTokenSource();
        await using var third = new GameConnectionSender(target, Stream.Null, targetLife, 0, (_, _, _, _, _) => { });
        GameConnectionContext Open(AccountOwners.Lease lease, GameConnectionSender sender, CancellationTokenSource life)
        {
            var session = new GameSession(repo, towns, lease, entry: new(new(1, 1), 0, "test"));
            session.Select(0); session.MarkReady(); online.Register(lease, session);
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, sink, life), lease, session, sender, log: log)
                { GuildActors = actors };
            actors.Update(context);
            return context;
        }
        var caller = Open(master, writer, stop);
        var watch = Open(viewer, other, active);
        var peer = Open(target, third, targetLife);
        using var friend = owners.Acquire("commitfriend", () => { });
        repo.Create(friend, new("Friend", point, point));
        using var friendLife = new CancellationTokenSource();
        List<byte[]> updates = [];
        await using var friendWriter = new GameConnectionSender(friend, Stream.Null, friendLife, 0, (_, op, _, body, _) =>
        {
            if (op == 2) updates.Add(body.ToArray());
        });
        var contact = Open(friend, friendWriter, friendLife);
        contact.Session.SocialDisplayChanged = contact.ExternalActors.RecheckSource;
        contact.Session.SocialEndpointsArrived = contact.ExternalActors.Friends;
        That(repo.ChangeCharacterLink(contact.Session.CaptureSocialActor()!, c.Name, false, false, "", DateTimeOffset.UtcNow).Accepted,
            "目标与独立的非公会观察者建立好友关系");
        peer.Session.PublishSocialIdentity(c.Id);
        social.Initialize(contact.Session.CaptureSocialActor()!);
        await friendWriter.DrainAsync();
        That(updates.Count == 1, "好友已持有变更前的完整Actor");
        updates.Clear();
        probe.Target = c.Id;
        probe.Outside = () => caller.CommandGate.CurrentCount == 1;
        long epoch = peer.Session.GuildMembershipEpoch;
        int published = 0;
        foreach (var recipient in new[] { watch, peer }) recipient.Session.GuildManagementNoticeArrived = notice =>
        {
            if (caller.CommandGate.CurrentCount == 1) published++;
            projection.Post(recipient, notice);
        };
        actors.Update(watch, open: true);
        await other.DrainAsync(); frames.Clear();
        var store = new ApplicationStore(repo, fault == Fault.ListBusy);
        var commands = new GameCommandRegistry();
        new GuildManagementHandler(management).Register(commands);
        new GuildApplicationHandler(new(store, management), management, log).Register(commands);
        commands.Seal();
        if (!kick) That(repo.ApplyToGuild(peer.Session.CaptureGuildManagement()!, "TestGuild", "", 1,
            () => DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 300) is { Success: true, Joined: false }, "待审批申请真实落库");
        long revision = repo.ReadGuildManagement(viewer, b.Id)!.Revision;
        var request = kick ? new Packet(1, (ushort)CmdPacketType.REQ_GUILD_SECEDE, [1, 6, 0, 0, 0, .. "Target"u8]) :
            new Packet(1, (ushort)CmdPacketType.APPROVE_JOIN_GUILD, [.. BitConverter.GetBytes((uint)c.Id), 1]);
        var task = SqliteBusyRetry.ExecuteAsync(() => commands.DispatchAsync(caller, request), CancellationToken.None);
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool committed = (repo.ReadGuildManagement(target, c.Id) is null) == kick;
        using var replacement = fault == Fault.ApprovalTakeover ? owners.Acquire(master.Account, () => { }) : null;
        held.Release.SetResult();
        bool failed = false;
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { failed = true; }
        await other.DrainAsync(); await third.DrainAsync();
        That(committed && failed == (fault != Fault.ListBusy) && published == 2 && peer.Session.GuildMembershipEpoch == epoch + 1 &&
            (peer.Session.Selected!.Guild is null) == kick && watch.Session.Selected?.Guild?.MemberCount == (kick ? 2 : 3),
            $"{fault}：提交后仅一次门外广播更新目标及在线成员；committed={committed} failed={failed} delivered={published}");
        // 写失败的会长和被踢者都失效；以6正文逐个核对，不能把两个角色混成一个。
        That((kick ? leaves.Order().SequenceEqual(new[] { a.Id, c.Id }.Order()) :
                frames.Count(action => action == "friend_actor") == 1 && !leaves.Contains(c.Id)) &&
            (fault != Fault.ListBusy || store is { Decisions: 1, Lists: 1 }), $"{fault}：外部实体准确收敛且不重放审批：{string.Join(',', frames)}");
        await friendWriter.DrainAsync();
        log.Flush();
        using var stream = new FileStream(Path.Combine(logs.FullName, "server.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        That(probe is { Reads: 1, GateReleased: true } && caller.CommandGate.CurrentCount == 1 &&
            peer.ExternalActors.DisplayPending && updates.Count == 0 &&
            reader.ReadToEnd().Split('\n').Count(line => line.Contains("social_display_refresh_failed")) == 1,
            $"{fault}：好友查询单次失败独立留痕且保留待刷新责任，公会已收敛");
        actors.Update(peer);
        actors.Update(peer);
        await friendWriter.DrainAsync();
        var display = peer.Session.PublicCharacter(c.Id)!;
        That(!peer.ExternalActors.DisplayPending && probe.Reads == 2 && updates.Count == 1 &&
            repo.ReadGuildManagement(viewer, b.Id)!.Revision == revision + 1 && published == 2 && (kick || store.Decisions == 1),
            $"{fault}：下一次刷新仅补一次当前好友资料，未重放会籍变更或重复投递");
        Bytes(updates.Single(), TownPackets.Actor(display.Character, display.PvpGrade, display.Channel,
            adventureName: display.AdventureName), "外会好友得到已提交的新会籍正文");
    }
}
