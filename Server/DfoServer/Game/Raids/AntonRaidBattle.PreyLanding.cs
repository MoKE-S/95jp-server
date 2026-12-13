using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Raids;

namespace DfoServer.Game.Raids;

internal sealed record PreyLandingIdentity(Guid Instance, int Phase, long Generation, int FromArea);
internal sealed record PreyLandingCandidate(PreyLandingIdentity Arrival, int Dungeon, byte Side);

internal sealed partial class AntonRaidBattle
{
    // 只串行同一攻坚的一阶段圣地选图安装；占位随原选图回执失效，不另计时或占用正式 Run 名额。
    readonly Dictionary<int, RaidDungeonSelection[]> preySanctuarySelections = [];

    internal bool IsPreySanctuary(int phase, int dungeon) => phase == 0 &&
        script.Phases[0].Dungeons.Any(row => row.Id == dungeon && PreyDungeonType(row) == 4);

    internal PartyDungeonNotice[] SelectPreySanctuary(RaidDungeonSelection[] selections, Func<PartyDungeonNotice[]> install)
    {
        int dungeon = selections[0].Dungeon;
        lock (preySanctuarySelections)
        {
            // 正式入场先预留 Run 再消费选择；按相反顺序读取，交接期间不漏判。
            if (preySanctuarySelections.TryGetValue(dungeon, out var previous) &&
                previous[0].Admission.Actor != selections[0].Admission.Actor &&
                previous.All(row => ReferenceEquals(row.Admission.Actor.Session.CurrentDungeonSelection?.Raid, row) &&
                    row.Admission.NativeCurrent)) return [];
            lock (gate)
            {
                if (current.Phase != 0 || !AllowsPreyEntry(dungeon) ||
                    dungeonRuns.Values.Any(run => run.Phase == 0 && run.Dungeon == dungeon)) return [];
            }
            var notices = install();
            preySanctuarySelections[dungeon] = selections;
            return notices;
        }
    }

    // 16 在重新签出选图回执前失败时，只退还该队长的原15，不按副本号撤销后来者。
    internal void ReleasePreySanctuary(RaidDungeonSelection selection)
    {
        lock (preySanctuarySelections)
            if (preySanctuarySelections.TryGetValue(selection.Dungeon, out var group) && ReferenceEquals(group[0], selection))
                preySanctuarySelections.Remove(selection.Dungeon);
    }

    long firstPhaseBoardingCutoff;

    // 航线计时器换代即到站。用已有的登船顺序截断晚到者，不能等广播时再取位置。
    void CapturePreyBoardingCutoffLocked(AntonRaidBattleView before)
    {
        if (Kind == RaidKind.Prey && !PreyGuide && current.Phase == 0 &&
            current.TimerGenerations.TryGetValue(new(1, 1000), out long generation) &&
            generation != before.TimerGenerations.GetValueOrDefault(new(1, 1000)))
            firstPhaseBoardingCutoff = Volatile.Read(ref preyBoardingSequence);
    }

    internal bool WasOnBoard(PreyLandingIdentity arrival, long order)
    {
        lock (gate) return PreyGuide || arrival.Phase != 0 || order > 0 && order <= firstPhaseBoardingCutoff &&
            current.TimerGenerations.GetValueOrDefault(new(1, 1000)) == arrival.Generation && arrival.Instance == Instance;
    }

    // 只隔开当前可降落侧的两批人；空站、另一侧和二阶段仍按原顺序自由并队。
    internal long PreyPartyCutoff(byte side)
    {
        lock (gate) return !PreyGuide && current.Phase == 0 && CapturePreyLanding(current, side) is not null
            ? firstPhaseBoardingCutoff : 0;
    }

    internal PreyLandingIdentity? CapturePreyLandingArrival(AntonRaidBattleView view)
    {
        lock (gate)
        {
            if (Kind != RaidKind.Prey || view.Instance != Instance || view.Phase != current.Phase ||
                current.State != AntonRaidBattleState.Fighting || current.PhaseExpired || current.ClockFaulted ||
                pendingTransition is not null || TerminalRequested(current) || LukePhaseDueLocked() ||
                current.Symbols.GetValueOrDefault("[prepare raid]") != 1) return null;
            var timer = new RaidTimer(current.Phase + 1, 1000);
            long generation = current.TimerGenerations.GetValueOrDefault(timer);
            int from = current.Symbols.GetValueOrDefault("[slenikon from area]");
            int first = current.Phase == 0 ? 301 : 317, last = current.Phase == 0 ? 316 : 320;
            if (generation <= 0 || !current.Timers.ContainsKey(timer) || from < first || from > last ||
                view.TimerGenerations.GetValueOrDefault(timer) != generation ||
                view.Symbols.GetValueOrDefault("[slenikon from area]") != from) return null;
            return new(Instance, current.Phase, generation, from);
        }
    }

    internal PreyLandingCandidate? CapturePreyLanding(AntonRaidBattleView view, byte side)
    {
        lock (gate)
        {
            if (side is not (4 or 5) || CapturePreyLandingArrival(view) is not { } arrival) return null;
            int dungeon = current.Symbols.GetValueOrDefault($"[area_{arrival.FromArea - 300}]");
            if (!AllowsPreyEntryFromSide(dungeon, side) || !AllowsPreyEntry(dungeon)) return null;
            return new(arrival, dungeon, side);
        }
    }

    internal bool AllowsPreyEntryFromSide(int dungeon, byte side)
    {
        lock (gate)
        {
            if (Kind != RaidKind.Prey || side is not (4 or 5)) return false;
            var definition = script.Phases[current.Phase].Dungeons.SingleOrDefault(row => row.Id == dungeon);
            // 一阶段右侧防御，二阶段右侧本体；其余据点均从船尾左侧降落。
            return definition is not null && (PreyDungeonType(definition) == (current.Phase == 0 ? 5 : 6)) == (side == 5);
        }
    }

    internal bool IsPreyLandingCurrent(PreyLandingCandidate landing)
    {
        lock (gate) return CapturePreyLanding(current, landing.Side) == landing;
    }
}
