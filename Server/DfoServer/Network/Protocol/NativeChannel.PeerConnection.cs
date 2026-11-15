// 定级：一级（同队城镇握手、原会话/选角代次及Native发送租约）。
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

        // 沿现有队伍门禁→本连接门禁→固定双方owner；不持门禁等网络写入。
        using var gates = await DispatchGateScope.EnterAsync(source.Context, source.Context.Stop);
        bool Current() => IsRegistered(source.Entry) && IsRegistered(target.Entry) &&
            ReferenceEquals(source.Entry.Current, source) && ReferenceEquals(target.Entry.Current, target) &&
            sender.Actor.IsCurrent() && recipient.Actor.IsCurrent() &&
            origin.Phase == SessionPhase.Town && destination.Phase == SessionPhase.Town &&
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
