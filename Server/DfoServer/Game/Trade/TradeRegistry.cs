using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;

namespace DfoServer.Game.Trade;

internal readonly record struct TradeParticipant(ushort CharacterId, long Generation, long SelectionEpoch);
internal readonly record struct TradeLine(ushort Slot, InventoryItem Item, int Count);
internal sealed record TradeOffer(uint Gold, ImmutableArray<TradeLine> Items);
internal readonly record struct TradeView(Guid Id, TradeParticipant First, TradeParticipant Second, bool Accepted, Func<bool> IsCurrent)
{
    public TradeParticipant Other(TradeParticipant participant) => participant == First ? Second : First;
}

internal sealed class TradeTicket(TradeParticipant first, TradeParticipant second, TradeOffer firstOffer, TradeOffer secondOffer)
{
    int status;
    internal Guid TradeId { get; init; }
    public TradeParticipant First { get; } = first;
    public TradeParticipant Second { get; } = second;
    public TradeOffer FirstOffer { get; } = firstOffer;
    public TradeOffer SecondOffer { get; } = secondOffer;
    public bool TryBeginCommit() => Interlocked.CompareExchange(ref status, 1, 0) == 0;
    internal bool TryCancel() => Interlocked.CompareExchange(ref status, -1, 0) == 0;
    public bool IsCancelled => Volatile.Read(ref status) == -1;
}

internal sealed class TradeRegistry
{
    sealed class Entry(TradeParticipant first, TradeParticipant second, uint token, DateTimeOffset expires, Action<TradeTicket>? expired)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public TradeParticipant First { get; } = first;
        public TradeParticipant Second { get; } = second;
        public uint Token { get; } = token;
        public DateTimeOffset Expires { get; } = expires;
        public Action<TradeTicket>? Expired { get; set; } = expired;
        public bool Accepted;
        public ITimer? Timeout;
        public readonly bool[] Locked = new bool[2];
        public readonly bool[] Confirmed = new bool[2];
        public readonly uint[] Gold = new uint[2];
        public readonly List<TradeLine>[] Items = [[], []];
        public TradeTicket? Ticket;
        int active = 1;
        public bool IsCurrent() => Volatile.Read(ref active) == 1;
        public void Invalidate() => Interlocked.Exchange(ref active, 0);
        public int Index(TradeParticipant participant) => participant == First ? 0 : participant == Second ? 1 : -1;
        public TradeTicket Snapshot() => new(First, Second, new(Gold[0], [.. Items[0]]), new(Gold[1], [.. Items[1]])) { TradeId = Id };
    }

    readonly object gate = new();
    readonly Dictionary<ushort, Entry> entries = [];

    public TradeView? Find(TradeParticipant participant)
    {
        lock (gate)
            return Find(participant, out var entry, out _)
                ? new TradeView(entry.Id, entry.First, entry.Second, entry.Accepted, entry.IsCurrent) : null;
    }

    // 每个角色仅保留最后一笔的标识（ushort 键）；即使下一笔也已结束，旧关闭包也不可复活。
    readonly Dictionary<ushort, Guid> latest = [];
    internal bool CanClose(TradeParticipant participant, TradeTicket ticket)
    {
        // 已进入提交但明确回滚的报价由 Complete 摘除，而非 TryCancel。这里只判归属，不推断成交结果。
        lock (gate) return (participant == ticket.First || participant == ticket.Second) &&
            latest.TryGetValue(participant.CharacterId, out var last) && last == ticket.TradeId &&
            !entries.ContainsKey(participant.CharacterId);
    }

    public bool Invite(TradeParticipant first, TradeParticipant second, uint token, TimeProvider clock,
        out Guid tradeId, Action<TradeTicket>? expired = null)
    {
        tradeId = Guid.Empty;
        Action? notify = null;
        try
        {
            lock (gate)
            {
                var now = clock.GetUtcNow();
                Expire(first.CharacterId, now, ref notify);
                Expire(second.CharacterId, now, ref notify);
                if (first.CharacterId == 0 || second.CharacterId == 0 || first.CharacterId == second.CharacterId ||
                    entries.ContainsKey(first.CharacterId) || entries.ContainsKey(second.CharacterId)) return false;
                var entry = new Entry(first, second, token, now.AddSeconds(30), expired);
                if (expired is not null)
                    entry.Timeout = clock.CreateTimer(_ => TimeoutTick(entry, clock), null,
                        Delay(entry, clock.GetUtcNow()), Timeout.InfiniteTimeSpan);
                entries.Add(first.CharacterId, entry);
                entries.Add(second.CharacterId, entry);
                latest[first.CharacterId] = latest[second.CharacterId] = tradeId = entry.Id;
                return true;
            }
        }
        finally { notify?.Invoke(); }
    }

    static TimeSpan Delay(Entry entry, DateTimeOffset now) =>
        TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling((entry.Expires - now).TotalMilliseconds)));

    void TimeoutTick(Entry entry, TimeProvider clock)
    {
        Action? notify = null;
        lock (gate)
        {
            if (!entry.IsCurrent() || entry.Accepted) return;
            var now = clock.GetUtcNow();
            if (now < entry.Expires) entry.Timeout?.Change(Delay(entry, now), Timeout.InfiniteTimeSpan);
            else Expire(entry.First.CharacterId, now, ref notify);
        }
        notify?.Invoke();
    }

    public bool Accept(TradeParticipant second, TradeParticipant first, TimeProvider clock,
        out uint token, out Guid tradeId, Guid? expected = null)
    {
        token = 0;
        tradeId = Guid.Empty;
        Action? notify = null;
        try
        {
            lock (gate)
            {
                if (!entries.TryGetValue(second.CharacterId, out var entry) || entry.First != first || entry.Second != second || entry.Accepted ||
                    expected is { } id && entry.Id != id) return false;
                if (Expire(second.CharacterId, clock.GetUtcNow(), ref notify)) return false;
                entry.Timeout?.Dispose();
                entry.Timeout = null;
                entry.Expired = null;
                entry.Accepted = true;
                token = entry.Token;
                tradeId = entry.Id;
                return true;
            }
        }
        finally { notify?.Invoke(); }
    }

    public bool Put(TradeParticipant participant, InventoryItem item, int count, out ushort slot, Guid? tradeId = null)
    {
        slot = 0;
        lock (gate)
        {
            if (!Editable(participant, tradeId, out var entry, out int index) || item.Uid <= 0 || count <= 0 || count > item.Core.Count)
                return false;
            var lines = entry.Items[index];
            int existing = lines.FindIndex(line => line.Item.Uid == item.Uid);
            if (existing >= 0)
            {
                slot = lines[existing].Slot;
                lines[existing] = new(slot, item, count);
                return true;
            }
            for (ushort candidate = 3; candidate <= 11; candidate++)
            {
                if (lines.Any(line => line.Slot == candidate)) continue;
                slot = candidate;
                lines.Add(new(slot, item, count));
                return true;
            }
            return false;
        }
    }

    public bool Take(TradeParticipant participant, ushort slot, out TradeLine line, Guid? tradeId = null,
        InventorySlot? destination = null, uint? itemId = null, uint? count = null, InventoryItem? currentItem = null)
    {
        line = default;
        lock (gate)
        {
            if (!Editable(participant, tradeId, out var entry, out int index)) return false;
            int position = entry.Items[index].FindIndex(item => item.Slot == slot);
            if (position < 0) return false;
            line = entry.Items[index][position];
            if (destination is { } expected && line.Item.Position != expected ||
                itemId is { } expectedItem && line.Item.Core.ItemId != expectedItem ||
                count is { } expectedCount && line.Count != expectedCount ||
                currentItem is not null && line.Item != currentItem) return false;
            entry.Items[index].RemoveAt(position);
            return true;
        }
    }

    public bool ChangeGold(TradeParticipant participant, uint amount, bool take, out uint gold, Guid? tradeId = null)
    {
        gold = 0;
        lock (gate)
        {
            if (!Editable(participant, tradeId, out var entry, out int index)) return false;
            if (take)
            {
                if (amount > entry.Gold[index]) return false;
                entry.Gold[index] -= amount;
            }
            else
            {
                if ((ulong)entry.Gold[index] + amount > uint.MaxValue) return false;
                entry.Gold[index] += amount;
            }
            gold = entry.Gold[index];
            return true;
        }
    }

    public bool Lock(TradeParticipant participant, out bool both, Guid? tradeId = null)
    {
        both = false;
        lock (gate)
        {
            if (!Editable(participant, tradeId, out var entry, out int index)) return false;
            entry.Locked[index] = true;
            both = entry.Locked[0] && entry.Locked[1];
            return true;
        }
    }

    public bool Confirm(TradeParticipant participant, out TradeTicket? ticket, Guid? tradeId = null)
    {
        ticket = null;
        lock (gate)
        {
            if (!Find(participant, out var entry, out int index) || tradeId is { } expected && entry.Id != expected || !entry.Accepted || entry.Ticket is not null ||
                !entry.Locked[0] || !entry.Locked[1] || entry.Confirmed[index]) return false;
            entry.Confirmed[index] = true;
            if (entry.Confirmed[0] && entry.Confirmed[1]) ticket = entry.Ticket = entry.Snapshot();
            return true;
        }
    }

    public TradeTicket? Cancel(TradeParticipant participant, Guid tradeId)
    {
        lock (gate)
        {
            if (!Find(participant, out var entry, out _) || entry.Id != tradeId) return null;
            return Terminate(entry);
        }
    }

    public void Complete(TradeTicket ticket)
    {
        lock (gate)
        {
            if (entries.TryGetValue(ticket.First.CharacterId, out var entry) && ReferenceEquals(entry.Ticket, ticket))
                Remove(entry);
        }
    }

    public bool Cancel(TradeTicket ticket)
    {
        lock (gate)
        {
            return entries.TryGetValue(ticket.First.CharacterId, out var entry) && ReferenceEquals(entry.Ticket, ticket) &&
                Terminate(entry) is not null;
        }
    }

    bool Find(TradeParticipant participant, out Entry entry, out int index)
    {
        if (entries.TryGetValue(participant.CharacterId, out var found) && (index = found.Index(participant)) >= 0)
        {
            entry = found;
            return true;
        }
        entry = null!;
        index = -1;
        return false;
    }

    bool Editable(TradeParticipant participant, Guid? tradeId, out Entry entry, out int index) =>
        Find(participant, out entry, out index) && (tradeId is null || entry.Id == tradeId) && entry.Accepted && entry.Ticket is null && !entry.Locked[index];

    // 调用者已在 gate 内确认原实例。提交与终止只允许一个胜者；携带原报价和 ID 出锁通知。
    TradeTicket? Terminate(Entry entry)
    {
        var ticket = entry.Ticket ?? entry.Snapshot();
        if (!ticket.TryCancel()) return null;
        Remove(entry);
        return ticket;
    }

    void Remove(Entry entry)
    {
        entry.Invalidate();
        entry.Timeout?.Dispose();
        entries.Remove(entry.First.CharacterId);
        entries.Remove(entry.Second.CharacterId);
    }

    bool Expire(ushort characterId, DateTimeOffset now, ref Action? notify)
    {
        if (!entries.TryGetValue(characterId, out var entry) || entry.Accepted || now < entry.Expires) return false;
        if (Terminate(entry) is not { } ticket) return false;
        if (entry.Expired is { } expired) notify += () => expired(ticket);
        return true;
    }
}
