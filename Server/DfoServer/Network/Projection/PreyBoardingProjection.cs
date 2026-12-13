using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal enum PreyLandingDispatch { Done, ReacquireParty }

// 复用Battle时钟通知；每连接只有一个执行器和一个待办，不另建计时器。
internal sealed class PreyBoardingProjection(GameConnectionContext context,
    Func<AntonRaidBattleView, RaidActor, Task<PreyLandingDispatch>> dispatch, Action<Exception>? failed = null,
    Func<(PartySnapshot? Party, long Membership)>? readRoster = null) : IAsyncDisposable
{
    readonly object gate = new();
    readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
    sealed record Request(AntonRaidBattleView View, RaidActor Actor, PreyLandingCandidate Landing, PartySnapshot? Party,
        long SoloMembership, IDisposable? DefenceAttempt);
    PreyLandingIdentity? observed;
    Request? requested;
    Task pending = Task.CompletedTask;
    bool running, disposed;
    internal Task Completion { get { lock (gate) return pending; } }

    (PartySnapshot? Party, long Membership)? ReadRoster()
    {
        if (readRoster is not null) return readRoster();
        // 只有旧名册委托的调用方：跨代读取作废，允许首次成队后重读一次。
        var session = context.Session;
        for (int read = 0; read < 2; read++)
        {
            long membership = session.PartyMembershipVersion;
            var party = session.CurrentParty?.Invoke();
            if (membership == session.PartyMembershipVersion) return (party, membership);
        }
        return null;
    }

    internal void Notice(AntonRaidBattleView view, RaidActor actor)
    {
        var battle = context.Session.CurrentRaidBattle(actor);
        if (battle?.CapturePreyLandingArrival(view) is not { } arrival) return;
        IDisposable? superseded;
        lock (gate)
        {
            if (disposed || observed == arrival) return;
            // 普通一阶段与引导均只消费一次；二阶段保留同站走入侧区后再检查的行为。
            if (!battle.PreyGuide && view.Phase == 0) observed = arrival;
            if (!battle.WasOnBoard(arrival, context.Session.PreyBoardingOrder)) return;
            if (!actor.IsCurrent || context.Session.Phase != SessionPhase.Town || !context.Session.Ready ||
                context.Session.Selected?.Position is not { Town: 59, Area: 4 or 5 })
            {
                if (battle.PreyGuide) observed = arrival;
                return;
            }
            var position = context.Session.Selected.Position;
            if (ReadRoster() is not { } roster) return;
            var (party, membership) = roster;
            if (party is not null && !party.Members.Any(member => member.Slot == party.Leader &&
                    ReferenceEquals(member.Actor.Session, context.Session)) ||
                battle.CapturePreyLanding(view, position.Area) is not { } landing ||
                party?.Members.Any(member => !member.IsCurrent() || !member.Actor.Session.Ready ||
                    !battle.WasOnBoard(arrival, member.Actor.Session.PreyBoardingOrder) ||
                    member.Actor.Session.Phase != SessionPhase.Town ||
                    member.Actor.Session.Selected?.Position is not { Town: 59 } spot || spot.Area != landing.Side) == true) return;
            observed = arrival;
            superseded = requested?.DefenceAttempt;
            requested = new(view, actor, landing, party, membership, battle.TrackPreyDefenceLanding(landing));
            if (!running) { running = true; pending = DrainAsync(); }
        }
        superseded?.Dispose();
    }

    // 普通一阶段可在签发后并队。只让原队长接续原队增员，或让原单人接续首次成队。
    static bool CanContinue(Request request, (PartySnapshot? Party, long Membership) roster, AntonRaidBattle battle)
    {
        var (party, membership) = roster;
        var original = request.Party;
        if (battle.PreyGuide || request.Landing.Arrival.Phase != 0) return ReferenceEquals(original, party);
        var session = request.Actor.Session;
        if (ReferenceEquals(original, party)) return party is not null || membership == request.SoloMembership;
        if (party is null || party.PreyBattleId != battle.Instance || party.PreyBoardingArea != request.Landing.Side ||
            !party.Members.Any(m => m.Slot == party.Leader && ReferenceEquals(m.Actor.Session, session))) return false;
        if (original is null)
            return membership == request.SoloMembership + 1 && party.Leader == 0 &&
                party.PreyBoardingOrder == session.PreyBoardingOrder;
        // 自动并队只在尾部追加；换槽会复制 PartyMember，但原 Actor 与队伍生命周期均保留。
        return original.TownIdentity == party.TownIdentity && original.TownIdentity.IsCurrent && original.Leader == party.Leader &&
            original.Members.Length < party.Members.Length && original.Members.All(old =>
                party.Members.Any(m => m.Slot == old.Slot && ReferenceEquals(m.Actor, old.Actor)));
    }

    async Task DrainAsync()
    {
        // Notice可来自owner或Battle同步发布；取连接门禁须离开原调用链。
        await Task.Yield();
        bool released = false;
        try
        {
            while (true)
            {
                Request request;
                lock (gate)
                {
                    if (disposed || requested is null) { running = false; released = true; return; }
                    request = requested; requested = null;
                }
                using var attempt = request.DefenceAttempt;
                await DispatchAsync(request);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (InvalidOperationException) when (!context.Owner.IsCurrent) { }
        catch (Exception error)
        {
            try { failed?.Invoke(error); }
            finally { context.Disconnect(); }
        }
        finally
        {
            IDisposable? abandoned = null;
            if (!released) lock (gate) { running = false; abandoned = requested?.DefenceAttempt; requested = null; }
            abandoned?.Dispose();
        }
    }

    async Task DispatchAsync(Request request)
    {
        // 仅单人取得连接门禁后首次成队时，释放后按共享门禁在先的顺序重取一次。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var commands = await DispatchGateScope.EnterAsync(context, stop.Token);
            context.DispatchGates = commands;
            if (ReadRoster() is not { } roster || context.Session.CurrentRaidBattle(request.Actor) is not { } battle ||
                !CanContinue(request, roster, battle)) return;
            var party = roster.Party;
            if (party is not null && !commands.Holds(context, party.Commands)) continue;
            using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, party?.Members ?? [], stop.Token);
            if (ReadRoster() is not { } latest) return;
            if (!ReferenceEquals(latest.Party, party) || latest.Membership != roster.Membership)
            {
                if (party is null && latest.Party is not null && CanContinue(request, latest, battle)) continue;
                return;
            }
            if (!request.Actor.IsCurrent || context.Session.SelectionEpoch != request.Actor.Epoch ||
                context.Session.CurrentRaidBattle(request.Actor) != battle ||
                !battle.IsPreyLandingCurrent(request.Landing) ||
                !battle.WasOnBoard(request.Landing.Arrival, context.Session.PreyBoardingOrder) ||
                party?.Members.Any(member => !member.IsCurrent() || !member.Actor.Session.Ready ||
                    !battle.WasOnBoard(request.Landing.Arrival, member.Actor.Session.PreyBoardingOrder) ||
                    member.Actor.Session.Phase != SessionPhase.Town ||
                    member.Actor.Session.Selected?.Position is not { Town: 59 } spot || spot.Area != request.Landing.Side) == true) return;
            // 首次并队不需原单人的连接门禁，最后一次读取后仍可能换队。只接续未选图的新队长。
            if (await dispatch(request.View, request.Actor) != PreyLandingDispatch.ReacquireParty ||
                party is not null || request.Party is not null || battle.PreyGuide || request.Landing.Arrival.Phase != 0 ||
                ReadRoster() is not { Party: not null } joined || !CanContinue(request, joined, battle)) return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task task; bool cancel; IDisposable? abandoned;
        lock (gate) { cancel = !disposed; disposed = true; abandoned = requested?.DefenceAttempt; requested = null; task = pending; }
        abandoned?.Dispose();
        try { if (cancel) await stop.CancelAsync(); await task; }
        finally { if (cancel) stop.Dispose(); }
    }
}
