using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class RaidChannelLandingTcpTests
{
    internal static async Task RunStreetPublicationAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        FiendwarRecoveryTests.RunDepartureFailure(Path.Combine(root, "street-fiendwar"), resources);
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "street-pump"), resources: resources);
        await KickAfterTakeoverAsync(fixture, resources, root);
        var repository = new CharacterRepository(fixture.Database);
        var owners = new AccountOwners();
        var towns = resources.Towns;
        var quests = RaidQuests.Concat(towns.SpecialChannelQuests.Values).ToHashSet();
        var timeout = TimeSpan.FromSeconds(5);
        int serial = 0;
        foreach (bool raid in new[] { true, false })
        foreach (bool afterArea in new[] { false, true })
        foreach (string action in new[] { "walk", "regroup", "travel", "reselect", "end" })
        {
            byte town = raid ? (byte)19 : (byte)67;
            string prefix = "street" + (++serial);
            using var leaderOwner = owners.Acquire(prefix + "a", () => { });
            using var owner = owners.Acquire(prefix + "b", () => { });
            var registry = new RaidRegistry();
            var parties = new PartyService(repository, inviteAntiEvil: _ => 0);
            var start = new AntonRaidStart(registry, parties, repository, towns, resources.ItemResources.EpicPieces);
            var projection = new TownProjection(towns, new CharacterStatComputer(resources.Characters), null, resources.ItemResources.EpicPieces);
            GameSession Make(AccountOwners.Lease lease)
            {
                CreateRaider(fixture, resources, lease.Account, account: lease.Account);
                var session = new GameSession(repository, towns, lease, entry: raid ? new(new(2,19),23,"[raid]") : new(new(2,41),54,"[evildom_war]"));
                session.CurrentParty = () => parties.Current(session);
                session.Select(0); session.MarkReady();
                return session;
            }
            var a = Make(leaderOwner); var b = Make(owner);
            // 仅种入真实候战位置；移除、保存、同区移动和发送均用生产入口。
            void Position(Location position) => typeof(GameSession).GetProperty(nameof(GameSession.Selected))!.SetValue(b,
                repository.Save(owner, b.Selected!, position, b.Selected!.Return));
            var waiting = towns.Spawn(new(town, 2, 0, 0), quests)!;
            Position(waiting);
            var caller = a.CaptureRaidActor(registry)!;
            var target = b.CaptureRaidActor(registry)!;
            if (raid)
                That(registry.Create(caller, 0, "old", "old"u8.ToArray(), 20) is not null && registry.Invite(caller, target, 0) is not null &&
                    registry.Respond(target, caller.Character, true).Accepted, "建立原攻坚团队");
            else That(parties.Invite(a, b, 1).Accepted && parties.Respond(b, caller.Character, 1, true).Accepted, "建立原普通队伍");

            using var stop = new CancellationTokenSource();
            using var stream = new MemoryStream();
            using var release = new ManualResetEventSlim();
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sent = new List<ushort>();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, op, _, _, _) =>
            {
                sent.Add(op);
                if (op == (afterArea ? 23 : 1278) && paused.TrySetResult() && !release.Wait(timeout))
                    throw new TimeoutException("street publication");
            });
            var context = new GameConnectionContext(new(serial, IPAddress.Loopback, stream, stop), owner, b, sender);
            b.PartyNoticeArrived = notice => PartyProjection.Notice(context, notice, projection);
            b.RaidNoticeArrived = (change, actor) => RaidProjection.Notice(context, change, actor, town: projection);
            try
            {
                if (!afterArea)
                {
                    sender.Post(1, 1278, [1], "hold_before_street");
                    await paused.Task.WaitAsync(timeout);
                }
                var seat = parties.Current(b)?.Members.Single(m => m.Slot == 1);
                var raidSeat = registry.Find(target)?.Members.Single(m => m.Actor == target);
                if (raid) registry.Publish(start.Leave(caller, target.Character, expectedMember: raidSeat)!);
                else parties.Publish(parties.Leave(a, 1, leaveWaitingRoom: true, expectedTarget: seat).Notices);
                var street = b.Selected!.Position;
                That(street.Area == 1 && repository.LoadCharacter(owner, 0).Position == street, "写泵恢复前已提交返街");
                await paused.Task.WaitAsync(timeout);
                switch (action)
                {
                    case "walk":
                        That(b.Move(new((ushort)(street.X + 1), street.Y, 5, 0, 0, 0)) && b.Selected.Position != street, "真实同区移动替换角色快照");
                        break;
                    case "regroup":
                        if (raid)
                        {
                            That(registry.Create(target, 0, "new", "new"u8.ToArray(), 20) is not null, "退团后立即建新团");
                            That(start.Leave(caller, target.Character, expectedMember: raidSeat) is null && registry.Find(target) is not null, "旧踢人不影响新团");
                        }
                        else
                        {
                            That(parties.Invite(a, b, 2).Accepted && parties.Respond(b, caller.Character, 2, true).Accepted, "退队后立即重入原槽");
                            That(!parties.Leave(a, 1, leaveWaitingRoom: true, expectedTarget: seat).Accepted && parties.Current(b) is not null,
                                "旧槽请求不影响新成员资格");
                        }
                        break;
                    case "travel": Position(waiting); Position(street); break;
                    case "reselect": b.ReturnToRoster(); b.Select(0); b.MarkReady(); break;
                    case "end": b.End(); break;
                }
            }
            finally { release.Set(); }
            await sender.DrainAsync().WaitAsync(timeout);
            ushort[] expected = action is "walk" or "regroup" ? [23, 24] : afterArea ? [23] : [];
            That(sent.Where(op => op is 23 or 24).SequenceEqual(expected) && !stop.IsCancellationRequested,
                $"{town} / after23={afterArea} / {action} 迁移按原代次写出：{string.Join(',', sent)}");
            if (action == "regroup" && !afterArea) That(!sent.Any(op => op is 9 or 10 or 665), "新队不收旧移除帧");
            b.PartyNoticeArrived = null; b.RaidNoticeArrived = null;
            if (action != "end") b.End();
            a.End();
        }
    }

    static async Task KickAfterTakeoverAsync(TcpTestFixture fixture, TcpTestResources resources, string root)
    {
        var owners = new AccountOwners();
        var registry = new RaidRegistry();
        var repository = new CharacterRepository(fixture.Database);
        var start = new AntonRaidStart(registry, new PartyService(repository), repository, resources.Towns, resources.ItemResources.EpicPieces);
        using var log = new ServerLog(Path.Combine(root, "kick-logs"));
        var commands = new GameCommandRegistry();
        new RaidHandler(log, RaidCatalog.Empty, registry, start: start).Register(commands);
        commands.Seal();
        RaidActor Login(AccountOwners.Lease lease)
        {
            var session = new GameSession(repository, resources.Towns, lease, entry: new(new(2, 19), 23, "[raid]"));
            session.Select(0); session.MarkReady();
            return session.CaptureRaidActor(registry)!;
        }
        using var a = owners.Acquire("kickleada", () => { });
        using var b = owners.Acquire("kickpeerb", () => { });
        CreateRaider(fixture, resources, a.Account, account: a.Account);
        CreateRaider(fixture, resources, b.Account, account: b.Account);
        var leader = Login(a); var old = Login(b);
        That(registry.Create(leader, 0, "kick", "kick"u8.ToArray(), 20) is not null && registry.Invite(leader, old, 0) is not null &&
            registry.Respond(old, leader.Character, true).Accepted, "接管前双方已在同一招募团");
        using var next = owners.Acquire(b.Account, () => { });
        var replacement = Login(next);
        var original = registry.Find(leader);
        That(!b.IsCurrent && replacement.Character == old.Character && original is { Started: null, Members.Length: 2 },
            "目标同角重登，旧租约失效但名册尚未清理");
        using var stop = new CancellationTokenSource();
        using var stream = new MemoryStream();
        await using var sender = new GameConnectionSender(a, stream, stop, 0, (_, _, _, _, _) => { });
        var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), a, leader.Session, sender);
        Task<CommandResult> Leave(ushort id) => commands.DispatchAsync(context, new Packet(1, 665, TcpPeer.Build(w => w.Write(id))));
        That(await Leave(old.Character) == CommandResult.Unhandled && ReferenceEquals(original, registry.Find(leader)) &&
            replacement.IsCurrent && registry.Find(replacement) is null && stream.Length == 0, "旧租约踢人普通拒绝，不移除、不追踢新会话");
        old.Session.End();
        That(await Leave(leader.Character) == CommandResult.Handled && stream.Length > 0 && leader.IsCurrent &&
            !stop.IsCancellationRequested && replacement.IsCurrent, "旧会话清理后团长连接仍能处理下一条665并写出应答");
        replacement.Session.End(); leader.Session.End();
    }
}
