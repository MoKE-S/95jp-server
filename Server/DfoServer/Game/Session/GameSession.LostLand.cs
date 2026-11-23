using DfoServer.Game.Dungeons;
using DfoServer.Game.Town;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    public LostLandTimerReceipt? StartedLostLandTimer(FormalDungeonReceipt loaded) => owner.Execute(() =>
    {
        if (!loaded.LostLandStarted || formalDungeon?.Run.LostLandClock is not { Started: true } clock) return null;
        // 加载包发送期间的正常资产提交不能让本实例丢失到期任务；这里绑定实例而非旧角色revision。
        var candidate = new LostLandTimerReceipt(loaded.Generation, loaded.SelectionEpoch, loaded.Snapshot.Identity.InstanceId,
            clock.Admission.OpaqueValue, clock.Remaining, clock.Expired);
        return MatchesLostLandTimer(candidate) ? candidate : null;
    });

    public bool CanPublishLostLandTimer(LostLandTimerReceipt receipt) => owner.Execute(() =>
        MatchesLostLandTimer(receipt) && formalDungeon!.Run.LostLandClock!.Expired == receipt.Expired);

    public LostLandTimerReceipt? TickLostLandTimer(LostLandTimerReceipt receipt) => owner.Execute(() =>
    {
        if (!MatchesLostLandTimer(receipt)) return null;
        var clock = formalDungeon!.Run.LostLandClock!;
        if (clock.TryExpire()) SetState(SessionPhase.Settlement);
        return LostLandTimer(clock);
    });

    public TownTravelReceipt? ReturnFromExpiredLostLand(LostLandTimerReceipt receipt) => owner.Execute(() =>
        receipt.Expired && MatchesLostLandTimer(receipt) && formalDungeon!.Run.LostLandClock!.Expired
            ? ReturnFromFormalDungeonCore(false) : null);

    bool MatchesLostLandTimer(LostLandTimerReceipt receipt) => Ready && Selected is not null &&
        owner.Generation == receipt.Generation && SelectionEpoch == receipt.SelectionEpoch &&
        Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement &&
        formalDungeon is { Run.LostLandClock.Started: true } dungeon &&
        dungeon.Run.Snapshot.Identity.InstanceId == receipt.InstanceId && dungeon.Run.Snapshot.Identity.CharacterId == Selected.Id;

    LostLandTimerReceipt LostLandTimer(LostLandRunClock clock) => new(owner.Generation, SelectionEpoch,
        formalDungeon!.Run.Snapshot.Identity.InstanceId, clock.Admission.OpaqueValue, clock.Remaining, clock.Expired);

    internal (InventoryResult Inventory, FormalDungeonReceipt? Move) UseLostLandCapsule(InventorySlot source,
        DungeonPoint from, ItemCatalog catalog, TimeProvider? time = null)
    {
        var dungeon = owner.Execute(() => CanUse() ? formalDungeon : null);
        if (dungeon is null) return (InventoryResult.Reject(19), null);
        var identity = dungeon.Run.Snapshot.Identity;
        DungeonPoint? target = null;
        FormalDungeonReceipt? moved = null;
        var result = PlanAndCommitInventory(character =>
        {
            if (character.Inventory.Find(source) is not { } item ||
                catalog.ActionConsumable(item.Core.ItemId) is not { Label: "[move map]", Parameters: [var x, var y, _, _, 0],
                    AllowedDungeons: { Count: > 0 } allowed } action ||
                !allowed.Contains(dungeon.Entry.DungeonId) || !action.AllowsDungeon(dungeon.Entry.DungeonId))
                return InventoryResult.Reject(19);
            target = new(x, y);
            return InventoryActionConsumableService.Plan(character, source, action, "[dungeon]", time ?? timeProvider ?? TimeProvider.System);
        }, 19, requireTown: false, allowSettlement: false, requiredPhase: SessionPhase.Dungeon, usedItem: source,
            additionalGuard: () => CanUse() && ReferenceEquals(formalDungeon, dungeon) &&
                dungeon.Run.Snapshot.Identity == identity &&
                (target is null || dungeon.Run.CanMoveByLostLandCapsule(identity, target.Value)),
            afterCommit: () =>
            {
                dungeon.Run.InstallLostLandCapsuleDestination(identity, target!.Value);
                CancelHostedDungeonEligibility();
                SetState(SessionPhase.Loading);
                moved = FormalReceipt();
            });
        return (result, moved);

        bool CanUse() => Ready && Selected is not null && Phase == SessionPhase.Dungeon && PartyDungeon is null &&
            formalDungeon is { Entry.LostLand: not null, CharacterDead: false, PendingTutorialClear: null } current &&
            !current.Ground.HasPendingOperation && !HasPendingQuestScene &&
            current.Run.Phase == SinglePlayerDungeonPhase.Dungeon && current.Run.Snapshot.CurrentMap.Position == from;
    }
}
