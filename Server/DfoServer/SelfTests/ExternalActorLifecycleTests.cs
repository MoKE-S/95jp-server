using DfoServer.Game.Accounts;
using DfoServer.Game.Events;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Game.Social;
using DfoServer.GameWorld.Events;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class ExternalActorLifecycleTests
{
    internal static async Task RunAsync(CharacterRepository repo, TownCatalog towns, AccountOwners.Lease viewer,
        AccountOwners.Lease source, AdventurerBenefitCatalog benefits)
    {
        var online = new OnlineSessionDirectory();
        var social = new SocialService(repo, online);
        var actors = new GuildActorDirectory(online, social);
        var clock = new LukeRaidClockTests.Clock();
        var config = AdventurerBenefitConfiguration.Default;
        var settings = new Game.Settings.GameDebugSettings
        {
            AdventurerBenefits = new(benefits, config with { ReturningUntil = config.ReturningUntil.Add(source.Account,
                clock.GetUtcNow().ToUnixTimeSeconds() + 1) }, _ => { })
        };
        using var life = new CancellationTokenSource(); using var secondLife = new CancellationTokenSource();
        List<(ushort Op, byte[] Body)> frames = [];
        await using var writer = new GameConnectionSender(viewer, Stream.Null, life, 0,
            (_, op, _, body, _) => frames.Add((op, body.ToArray())));
        await using var second = new GameConnectionSender(source, Stream.Null, secondLife, 0, (_, _, _, _, _) => { });
        var presence = new TownPresence(towns);
        GameConnectionContext Open(AccountOwners.Lease owner, GameConnectionSender sender, CancellationTokenSource stop)
        {
            var session = new GameSession(repo, towns, owner, entry: new(new(1, 1), 0, "test"), timeProvider: clock, debugSettings: settings);
            session.Select(0); session.MarkReady(); online.Register(owner, session);
            session.SetPartyEndpoint(new(0, 0, 0, 32000, 512));
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, Stream.Null, stop), owner, session, sender)
                { GuildActors = actors, SharesTownScene = presence.SharesScene };
            sender.TownActorSelection = () => session.SelectionEpoch;
            sender.CaptureTownDeparture = context.ExternalActors.CaptureDeparture;
            sender.CaptureTownPreserve = context.ExternalActors.CapturePreserve;
            sender.TownActorPreserved = context.ExternalActors.TownPreserved;
            session.SocialDisplayChanged = context.ExternalActors.RecheckSource;
            return context;
        }
        var a = Open(viewer, writer, life); var b = Open(source, second, secondLife);
        ushort id = b.Session.Selected!.Id;
        void Guild(GameConnectionContext peer, uint guild, string name)
        {
            peer.Session.InstallGuildMembership(peer.Session.Selected!.Id, new(guild, name, 1, 2, "Master", "", 0, 0));
            actors.Update(peer);
        }
        async Task Check(params ushort[] expected)
        {
            // USER_AREA 写后移交会在第一道屏障之后投递端点。
            await writer.DrainAsync(); await writer.DrainAsync();
            That(frames.Select(f => f.Op).SequenceEqual(expected),
                $"外部实体帧序列：期望 {string.Join(',',expected)}，实收 {string.Join(',',frames.Select(f => f.Op))}");
            if (expected.Contains((ushort)2))
            {
                var identity = b.Session.PublicCharacter(id)!;
                Bytes(frames.Single(f => f.Op == 2).Body, TownPackets.Actor(identity.Character, identity.PvpGrade,
                    identity.Channel, adventureName: identity.AdventureName, returningAdventurerType: identity.ReturningAdventurerType),
                    "外部2全文匹配当前公会及回归标志");
            }
            frames.Clear();
        }
        Guild(b, 11, "Former");
        var expired = b.Session.SocialIdentity!;
        clock.Advance(1);
        That(!expired.IsCurrent() && expired.Online(), "到期变更展示但保留选角身份");
        SocialView? view = null;
        a.Session.SocialNoticeArrived = row => view = row;
        a.Session.SocialEndpointsArrived = a.ExternalActors.Friends;
        async Task Login()
        {
            var actor = a.Session.CaptureSocialActor()!;
            social.Initialize(actor);
            That(view!.Characters.Any(row => row.Link.Person.Id == id && row.Online), "在线好友不能被过期展示误判为离线");
            a.ExternalActors.RefreshStaleFriends(actor.Epoch);
            await Check(2, 11);
        }
        await Login();
        Guild(b, 11, "Renamed"); await Check(2);
        Guild(b, 12, "NewGuild"); await Check(2);
        actors.Update(b); await Check();
        a.Session.ReturnToRoster(); actors.Update(a);
        That(a.ExternalActors.ReferenceCount == 0 && !a.ExternalActors.Subscribed, "回选角释放好友和已写出引用");
        a.Session.Select(0); a.Session.MarkReady();
        await Login();
        That(b.Session.RefreshGuildManagement(repo, 12) is { State: null }, "在线退会后安装真实无会籍状态");
        actors.Update(b); await Check(2);
        a.Session.ReturnToRoster(); actors.Update(a); a.Session.Select(0); a.Session.MarkReady();
        await Login();
        a.Session.ReturnToRoster(); actors.Update(a); a.Session.Select(0); a.Session.MarkReady();
        Guild(a, 21, "Shared"); Guild(b, 21, "Shared");
        presence.Join(viewer, writer, a.Session.Selected!, a.Channel);
        presence.Join(source, second, b.Session.Selected!, b.Channel);
        await writer.DrainAsync();
        That(presence.SharesScene(a.Session.Selected!.Id, id) && frames.Count(f => f.Op == 2) == 1, "同屏真实安装一次Actor");
        frames.Clear(); actors.Update(a, open: true); await Check();
        var destination = b.Session.Selected! with { Position = new(2, 0, 10, 10) };
        presence.Remove(second, destinationArea: TownPackets.Position(destination, true));
        await second.ClearScene(SceneActorClear.Preserve);
        presence.Join(source, second, destination, b.Channel);
        That(!presence.SharesScene(a.Session.Selected.Id, id), "源已进入异区，观察者保持原场景");
        await Check((ushort)NotiPacketType.USER_AREA, 11);
        Guild(b, 22, "Other"); await Check(6);
        Guild(b, 21, "Shared"); await Check(2, 11);
        var roster = new PartySnapshot(3, [new(a.Session.CaptureSocialActor()!, a.Session.PublicCharacter(a.Session.Selected.Id)!, 0),
            new(b.Session.CaptureSocialActor()!, b.Session.PublicCharacter(id)!, 1)], 0, 1);
        a.Session.CurrentParty = () => roster;
        Guild(b, 22, "Other"); await Check();
        a.Session.CurrentParty = null; a.ExternalActors.Refresh(); await Check(6);
        presence.Remove(second, destinationArea: TownPackets.Position(b.Session.Selected!, true));
        presence.Join(source, second, b.Session.Selected!, b.Channel);
        Guild(b, 21, "Shared");
        await writer.DrainAsync(); frames.Clear();
        // 让下线抢在 USER_AREA 写成之前，原城镇观察者不再发任何命令。
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.TryPost(0, 9999, [], "barrier", afterWritten: () =>
        {
            blocked.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        });
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        presence.Remove(second, destinationArea: TownPackets.Position(b.Session.Selected!, true));
        online.Remove(source.Account, b.Session);
        actors.Update(b, closing: true);
        b.Session.ReturnToRoster();
        release.Set();
        await Check(9999, (ushort)NotiPacketType.USER_AREA, 6);
        actors.Update(a, closing: true);
        That(a.ExternalActors.ReferenceCount == 0 && !a.ExternalActors.Subscribed, "关闭移除目录订阅、关系与写出基线");
        presence.Remove(writer);
        await LateWrites(repo, towns, viewer, source);
        foreach (var scenario in new[] { "offline", "kicked", "party", "reselect" })
            await ViewerDeparture(scenario);

        async Task ViewerDeparture(string scenario)
        {
            var viewerContext = Open(viewer, writer, life);
            var remote = Open(source, second, secondLife);
            var current = viewerContext.Session;
            var other = remote.Session;
            Guild(viewerContext, 31, "Origin"); Guild(remote, 31, "Origin");
            presence.Join(viewer, writer, current.Selected!, viewerContext.Channel);
            presence.Join(source, second, other.Selected!, remote.Channel);
            await writer.DrainAsync();
            That(frames.Count(f => f.Op == 2) == 1 && presence.SharesScene(current.Selected!.Id, id), "反向切区前已同屏");
            frames.Clear(); actors.Update(viewerContext, open: true); await Check();
            using var resume = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            writer.TryPost(0, 9998, [], "viewer_barrier", afterWritten: () =>
            {
                entered.SetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task clearing;
            try
            {
                var next = current.Selected! with { Position = new(2, 0, 10, 10) };
                presence.Remove(writer, destinationArea: TownPackets.Position(next, true));
                clearing = writer.ClearScene(SceneActorClear.Preserve);
                if (scenario == "party")
                {
                    var party = new PartySnapshot(5, [new(current.CaptureSocialActor()!, current.PublicCharacter(next.Id)!, 0),
                        new(other.CaptureSocialActor()!, other.PublicCharacter(id)!, 1)], 0, 1);
                    current.CurrentParty = () => party;
                }
                if (scenario == "offline")
                {
                    online.Remove(source.Account, other); actors.Update(remote, closing: true); other.ReturnToRoster();
                }
                else
                {
                    That(other.RefreshGuildManagement(repo, 31) is { State: null }, "排队期间目标已无会籍");
                    actors.Update(remote);
                }
                if (scenario == "reselect")
                {
                    current.ReturnToRoster(); actors.Update(viewerContext); current.Select(1); current.MarkReady();
                }
            }
            finally { resume.Set(); }
            await clearing.WaitAsync(TimeSpan.FromSeconds(5));
            await writer.DrainAsync();
            if (scenario is "party" or "reselect")
            {
                await Check(9998);
                if (scenario == "party") { current.CurrentParty = null; viewerContext.ExternalActors.Refresh(); await Check(6); }
            }
            else
            {
                That(frames is [(9998, _), (6, var body)] && BitConverter.ToUInt16(body) == id,
                    $"{scenario}：本人跨区后只删原角色一次，不重复发2或恢复旧端点");
                frames.Clear();
            }
            That(viewerContext.ExternalActors.ReferenceCount == 0, "关联全部解除后无旧角色引用");
            presence.Remove(second); actors.Update(remote, closing: true); actors.Update(viewerContext, closing: true);
            await second.ClearScene(); await writer.DrainAsync();
        }
    }

    static async Task LateWrites(CharacterRepository repo, TownCatalog towns, AccountOwners.Lease viewer, AccountOwners.Lease source)
    {
        foreach (bool close in new[] { false, true })
        {
            var session = new GameSession(repo, towns, viewer); session.Select(0); session.MarkReady();
            var peer = new GameSession(repo, towns, source); peer.Select(0); peer.MarkReady();
            using var life = new CancellationTokenSource(); using var stream = new GameSenderBudgetTests.HeldStream();
            List<ushort> sent = [];
            await using var sender = new GameConnectionSender(viewer, stream, life, 0, (_, op, _, _, _) => sent.Add(op));
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, life), viewer, session, sender);
            var snapshot = peer.PublicCharacter(peer.Selected!.Id)!;
            context.ExternalActors.Friends([new(peer, snapshot, null, 0, snapshot.Online)], () => true, true);
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var id = session.Selected!.Id; var epoch = session.SelectionEpoch; var phase = session.Phase;
            bool Guard() => session.EntryRejectionCurrent(id, epoch, phase, null);
            That(Guard(), "原拒入凭据有效");
            sender.Post(1, 16, [0, 9, 0, 0], "held_rejection", Guard);
            sender.Post(0, 1709, [0], "held_notice", Guard);
            if (close) context.ExternalActors.Close();
            session.ReturnToRoster();
            if (!close) context.ExternalActors.ResetSelection();
            session.Select(1); session.MarkReady();
            stream.Release.SetResult(); await sender.DrainAsync();
            That(sent.SequenceEqual<ushort>([2]) && context.ExternalActors.ReferenceCount == 0,
                "在途2写后不能复活旧引用，切角后旧16/1709不写出");
        }
    }
}
