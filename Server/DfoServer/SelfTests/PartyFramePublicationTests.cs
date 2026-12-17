using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using DfoServer.GameWorld.Items;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

internal static class PartyFramePublicationTests
{
    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-party-frame-" + Guid.NewGuid().ToString("N"));
        try
        {
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("party.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) },
                point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var owners = new AccountOwners();
            using var sourceOwner = owners.Acquire("frame-source", () => { });
            using var targetOwner = owners.Acquire("frame-target", () => { });
            repository.Create(sourceOwner, new("FrameSource", point, point)
            {
                Inventory = new([new(0, new(InventoryListType.Equipment, 12), new(31440, ItemKind.Equipment, 1))])
            });
            repository.Create(targetOwner, new("FrameTarget", point, point));
            var source = new GameSession(repository, towns, sourceOwner);
            var target = new GameSession(repository, towns, targetOwner);
            source.Select(0); source.MarkReady(); target.Select(0); target.MarkReady();
            var granted = source.PlanAndCommitInventory(character => new(true, 0,
                new(character.Inventory, character.Inventory with
                {
                    Skins = SkinStorageState.Empty with { PartyFrames = [new(420000001, 0)], SelectedPartyFrame = 420000001 }
                }, "frame_test_grant", new(character, null))));
            TestCheck.That(granted.Accepted, "延迟边框夹具通过创建后的库存事务取得所有权");
            var parties = new PartyService(repository, inviteAntiEvil: _ => 0);
            TestCheck.That(parties.Invite(source, target, 1).Accepted &&
                parties.Respond(target, source.Selected!.Id, 2, true).Accepted, "延迟边框回归使用真实双人队伍");
            using var stop = new CancellationTokenSource();
            using var stream = new GameSenderBudgetTests.HeldStream();
            await using var sender = new GameConnectionSender(targetOwner, stream, stop, 0, (_, _, _, _, _) => { });
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, stop), targetOwner, target, sender);
            var held = sender.Send(0, 2, [1], "held");
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var identity = source.PublicCharacter(source.Selected!.Id)!;
            var notice = parties.FrameChanged(source, identity).Single(n => ReferenceEquals(n.Recipient.Actor.Session, target));
            PartyProjection.Notice(context, notice);
            source.Move(new(11, 10, 0, 0, 0, 0));
            var result = source.PlanAndCommitInventory(character => new(true, 0,
                new(character.Inventory, character.Inventory with { Items = [] }, "frame_test_remove_weapon", new(character, null))));
            TestCheck.That(result.Accepted && notice.Guard!(), "源移动及无关装备revision不丢弃已提交的边框刷新");
            stream.Release.TrySetResult();
            await held; await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            TestCheck.That(stream.Frames.Count == 3 && sender.PendingBytes == 0, "慢队友恢复后依次收到当前Actor与名册，预算全部释放");
            TestCheck.Bytes(stream.Frames[1], GameFrame.Build(0, 2, 1, TownPackets.Actor(source.Selected!, identity.PvpGrade,
                identity.Channel, adventureName: identity.AdventureName, premiumPcRoom: identity.PremiumPcRoom)),
                "出队使用最新完整Actor，变长装备数组不回滚为选择边框时的旧装备");
            var party = notice.Party!;
            TestCheck.Bytes(stream.Frames[2], GameFrame.Build(0, 9, 2, PartyPackets.Members(party.Id, 0, 0,
                party.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray(), party.Leader, party.Settings)),
                "边框重绘名册保持同队原槽位和队长");
            var obsolete = parties.FrameChanged(source, source.PublicCharacter(source.Selected!.Id)!)
                .Single(n => ReferenceEquals(n.Recipient.Actor.Session, target));
            parties.Leave(target);
            TestCheck.That(!obsolete.Guard!(), "接收者离队使排队中的边框与名册一并失效");
            await CheckRemovalAsync(repository, towns);
            await CheckDetachPublicationAsync(repository, towns);
            await CheckInviteDisplayAsync(repository, towns);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true);
        }
    }

    static async Task CheckDetachPublicationAsync(CharacterRepository repository, TownCatalog towns)
    {
        var owners = new AccountOwners();
        using var first = owners.Acquire("detach-a", () => { });
        using var old = owners.Acquire("detach-b", () => { });
        using var last = owners.Acquire("detach-c", () => { });
        var point = new Location(1, 0, 10, 10);
        GameSession Login(AccountOwners.Lease lease, string? name)
        {
            if (name is not null) repository.Create(lease, new(name, point, point));
            var session = new GameSession(repository, towns, lease);
            session.Select(0); session.MarkReady();
            return session;
        }
        var a = Login(first, "DetachA");
        var b = Login(old, "DetachB");
        var c = Login(last, "DetachC");
        var parties = new PartyService(repository, inviteAntiEvil: _ => 0);
        void Join(GameSession captain, GameSession peer) => TestCheck.That(parties.Invite(captain, peer, 1).Accepted &&
            parties.Respond(peer, captain.Selected!.Id, 2, true).Accepted, "断线探针真实建队");
        Join(a, b); Join(a, c);
        using (Game.DirectoryMetrics.Begin("public_probe"))
        {
            var profile = a.PublicCharacter(a.Selected!.Id)!;
            long rents = Game.DirectoryMetrics.Count("public_probe.lease");
            for (int i = 0; i < 10; i++)
            {
                var repeat = a.PublicCharacter(a.Selected.Id)!;
                TestCheck.That(repeat.AdventureName == profile.AdventureName && repeat.AdventureLevel == profile.AdventureLevel &&
                    repeat.PvpGrade == profile.PvpGrade, "重复展示与首读一致");
            }
            TestCheck.That(Game.DirectoryMetrics.Count("public_probe.lease") == rents, "已加载的公开事实不再次租库");
            first.Execute(() =>
            {
                var facts = first.Display;
                int loads = 0;
                Game.Pvp.PvpDisplayGrade Load() => new(checked((byte)++loads));
                TestCheck.That(facts.Grade(1, 1, Load).Level == 1 && facts.Grade(1, 1, Load).Level == 1 &&
                    facts.Grade(1, 2, Load).Level == 2 && facts.Grade(2, 2, Load).Level == 3, "评分按角色和选角代次隔离");
                facts.RatingCommitted();
                TestCheck.That(facts.Grade(2, 2, Load).Level == 4, "评分提交后同代次重新读取");
                facts.GrowthCommitted();
                return true;
            });
            TestCheck.That(!profile.IsUnchanged() && !profile.ProfileCurrent!(), "成长版本使旧展示失效");
        }
        var staleDirectory = b.CaptureDirectoryIdentity(true)!;
        var roster = parties.Current(a)!;
        var identity = a.CaptureDirectoryIdentity(true)!;
        var other = identity with { Place = identity.Place with { Channel = new(1, 11) } };
        var remote = identity with { Place = identity.Place with { Scene = new(1, 1, "remote", false) } };
        var room = identity with { Place = identity.Place with { Scene = new(1, 0, "private", true) } };
        var isolated = identity with { Place = identity.Place with { Raid = new(IsolatedOwner: first) } };
        TestCheck.That(identity.VisibleTo(staleDirectory, false) && !remote.VisibleTo(identity, false) && remote.VisibleTo(identity, true) &&
            !other.VisibleTo(identity, true) && !room.VisibleTo(room, false) && !isolated.VisibleTo(identity, true),
            "普通同屏、面板跨区、频道/私人房间/攻坚身份隔离");
        TestCheck.That(parties.DirectoryRows(default, out var total).Single() == roster && total == 1 &&
            parties.DirectoryRows(other.Place.Channel, out _).Length == 0, "频道索引同步名册");

        // 在同一真实目录先安装名册，再逐次扫描。计数来自完成的 worker scope，不依赖固定睡眠。
        if (DfoServer.Game.DirectoryMetrics.Enabled)
        {
            using var viewerLease = owners.Acquire("directory-view", () => { });
            var viewer = Login(viewerLease, "DirViewer");
            using var cancel = new CancellationTokenSource();
            using var output = new MemoryStream();
            await using var pump = new GameConnectionSender(viewerLease, output, cancel, 0, (_, _, _, _, _) => { });
            var connection = new GameConnectionContext(new(2, System.Net.IPAddress.Loopback, output, cancel), viewerLease, viewer, pump);
            using var log = new Infrastructure.ServerLog("", fileEnabled: false);
            await using var projection = new PartyDirectoryProjection(connection, parties, log);
            async Task Scan(Network.Parsers.PartyDirectoryQuery? query = null)
            {
                long prior = Game.DirectoryMetrics.Count("directory");
                if (query is null) projection.Request(); else projection.Query(query);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (Game.DirectoryMetrics.Count("directory") == prior) await Task.Delay(1, deadline.Token);
            }
            await Scan();
            long priorSql = Game.DirectoryMetrics.Count("directory.sql");
            long written = output.Length, leases = Game.DirectoryMetrics.Count("directory.lease");
            for (int scan = 0; scan < 10; scan++) await Scan();
            long delta = Game.DirectoryMetrics.Count("directory.lease") - leases;
            long sql = Game.DirectoryMetrics.Count("directory.sql") - priorSql;
            Console.WriteLine($"Directory steady: scans=10 sql={sql} lease={delta} first={written} extra={output.Length-written}");
            TestCheck.That(written > 0 && output.Length == written && delta == 0 && sql == 0, "普通目录不变扫描不补资料、不租库、不重发");
            var query = new Network.Parsers.PartyDirectoryQuery(viewer.Selected!.Id, 0, 1, false, true, true, 6, 7, "DetachA");
            long full = Game.DirectoryMetrics.Count("full");
            await Scan(query);
            long firstPage = output.Length - written;
            await Scan(query with { Page = 1 });
            long emptyPage = output.Length - written - firstPage;
            long prior = output.Length;
            await Scan(query with { Keyword = "not-on-page" });
            TestCheck.That(firstPage > emptyPage && emptyPage > 0 && output.Length - prior == emptyPage &&
                Game.DirectoryMetrics.Count("full") == full, "J面板6回退0、队长名匹配、越页和无匹配不补同屏资料");
            TestCheck.That(ReferenceEquals(parties.ForeignOccupant(other.Place.Channel, roster.Id), roster) &&
                parties.ForeignOccupant(default, roster.Id) is null && parties.CanRemoveDirectory(viewer, roster.Id, roster),
                "异频道复用只捕获占位，删除守卫仍核对名册引用");
        }
        int local = 0, foreign = 0;
        void Local(DirectoryChange _) => local++;
        void Foreign(DirectoryChange _) => foreign++;
        parties.WatchDirectory(default, Local, true);
        parties.WatchDirectory(other.Place.Channel, Foreign, true);
        parties.Publish([]);
        parties.DirectoryMoved(b, identity.Place, remote.Place);
        TestCheck.That(local == 1 && foreign == 0, "同队连续变更合并，普通成员切区不广播");
        parties.DirectoryMoved(a, identity.Place, null);
        parties.DirectoryMoved(a, null, identity.Place);
        TestCheck.That(local == 3 && foreign == 0, "队长选图与返城只通知本频道");
        parties.WatchDirectory(default, Local, false);
        parties.WatchDirectory(other.Place.Channel, Foreign, false);
        TestCheck.That(!parties.CanRemoveDirectory(c, roster.Id, null), "旧查询观察到空位后不能删除同ID新队");

        using var stop = new CancellationTokenSource();
        using var stream = new MemoryStream();
        await using var sender = new GameConnectionSender(old, stream, stop, 0, (_, _, _, _, _) => { });
        var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, stop), old, b, sender);
        int delivered = 0, changed = 0, newDisconnects = 0;
        parties.Changed += () => changed++;
        c.PartyNoticeArrived = notice => { if (notice.Guard?.Invoke() == true) delivered++; };
        AccountOwners.Lease? next = null;
        b.PartyNoticeArrived = notice =>
        {
            // Publish 已认可 B；在名册批次准入前让 B 完成摘除、旧租约释放和同账号重登。
            b.PartyNoticeArrived = null;
            parties.Detach(b);
            old.Dispose();
            next = owners.Acquire(old.Account, () => newDisconnects++);
            PartyProjection.Notice(context, notice);
        };
        try
        {
            parties.Detach(a);
            TestCheck.That(changed == 2 && delivered == 1 && parties.Snapshot().Single().Members.Single().Actor.Session == c,
                "旧接收者失效不打断名册发布，幸存者只收到当前名册");
            TestCheck.That(next is { IsCurrent: true } && !old.IsCurrent && context.WrittenPartyRoster is null,
                "旧连接不能安装名册，也不能释放新租约");
            TestCheck.Reject<InvalidOperationException>(() => old.Execute(() => true), "陈旧业务执行仍须抛错");
            var fresh = Login(next!, null);
            TestCheck.That(!staleDirectory.IsCurrent() && fresh.CaptureDirectoryIdentity(true)!.IsCurrent() &&
                !parties.CanRemoveDirectory(a, roster.Id, roster), "秒重登使旧身份失效，旧名册不能覆盖新队长");
            Join(c, fresh);
            parties.Detach(b); old.Dispose();
            TestCheck.That(next!.IsCurrent && newDisconnects == 0 && parties.Current(fresh)?.Members.Length == 2 &&
                parties.Snapshot().Single().Members.Any(m => ReferenceEquals(m.Actor.Session, fresh)), "迟到摘除不误踢重登队员");
            parties.Detach(fresh); parties.Detach(c);
            TestCheck.That(parties.Snapshot().Length == 0, "最后成员离开后名册为空");
            TestCheck.That(parties.DirectoryRows(default, out var remaining).Length == 0 && remaining == 0,
                "解散移除频道索引");
            fresh.End();
        }
        finally { next?.Dispose(); }
    }

    static async Task CheckInviteDisplayAsync(CharacterRepository repository, TownCatalog towns)
    {
        int index = 0;
        foreach (string mode in new[] { "current", "source-epoch", "source-owner", "target-epoch" })
        {
            var owners = new AccountOwners();
            using var sourceOwner = owners.Acquire("invite-wire-source-" + mode, () => { });
            using var targetOwner = owners.Acquire("invite-wire-target-" + mode, () => { });
            var point = new Location(1, 0, 10, 10);
            repository.Create(sourceOwner, new("InvWireSrc" + index, point, point));
            repository.Create(targetOwner, new("InvWireTgt" + index++, point, point));
            var source = new GameSession(repository, towns, sourceOwner);
            var target = new GameSession(repository, towns, targetOwner);
            source.Select(0); source.MarkReady(); target.Select(0); target.MarkReady();
            var parties = new PartyService(repository, inviteAntiEvil: _ => 1234);
            var notice = parties.Invite(source, target, 0x01020304).Notices.Single();
            using var stop = new CancellationTokenSource();
            using var stream = new GameSenderBudgetTests.HeldStream();
            await using var sender = new GameConnectionSender(targetOwner, stream, stop, 0, (_, _, _, _, _) => { });
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, stop), targetOwner, target, sender);
            var held = sender.Send(0, 2, [1], "held");
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            PartyProjection.Notice(context, notice);
            var drained = sender.DrainAsync();
            if (mode == "current")
                TestCheck.That(source.Move(new(11, 10, 0, 0, 0, 0)), "已创建邀请排队期间邀请者可以正常移动");
            else if (mode == "source-epoch")
            {
                source.ReturnToRoster(); source.Select(0); source.MarkReady();
            }
            else if (mode == "target-epoch")
            {
                target.ReturnToRoster(); target.Select(0); target.MarkReady();
            }
            using var replacement = mode == "source-owner" ? owners.Acquire(sourceOwner.Account, () => { }) : null;
            TestCheck.That(notice.Guard?.Invoke() == (mode == "current"), "邀请创建后只按原双方身份及有效期判断在途通知");
            stream.Release.TrySetResult();
            await Task.WhenAll(held, drained).WaitAsync(TimeSpan.FromSeconds(5));
            TestCheck.That(sender.PendingBytes == 0 && stream.Frames.Count == (mode == "current" ? 3 : 1),
                "真实发送泵保留移动后的邀请，源选角/接管或接收者换角同时拦截旧Actor和NOTI7");
            if (mode == "current")
            {
                ushort id = source.Selected!.Id;
                byte[] expected = [(byte)id, (byte)(id >> 8), 0, 4, 3, 2, 1, 156, 0, 100, 0, 0xD2, 4, 0, 0, 0, 0];
                TestCheck.Bytes(stream.Frames[2], GameFrame.Build(0, 7, 2, expected),
                    "实际PartyProjection和sender发出17B邀请者显示资料，完整帧/序号独立编码");
            }
        }
    }

    static async Task CheckRemovalAsync(CharacterRepository repository, TownCatalog towns)
    {
        int index = 0;
        foreach (string mode in new[] { "current", "rejoin", "double-leave", "epoch", "owner" })
        {
            var owners = new AccountOwners();
            using var sourceOwner = owners.Acquire("kick-source-" + mode, () => { });
            using var targetOwner = owners.Acquire("kick-target-" + mode, () => { });
            var point = new Location(1, 0, 10, 10);
            repository.Create(sourceOwner, new("KickSrc" + index, point, point));
            repository.Create(targetOwner, new("KickTgt" + index++, point, point));
            var source = new GameSession(repository, towns, sourceOwner);
            var target = new GameSession(repository, towns, targetOwner);
            source.Select(0); source.MarkReady(); target.Select(0); target.MarkReady();
            var parties = new PartyService(repository, inviteAntiEvil: _ => 0);
            TestCheck.That(parties.Invite(source, target, 1).Accepted &&
                parties.Respond(target, source.Selected!.Id, 2, true).Accepted, "踢人队列用例使用真实双人队伍");
            using var stop = new CancellationTokenSource();
            using var stream = new GameSenderBudgetTests.HeldStream();
            await using var sender = new GameConnectionSender(targetOwner, stream, stop, 0, (_, _, _, _, _) => { });
            var context = new GameConnectionContext(new(1, System.Net.IPAddress.Loopback, stream, stop), targetOwner, target, sender);
            var held = sender.Send(0, 2, [1], "held");
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var notice = (mode == "double-leave" ? parties.Leave(target) : parties.Leave(source, 1))
                .Notices.Single(n => n.Kind == PartyNoticeKind.Removed);
            TestCheck.That(notice.RemovalReason == (mode == "double-leave" ? PartyRemovalReason.None : PartyRemovalReason.Kicked) && notice.Recipient.Slot == 1,
                "已提交移除保留原目标槽与原因");
            PartyProjection.Notice(context, notice);
            TestCheck.That(sender.PendingBytes == (mode == "double-leave" ? 44 : 62), "阻塞帧和实际移除通知完整计入既有发送预算");
            var drained = sender.DrainAsync();
            if (mode == "double-leave")
                TestCheck.That(parties.Leave(source).Accepted && parties.Current(source) is null &&
                    parties.Invite(source, target, 3).Accepted && parties.Respond(target, source.Selected!.Id, 4, true).Accepted,
                    "队员原Removed排队期间，原队长最后退队删除旧队伍，再以同一双方会话重建");
            else if (mode == "rejoin")
                TestCheck.That(parties.Invite(source, target, 3).Accepted &&
                    parties.Respond(target, source.Selected!.Id, 4, true).Accepted, "踢人通知出队前目标合法重新入队");
            else if (mode == "epoch")
            {
                target.ReturnToRoster(); target.Select(0); target.MarkReady();
            }
            else if (mode == "current")
            {
                TestCheck.That(target.Move(new(11, 10, 0, 0, 0, 0)), "移除提交后目标可正常移动并推进位置revision");
                sender.InvalidateScene();
            }
            using var replacement = mode == "owner" ? owners.Acquire(targetOwner.Account, () => { }) : null;
            TestCheck.That(notice.Guard?.Invoke() == (mode == "current"),
                "原身份允许无关移动与场景推进，重入、换角及接管使同一移除守卫失效");
            stream.Release.TrySetResult();
            try { await Task.WhenAll(held, drained).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) when (mode == "owner" && (error is IOException or OperationCanceledException or InvalidOperationException))
            {
                TestCheck.That(stop.IsCancellationRequested, "原owner失效结束旧发送泵并释放可靠等待者");
            }
            if (mode == "owner") await sender.DisposeAsync();
            TestCheck.That(sender.PendingBytes == 0 && stream.Frames.Count == (mode == "current" ? 3 : 1),
                "原移除有效时按序写两帧，身份失效时两帧均不写且发送预算归零");
            if (mode == "current")
            {
                TestCheck.Bytes(stream.Frames[1], GameFrame.Build(0, 10, 1, [1, 0]), "强制退队使用旧槽和原生原因0");
                ushort id = notice.Party!.Id;
                TestCheck.Bytes(stream.Frames[2], GameFrame.Build(0, 9, 2,
                    [1, 0, 15, 39, (byte)id, (byte)(id >> 8), 0, 0, 0, 3, 0]),
                    "WALKOUT之后才发送独立编码的名册删除，保持完整帧序号");
            }
        }
    }
}
