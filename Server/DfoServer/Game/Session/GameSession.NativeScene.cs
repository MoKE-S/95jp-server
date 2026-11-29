using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Session;

internal sealed record NativeSceneSnapshot(DungeonRunIdentity Identity, DungeonMap CurrentMap);
// 仅供传输资格；没有可变怪物/地面账本，不能用于资产或权威对象提交。
internal sealed record NativeScenePublication(long Stamp, Character Character, long Generation, long SelectionEpoch,
    SessionPhase Phase, DungeonEntryPlan Entry, NativeSceneSnapshot Snapshot, byte PartySlot,
    PartyDungeonInstance? Party, RaidDungeonAdmission? Raid);

internal sealed partial class GameSession
{
    NativeScenePublication? nativeScenePublication;
    FormalDungeon? nativeSceneDungeon;
    long nativeSceneStamp;
    int nativeSceneDirty;
    bool nativeSceneObserved;

    // 写点在原owner内调用；退队/团阶段等聚合失效也可只原子清空，不反向取得owner。
    internal void InvalidateNativeScenePublication()
    {
        Interlocked.Increment(ref nativeSceneStamp);
        Volatile.Write(ref nativeScenePublication, null);
        Volatile.Write(ref nativeSceneDirty, 1);
        if (!nativeSceneObserved && owner.IsExecuting && owner.IsCurrent)
        {
            owner.BeforeUnlock += PublishNativeScene;
            owner.OwnershipInvalidated += InvalidateNativeScenePublication;
            nativeSceneObserved = true;
        }
    }

    void PublishNativeScene()
    {
        if (Interlocked.Exchange(ref nativeSceneDirty, 0) == 0) return;
        long stamp = Volatile.Read(ref nativeSceneStamp);
        NativeScenePublication? publication = null;
        if (owner.IsCurrent && Ready && Selected is { } character &&
            Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement && nativeSceneDungeon is { } dungeon)
        {
            var scene = dungeon.Run.Scene;
            var next = new NativeScenePublication(stamp, character, owner.Generation, SelectionEpoch, Phase,
                dungeon.Entry, new(scene.Identity, scene.Map), dungeon.PartySlot, PartyDungeon, raidDungeonAdmission);
            if ((next.Party is null || next.Party.ContainsNativeMember(this, next.Generation, next.SelectionEpoch, character.Id, next.PartySlot)) && NativeRaidCurrent(next))
                publication = next;
        }
        Volatile.Write(ref nativeScenePublication, publication);
        // 外部聚合失效可能与发布交叠；旧stamp即使晚写入也永远不可读，不能复活旧场景。
        if (stamp != Volatile.Read(ref nativeSceneStamp))
            Interlocked.CompareExchange(ref nativeScenePublication, null, publication);
    }

    internal NativeScenePublication? CaptureNativeScene()
    {
        var scene = Volatile.Read(ref nativeScenePublication);
        return scene is not null && IsNativeSceneCurrent(scene) ? scene : null;
    }

    bool IsNativeSceneCurrent(NativeScenePublication scene) => owner.IsCurrent &&
        scene.Stamp == Volatile.Read(ref nativeSceneStamp) &&
        (scene.Party is null || scene.Party.ContainsNativeMember(this, scene.Generation, scene.SelectionEpoch, scene.Character.Id, scene.PartySlot)) &&
        NativeRaidCurrent(scene) && owner.IsCurrent && scene.Stamp == Volatile.Read(ref nativeSceneStamp) &&
        ReferenceEquals(scene, Volatile.Read(ref nativeScenePublication));

    static bool NativeRaidCurrent(NativeScenePublication scene) => MatchesRaidDungeon(scene.Entry, scene.Raid, publication: true) &&
        (scene.Entry.RaidEntry is null || scene.Raid?.Battle is not { } battle || battle.NativeView.Phase == scene.Raid.Phase);

    internal bool CanPublishNativeScene(NativeScenePublication capture) => CaptureNativeScene() is { } current &&
        current.Generation == capture.Generation && current.SelectionEpoch == capture.SelectionEpoch && current.Character.Id == capture.Character.Id &&
        current.Snapshot == capture.Snapshot && current.PartySlot == capture.PartySlot && ReferenceEquals(current.Party, capture.Party);

    public bool CanPublishNativeScene(FormalDungeonReceipt capture)
    {
        // 既有权威业务在同一owner操作中可查询尚未到发布边界的正式状态，不能读取半途清空的传输快照。
        if (owner.IsExecuting)
            return owner.IsCurrent && Ready && owner.Generation == capture.Generation && SelectionEpoch == capture.SelectionEpoch &&
                Selected?.Id == capture.Character.Id && Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement &&
                formalDungeon is { } dungeon && IsCurrentRaidDungeon(dungeon.Entry) && dungeon.Run.Scene.Identity == capture.Snapshot.Identity &&
                dungeon.Run.Scene.Map == capture.Snapshot.CurrentMap;
        return CaptureNativeScene() is { } current && current.Generation == capture.Generation && current.SelectionEpoch == capture.SelectionEpoch &&
            current.Character.Id == capture.Character.Id && current.Snapshot.Identity == capture.Snapshot.Identity &&
            current.Snapshot.CurrentMap == capture.Snapshot.CurrentMap;
    }
}
