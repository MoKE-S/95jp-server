using DfoServer.Game.Raids;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    readonly object fiendwarClearAutoReturnGate = new();
    CancellationTokenSource? fiendwarClearAutoReturn;

    internal CancellationTokenSource BeginFiendwarClearAutoReturn()
    {
        lock (fiendwarClearAutoReturnGate)
        {
            fiendwarClearAutoReturn?.Cancel();
            return fiendwarClearAutoReturn = new CancellationTokenSource();
        }
    }

    internal bool IsFiendwarClearAutoReturnCurrent(CancellationTokenSource source)
    {
        lock (fiendwarClearAutoReturnGate)
            return ReferenceEquals(fiendwarClearAutoReturn, source) && !source.IsCancellationRequested;
    }

    internal void CancelFiendwarClearAutoReturn(CancellationTokenSource? expected = null)
    {
        lock (fiendwarClearAutoReturnGate)
        {
            if (expected is not null && !ReferenceEquals(fiendwarClearAutoReturn, expected)) return;
            var current = fiendwarClearAutoReturn;
            fiendwarClearAutoReturn = null;
            // 取消与摘除同锁；任务随后独占Dispose，取消方不能在锁外再操作旧CTS。
            current?.Cancel();
        }
    }

    internal TimeSpan FiendwarClearAutoReturnDelay => owner.Execute(() => TimeSpan.FromSeconds(
        raidCombat is { Battle.Kind: RaidKind.Fiendwar } raid ? Math.Max(1, raid.Battle.FiendwarStartDelaySeconds) : 3));

    internal bool CanReturnFiendwarDefeat(Guid run) => owner.Execute(() => Ready &&
        formalDungeon?.Run.Snapshot.Identity.InstanceId == run && raidCombat is { } raid &&
        raid.Battle.CanReturnFiendwarDefeat(raid.Actor, run));

    Location FiendwarReturnPosition(int area) => Selected is { Position.Town: 57 } character &&
        towns.Spawn(character.Position with { Area = checked((byte)area) }, completed) is { } position
            ? position : throw new InvalidDataException("漩涡系统退场缺少有效城镇落点");

    internal bool NeedsFiendwarFinalReturn() => owner.Execute(() =>
        Ready && raidCombat is { Actor.IsCurrent: true, Battle.Kind: RaidKind.Fiendwar, FiendwarFinalExitCommitted: false } raid &&
        raid.Battle.View.Fiendwar is { Cleared: true } && Selected is { Position.Town: 57 } character &&
        (character.Position.Area != raid.Battle.FiendwarBaseArea ||
            raid.Battle.FiendwarPosition(character.Id) != raid.Battle.FiendwarBaseArea));

    internal TownTravelReceipt? ReturnFromFiendwarBattlefield() => owner.Execute(() =>
    {
        if (!NeedsFiendwarFinalReturn() || !CanChangeTownParty || Phase != SessionPhase.Town ||
            PartyDungeon is not null || raidCombat is not { } raid || Selected is not { } character) return null;
        using var movement = raid.Battle.ReserveFiendwarReturn(raid.Actor, null);
        if (movement is null) return null;
        var position = FiendwarReturnPosition(movement.Destination);
        if (character.Position != position) Selected = repository.Save(owner, character, position, character.Return);
        var change = movement.Install();
        npcTownVisit = null;
        InvalidateImageCommunication();
        InvalidateExpertJobStore();
        return new TownTravelReceipt(Selected!, owner.Generation, SelectionEpoch) { RaidBattleChange = change };
    });
}
