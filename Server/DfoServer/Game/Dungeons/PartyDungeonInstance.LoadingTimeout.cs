using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal sealed partial class PartyDungeonInstance
{
    sealed record LoadingMember(PartyMember Member, DungeonRunIdentity Identity);
    sealed record LoadingTimeout(long Generation, DungeonMap Map, LoadingMember[] Members)
    {
        public CancellationTokenSource Stop { get; } = new();
    }

    long loadingGeneration;
    LoadingTimeout? loadingTimeout;

    // 仅接收已提交的 Entry / Move 场景。重放不延长原期限，同一房间的多个接收者共享一个计时器。
    internal void ArmLoadingTimeout(PartyMember recipient, FormalDungeonReceipt scene, TimeSpan timeout, TimeProvider clock,
        Action<long, int, int, string?> report)
    {
        if (scene.RoomLoadingIdentity is not { } identity || identity.InstanceId != Id) return;
        var map = scene.Snapshot.CurrentMap;
        var armed = TryExecute(current =>
        {
            if (!current.Contains(recipient) || recipient.Actor.Session.PendingPartyLoadingRoom(this) != (identity, map)) return null;
            if (loadingTimeout is { } existing && existing.Map == map &&
                existing.Members.Any(row => row.Member == recipient && row.Identity == identity)) return null;
            var loading = new List<LoadingMember>(current.Length);
            foreach (var member in current)
                if (member.Actor.Session.PendingPartyLoadingRoom(this) is { } room && room.Map == map && room.Identity.InstanceId == Id)
                    loading.Add(new(member, room.Identity));
            if (loading.Count == 0) return null;
            CancelLoadingTimeout();
            return loadingTimeout = new(checked(++loadingGeneration), map, [.. loading]);
        }, (LoadingTimeout?)null);
        if (armed is not null) _ = ExpireLoadingAsync(armed, timeout, clock, report);
    }

    void CancelLoadingTimeout()
    {
        lock (gate)
        {
            var old = loadingTimeout;
            loadingTimeout = null;
            old?.Stop.Cancel();
        }
    }

    async Task ExpireLoadingAsync(LoadingTimeout expected, TimeSpan timeout, TimeProvider clock,
        Action<long, int, int, string?> report)
    {
        var stop = expected.Stop.Token;
        int disconnected = 0;
        string? failure = null;
        try
        {
            await Task.Delay(timeout, clock, stop);
            await Task.Yield();
            await Commands.WaitAsync(stop);
            try
            {
                disconnected = TryExecute(current =>
                {
                    if (!ReferenceEquals(loadingTimeout, expected) || stop.IsCancellationRequested) return 0;
                    loadingTimeout = null;
                    int count = 0;
                    foreach (var member in expected.Members)
                    {
                        var session = member.Member.Actor.Session;
                        if (loaded.Contains(member.Identity.CharacterId) || !current.Contains(member.Member) ||
                            session.PendingPartyLoadingRoom(this) != (member.Identity, expected.Map)) continue;
                        // 回调只取消该成员的原连接。既有断线收尾在本命令门释放后处理迁移、剩余成员和回城策略。
                        if (session.Disconnect()) count++;
                    }
                    return count;
                }, 0);
            }
            finally { Commands.Release(); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { failure = error.GetType().Name; }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(loadingTimeout, expected)) loadingTimeout = null;
                expected.Stop.Dispose();
            }
        }
        if (disconnected != 0 || failure is not null) report(expected.Generation, expected.Map.Id, disconnected, failure);
    }
}
