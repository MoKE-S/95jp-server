using DfoServer.Game.Raids;
using DfoServer.Game.Session;

namespace DfoServer.Game.Party;

internal sealed partial class PartyService
{
    // 迁城期间原队可能改名、转让甚至被同号新队替代。只重捕原生命周期的当前名册；
    // 通知到达和写泵均沿 Updated 的阶段/快照守卫，不在接收者 owner 内取得他人 owner。
    internal void PublishRaidRejoin(PartySnapshot original, RaidActor actor, AntonRaidBattle battle, Guid? run = null)
    {
        var squad = CurrentNative(actor.Session)?.Snapshot;
        if (squad is null || squad.Id != original.Id || !ReferenceEquals(squad.Commands, original.Commands)) return;
        bool Current() => actor.IsCurrent && actor.Session.RaidRosterBattleSnapshot(actor, battle.Instance) is { } binding &&
            ReferenceEquals(binding.Battle, battle) && squad.Members.All(m => m.IsCurrent() &&
                m.Actor.Session.NativeStartedRaid?.InstanceId == battle.Instance &&
                (run is null ? m.Actor.Session.Phase == SessionPhase.Town && m.Actor.Session.PartyDungeon is null :
                    m.Actor.Session.PartyDungeon?.Id == run));
        if (!Current()) return;
        var notices = squad.Members.Where(m => run is null || !ReferenceEquals(m.Actor.Session, actor.Session)).Select(m =>
        {
            var notice = Updated(squad, m);
            return notice with { Guard = () => notice.Guard!() && Current() };
        }).ToArray();
        Publish(notices);
    }

    // 调用方按原 Id + Commands 找队并已取得命令门禁和全团 owner。营地重返以回团为准，
    // 原队已散、已满、正在进图或被替换时不创建同号队，不抢继任队长；Run 恢复不走此路径。
    internal bool RestoreRaidCamp(PartySnapshot? expected, Guid instance, RaidActor actor, byte preferred,
        Func<PartySnapshot?, bool> install, out PartySnapshot? result)
    {
        result = null;
        if (Capture(actor.Session) is not { } member) return false;
        lock (gate)
        {
            if (Find(member) is not null || !member.IsCurrent() || !actor.CanManage) return false;
            if (expected is null || !IsCurrent(expected) || expected.Members.Length is < 1 or >= 4 ||
                expected.Members.Length >= expected.Settings.Capacity || expected.Members.Any(m =>
                    m.Actor.Session.ManualPartyScope != instance || !m.Actor.Session.CanChangeTownParty))
                return install(null);
            byte slot = expected.Members.All(m => m.Slot != preferred) ? preferred :
                (byte)Enumerable.Range(0, 4).First(i => expected.Members.All(m => m.Slot != i));
            var restored = expected with { Members = [..expected.Members, member with { Slot = slot }], Revision = revision + 1 };
            if (!install(restored)) return false;
            revision++;
            actor.Session.AdvancePartyMembership();
            StoreNativeParty(restored);
            result = restored;
            return true;
        }
    }

}
