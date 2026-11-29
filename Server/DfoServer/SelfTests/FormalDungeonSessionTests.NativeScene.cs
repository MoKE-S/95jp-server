using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FormalDungeonSessionTests
{
    internal static async Task RunNativeSceneAsync(TcpTestResources resources)
    {
        int before = Count;
        using var fixture = new Fixture("NativePub", resources.Towns, resources.Characters, resources.Learning, resources.Quests);
        fixture.SelectEntry();
        var session = fixture.Session;
        var dungeons = SelfTestCatalogs.Dungeons(resources.Archive);
        var rooms = SelfTestCatalogs.Rooms(resources.Archive);
        var entered = session.EnterFormalDungeon(3, 3145, 0, dungeons, rooms)!;
        That(entered is not null && session.CaptureNativeScene() is { Phase: SessionPhase.Loading } && session.CanPublishNativeScene(entered),
            "实际正式入场在最外层owner退出后发布Loading只读场景");
        var loaded = session.CompleteFormalDungeonLoading()!;
        That(loaded is not null && session.CanPublishNativeScene(loaded) && !session.CanPublishNativeScene(entered!),
            "加载推进身份后旧Loading回执立即拒绝，当前Dungeon身份可发布");
        foreach (var invalid in new[] { loaded! with { Generation = loaded!.Generation + 1 },
            loaded! with { SelectionEpoch = loaded!.SelectionEpoch + 1 },
            loaded! with { Character = loaded!.Character with { Id = (ushort)(loaded.Character.Id + 1) } },
            loaded! with { Snapshot = loaded!.Snapshot with { Identity = loaded.Snapshot.Identity with { Epoch = loaded.Snapshot.Identity.Epoch + 1 } } } })
            That(!session.CanPublishNativeScene(invalid), "原owner代次、选角代次、角色及完整Run身份必须全部一致");
        using (var release = new ManualResetEventSlim())
        {
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var busy = Task.Factory.StartNew(() => fixture.Owner.Execute(() =>
            {
                acquired.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return true;
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(2));
                That(await Task.Run(() => session.CanPublishNativeScene(loaded!) && session.CaptureNativeScene() is not null)
                    .WaitAsync(TimeSpan.FromMilliseconds(500)), "实际普通副本的读取与FormalReceipt守卫也不等待owner锁");
                That(!busy.IsCompleted, "读取完成时owner阻断仍未释放");
            }
            finally { release.Set(); await busy.WaitAsync(TimeSpan.FromSeconds(2)); }
        }
        await NativeScenePublicationTests.RejectQueuedAsync(session, loaded!, () =>
            That(session.ReturnFromFormalDungeon() is not null, "实际42返城成功"));
        That(session.Phase == SessionPhase.Town &&
            session.CaptureNativeScene() is null && !session.CanPublishNativeScene(loaded!), "正式42返城同步失效旧Run");
        var again = session.EnterFormalDungeon(3, 3145, 0, dungeons, rooms)!;
        That(again is not null && session.CanPublishNativeScene(again) && !session.CanPublishNativeScene(loaded!),
            "同坐标重进也不能复用旧Run身份");
        await NativeScenePublicationTests.RejectQueuedAsync(session, again!, session.ReturnToRoster);
        That(session.CaptureNativeScene() is null && !session.CanPublishNativeScene(again!), "小退清Ready/Selected/epoch及快照");
        session.Select(fixture.Created.Slot); session.MarkReady();
        That(session.LeaveRoom() && session.Travel(new(38, 2, 1085, 249, 5, 38, 0, 0)), "重新选角恢复正式入口");
        var reselected = session.EnterFormalDungeon(3, 3145, 0, dungeons, rooms)!;
        That(reselected is not null && session.CanPublishNativeScene(reselected) && !session.CanPublishNativeScene(again!),
            "重选同一角色也按新SelectionEpoch发布");
        AccountOwners.Lease? replacement = null;
        await NativeScenePublicationTests.RejectQueuedAsync(session, reselected!, () =>
            replacement = fixture.Owners.Acquire(fixture.Owner.Account, () => { }));
        using var replacementLifetime = replacement;
        That(!fixture.Owner.IsCurrent && session.CaptureNativeScene() is null && !session.CanPublishNativeScene(reselected!),
            "账号接管无需取得旧owner锁即可拒绝旧generation发布");
        session.End();
        That(session.CaptureNativeScene() is null && !session.CanPublishNativeScene(reselected!), "旧generation断线清理不复活旧场景");
        Console.WriteLine($"PASS {Count - before} 正式Native快照入场/加载/返城/重进/小退/换角/接管断言");
    }
}
