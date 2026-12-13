using DfoServer.Game.Accounts;
using DfoServer.Game.Session;

namespace DfoServer.Game.Party;

internal sealed partial class PartyService
{
    // 调用者已提交城镇位置且持本人连接门禁；所有异步等待均在owner之外。
    internal async Task<PartyNotice[]> UpdatePreyBoardingAsync(GameSession session, CancellationToken stop = default,
        PartyMember? returning = null)
    {
        if (returning is not null && (!ReferenceEquals(returning.Actor.Session, session) || !returning.IsCurrent())) return [];
        session.RecordPreyBoardingArrival();
        var position = session.CapturePreyBoarding(forRemoval: true);
        if (position is not { Battle.PreyGuide: false } || Capture(session) is not { } member) return [];
        List<PartyNotice> notices = [];
        var own = Current(session);
        if (own is not null)
        {
            if (own.PreyBattleId != position.Battle.Instance || own.PreyBoardingArea == position.Area) return [];
            // 同队换槽保留 Actor 和 TownIdentity，重组后旧退场通知不能拆新队。
            var original = returning ?? own.Members.Single(m => ReferenceEquals(m.Actor.Session, session));
            notices.AddRange(member.Actor.Execute<PartyNotice[]>(() =>
            {
                if (session.CapturePreyBoarding(forRemoval: true) != position) return [];
                lock (gate)
                {
                    var current = Find(member);
                    if (current?.TownIdentity != own.TownIdentity || !original.IsCurrent()) return [];
                    var departing = current.Members.SingleOrDefault(m => ReferenceEquals(m.Actor, original.Actor));
                    return departing is null ? [] : Remove(current, [departing]);
                }
            }));
        }

        if (position.Area is not (4 or 5) || session.CapturePreyBoarding() is not { } boarding || boarding != position)
            return notices.ToArray();
        lock (gate) if (Find(member) is not null) return notices.ToArray();
        await boarding.Battle.PreyBoardingCommands.WaitAsync(stop);
        try
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                if (!member.IsCurrent() || session.CapturePreyBoarding() != boarding) return notices.ToArray();
                // 先取候选再读到站上界，不能把扫描期间刚入侧的迟到者并入待降落队伍。
                var candidates = PreyBoardingWaiters(boarding);
                long cutoff = boarding.Battle.PreyPartyCutoff(boarding.Area);
                var waiting = cutoff == 0 ? candidates : candidates.Where(row =>
                    (row.State.Order <= cutoff) == (boarding.Order <= cutoff)).ToArray();
                PartySnapshot? target;
                lock (gate)
                {
                    if (Find(member) is not null) return notices.ToArray();
                    target = FindPreyBoardingParty(boarding, cutoff);
                }
                if (waiting.Length < (target is null ? 2 : 1)) return notices.ToArray();
                var additions = waiting.Take(target is null ? 4 : 4 - target.Members.Length).ToArray();
                if (target is not null) await target.Commands.WaitAsync(stop);
                try
                {
                    var all = (target?.Members ?? []).Concat(additions.Select(row => row.Member)).ToArray();
                    var changed = AccountOwners.Lease.ExecuteGroup<PartyNotice[]?>(all
                        .Select(current => (current.Actor.Owner, current.Actor.Character.Id)).ToArray(), () =>
                    {
                        if (additions.Any(row => !row.Member.IsCurrent() ||
                            row.Member.Actor.Session.CapturePreyBoarding() != row.State)) return null;
                        if (target is not null && target.Members.Any(current => current.Actor.Session.CapturePreyBoarding() is not { } position ||
                            position.Battle != boarding.Battle || position.Area != boarding.Area)) return null;
                        lock (gate)
                        {
                            if (additions.Any(row => Find(row.Member) is not null)) return null;
                            PartySnapshot party;
                            if (target is null)
                            {
                                if (FindPreyBoardingParty(boarding, cutoff) is not null) return null;
                                if (AllocateId() == ushort.MaxValue) return [];
                                party = new PartySnapshot(nextId, all.Select((current, slot) =>
                                    current with { Slot = checked((byte)slot) }).ToArray(), 0, ++revision)
                                {
                                    PreyBattleId = boarding.Battle.Instance, PreyBoardingArea = boarding.Area,
                                    PreyBoardingOrder = additions[0].State.Order,
                                    Settings = PartySettings.Default with { Capacity = 4, Dungeon = uint.MaxValue, Difficulty = 2 }
                                };
                            }
                            else
                            {
                                if (!IsCurrent(target) || !PreyBoardingPartyReady(target, boarding, cutoff)) return null;
                                party = target with { Members = all.Select((current, slot) =>
                                    current with { Slot = checked((byte)slot) }).ToArray(), Revision = ++revision };
                            }
                            foreach (var row in additions) row.Member.Actor.Session.AdvancePartyMembership();
                            StoreNativeParty(party);
                            return party.Members.Select(current => Updated(party, current)).ToArray();
                        }
                    });
                    if (changed is { Length: 0 }) return notices.ToArray();
                    if (changed is not null) notices.AddRange(changed);
                }
                catch (InvalidOperationException) when (!member.Actor.IsCurrent() ||
                    additions.Any(row => !row.Member.Actor.IsCurrent()) ||
                    target?.Members.Any(current => !current.Actor.IsCurrent()) == true)
                {
                    if (!member.Actor.IsCurrent()) return notices.ToArray();
                }
                finally { target?.Commands.Release(); }
            }
        }
        finally { boarding.Battle.PreyBoardingCommands.Release(); }
    }

    (PartyMember Member, PreyBoardingState State)[] PreyBoardingWaiters(PreyBoardingState boarding)
    {
        List<(PartyMember Member, PreyBoardingState State)> waiting = [];
        foreach (var actor in boarding.Actor.Session.CapturePreyBoardingMembers(boarding.Battle.Instance))
        {
            if (!actor.IsCurrent) continue;
            try
            {
                var state = actor.Session.CapturePreyBoarding();
                if (state is not { Order: > 0 } || state.Battle != boarding.Battle || state.Area != boarding.Area ||
                    Capture(actor.Session) is not { } candidate) continue;
                lock (gate) if (Find(candidate) is not null) continue;
                waiting.Add((candidate, state));
            }
            catch (InvalidOperationException) when (!actor.IsCurrent) { }
        }
        return waiting.OrderBy(row => row.State.Order).ToArray();
    }

    PartySnapshot? FindPreyBoardingParty(PreyBoardingState boarding, long cutoff) => parties.SnapshotValues()
        .Where(party => PreyBoardingPartyReady(party, boarding, cutoff)).OrderBy(party => party.PreyBoardingOrder).FirstOrDefault();

    static bool PreyBoardingPartyReady(PartySnapshot party, PreyBoardingState boarding, long cutoff) =>
        party.PreyBattleId == boarding.Battle.Instance && party.PreyBoardingArea == boarding.Area && party.Members.Length is >= 2 and < 4 &&
        party.Members.All(member => member.IsCurrent() && member.Identity.Channel == boarding.Actor.Channel &&
            member.Actor.Session.CanChangeTownParty && member.Actor.Session.PartyDungeon is null &&
            (cutoff == 0 || (member.Actor.Session.PreyBoardingOrder <= cutoff) == (boarding.Order <= cutoff)) &&
            member.Actor.Session.Selected?.Position is { Town: 59 } position && position.Area == boarding.Area);
}
