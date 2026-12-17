using DfoServer.Game.Session;
using DfoServer.GameWorld.Channels;

namespace DfoServer.Game.Party;

internal readonly record struct DirectoryChange(ushort PartyId, long Revision, long Version,
    DirectoryPlace? OldPlace, DirectoryPlace? NewPlace, bool Roster, bool PanelOnly = false);

internal sealed partial class PartyService
{
    // 与 parties 共用 gate。只存名册引用，不在此锁内获取账号或计算场景。
    readonly Dictionary<ChannelIdentity, Dictionary<ushort, PartySnapshot>> directoryRows = [];
    readonly Dictionary<ChannelIdentity, Action<DirectoryChange>> directoryListeners = [];
    readonly Dictionary<(ChannelIdentity Channel, ushort Id), DirectoryChange> directoryDirty = [];
    long directoryVersion;

    static ChannelIdentity DirectoryChannel(PartySnapshot p) => p.Members.Single(m => m.Slot == p.Leader).Identity.Channel;

    void IndexDirectory(ushort id, PartySnapshot? next)
    {
        void Dirty(ChannelIdentity channel, long revision) => directoryDirty[(channel, id)] =
            new(id, revision, ++directoryVersion, null, null, true);
        if (parties.TryGetValue(id, out var old))
        {
            var channel = DirectoryChannel(old);
            var rows = directoryRows[channel];
            rows.Remove(id);
            if (rows.Count == 0) directoryRows.Remove(channel);
            Dirty(channel, old.Revision);
        }
        if (next is null) return;
        var key = DirectoryChannel(next);
        if (!directoryRows.TryGetValue(key, out var index)) directoryRows.Add(key, index = []);
        index[id] = next;
        Dirty(key, next.Revision);
    }

    internal void WatchDirectory(ChannelIdentity channel, Action<DirectoryChange> notify, bool add)
    {
        lock (gate)
        {
            var listeners = directoryListeners.GetValueOrDefault(channel);
            if (add) listeners += notify; else listeners -= notify;
            if (listeners is null) directoryListeners.Remove(channel);
            else directoryListeners[channel] = listeners;
        }
    }

    void FlushDirectory()
    {
        (Action<DirectoryChange>? Notify, DirectoryChange Change)[] batch;
        lock (gate)
        {
            if (directoryDirty.Count == 0) return;
            batch = directoryDirty.Select(x => (directoryListeners.GetValueOrDefault(x.Key.Channel), x.Value)).ToArray();
            directoryDirty.Clear();
        }
        foreach (var (notify, change) in batch) notify?.Invoke(change);
    }

    internal void DirectoryMoved(GameSession session, DirectoryPlace? before, DirectoryPlace? after)
    {
        if (before == after) return;
        DirectoryChange change;
        Action<DirectoryChange>? notify;
        lock (gate)
        {
            var channel = (before ?? after)!.Value.Channel;
            var destination = after?.Channel ?? channel;
            bool domainChanged = channel != destination || (before?.Raid ?? default) != (after?.Raid ?? default);
            PartySnapshot? Find(ChannelIdentity key) => directoryRows.TryGetValue(key, out var rows)
                ? rows.Values.FirstOrDefault(p => p.Settings.DirectoryVisible && p.Members.Any(m =>
                    (domainChanged || m.Slot == p.Leader) && ReferenceEquals(m.Actor.Session, session) && m.Actor.IsCurrent()))
                : null;
            var party = Find(channel) ?? (destination != channel ? Find(destination) : null);
            if (party is null) return;
            bool leader = party.Members.Any(m => m.Slot == party.Leader && ReferenceEquals(m.Actor.Session, session));
            change = new(party.Id, party.Revision, ++directoryVersion, before, after, false, PanelOnly: !leader);
            notify = directoryListeners.GetValueOrDefault(channel);
            if (destination != channel) notify += directoryListeners.GetValueOrDefault(destination);
        }
        notify?.Invoke(change);
    }

    internal PartySnapshot[] DirectoryRows(ChannelIdentity channel, out int total)
    {
        lock (gate)
        {
            total = parties.Count;
            return directoryRows.TryGetValue(channel, out var rows) ? [.. rows.Values] : [];
        }
    }

    // 本频道快照不包含异频道已复用的 ID。只为 known 中待删的行捕获占位，
    // 不把异频道名册列入候选；写泵仍须核对同一引用。
    internal PartySnapshot? ForeignOccupant(ChannelIdentity channel, ushort id)
    {
        lock (gate) return parties.TryGetValue(id, out var party) && DirectoryChannel(party) != channel ? party : null;
    }

    // null 也有含义：扫描时不存在的 ID 在真正写出删除前不能已被复用。
    internal bool CanRemoveDirectory(GameSession observer, ushort id, PartySnapshot? captured)
    {
        lock (gate)
        {
            if (!parties.TryGetValue(id, out var current)) return captured is null;
            return ReferenceEquals(current, captured) && current.Members.All(m => m.IsCurrent()) &&
                !current.Members.Any(m => ReferenceEquals(m.Actor.Session, observer));
        }
    }
}
