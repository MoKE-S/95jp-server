// 定级：一级（同队城镇/选图控制、原会话/选图代次及Native发送租约）。
using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using DfoServer.Network.Parsers;

namespace DfoServer.Network.Protocol;

internal sealed partial class NativeChannel
{
    async Task<bool> RelayTownPeerConnectionAsync(NativePacket packet, NativeLease source, NativeLease target,
        NativeGameplayRecord[] records)
    {
        var origin = source.Context.Session;
        var destination = target.Context.Session;
        if (ReferenceEquals(origin, destination) || origin.CurrentParty?.Invoke() is not { } party)
            return false;
        var sender = party.Members.SingleOrDefault(member => ReferenceEquals(member.Actor.Session, origin));
        var recipient = party.Members.SingleOrDefault(member => ReferenceEquals(member.Actor.Session, destination));
        if (sender is null || recipient is null ||
            records.Any(record => !NativeGameplayRecords.IsPeerConnection(record, sender.Slot, sender.Actor.Character.Id)))
            return false;

        // 选图尚无正式副本，但可靠控制和确认不能停转，否则进图后仍须补齐旧序列。
        // 捕获本次选图ID；等待门禁或目标发送期间取消/重选，旧控制不能发布到新选择。
        var phase = origin.Phase;
        long? sourceSelection = origin.CurrentDungeonSelection?.Id;
        long? targetSelection = destination.CurrentDungeonSelection?.Id;
        if (phase is not (SessionPhase.Town or SessionPhase.MapSelect) || destination.Phase != phase ||
            phase == SessionPhase.MapSelect && (sourceSelection is null || targetSelection is null))
            return false;

        // 沿现有队伍门禁→本连接门禁→固定双方owner；不持门禁等网络写入。
        using var gates = await DispatchGateScope.EnterAsync(source.Context, source.Context.Stop);
        bool Current() => IsRegistered(source.Entry) && IsRegistered(target.Entry) &&
            ReferenceEquals(source.Entry.Current, source) && ReferenceEquals(target.Entry.Current, target) &&
            sender.Actor.IsCurrent() && recipient.Actor.IsCurrent() &&
            origin.Phase == phase && destination.Phase == phase &&
            origin.CurrentDungeonSelection?.Id == sourceSelection && destination.CurrentDungeonSelection?.Id == targetSelection &&
            origin.PartyDungeon is null && destination.PartyDungeon is null &&
            origin.ChannelEntry == destination.ChannelEntry &&
            ReferenceEquals(origin.CurrentParty?.Invoke(), party) && ReferenceEquals(destination.CurrentParty?.Invoke(), party);
        bool queued = AccountOwners.Lease.ExecuteTogether(sender.Actor.Owner, recipient.Actor.Owner,
            () => Current() && target.Post(NativeFrame.Build(source.Entry.Token, target.Entry.Token, packet.Body), Current));
        if (queued && Interlocked.Exchange(ref source.PeerConnectionQueued, 1) == 0)
            log.Write("native_peer_connection", new { Source = source.Context.Id, Target = target.Context.Id,
                Party = party.Id, State = "queued" });
        return queued;
    }
}
