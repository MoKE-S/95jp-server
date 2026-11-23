using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal sealed partial class SinglePlayerDungeonRun
{
    static readonly DungeonPoint LostLandCapsuleSource = new(-1, -1);

    internal bool CanMoveByLostLandCapsule(DungeonRunIdentity expected, DungeonPoint target) =>
        scriptedReturn is null && !HasPendingDeath && Matches(expected) && Phase == SinglePlayerDungeonPhase.Dungeon &&
        CanAdvance() && current.Elevator is not { Completed: false } && !HasPendingLayer() &&
        entry.LostLand is not null && rooms.ContainsKey(target) && target != current.Plan.Room.Map.Position &&
        entry.Maze.WarpMaps.Any(warp => warp.Source == LostLandCapsuleSource && warp.Destination == target);

    // 账户锁内刚通过 CanMoveByLostLandCapsule 且道具事务已经提交；沿冻结的目标推进。
    internal void InstallLostLandCapsuleDestination(DungeonRunIdentity expected, DungeonPoint target)
    {
        if (identity != expected || entry.LostLand is null)
            throw new InvalidOperationException("遗忘之地胶囊提交后副本身份不符");
        current = rooms[target];
        FreezeCurrentRoom();
        mapOperation = DungeonMapOperation.Current;
        mapPayload = current.Loaded ? DungeonMapPayload.Cached : DungeonMapPayload.Build;
        pendingLayerBaseAck = null;
        Phase = SinglePlayerDungeonPhase.Loading;
        Advance();
    }
}
