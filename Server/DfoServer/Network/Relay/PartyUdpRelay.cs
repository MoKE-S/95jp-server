using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DfoServer.Game.Party;
using DfoServer.Infrastructure;

namespace DfoServer.Network.Relay;

internal readonly record struct UdpRelayGroup(ushort PartyId, Guid ArenaInstance)
{
    internal static UdpRelayGroup Party(ushort id) => new(id, Guid.Empty);
    internal static UdpRelayGroup Arena(Guid instance) => new(0, instance);
}

internal enum PartyRelayMode { Off, Auto, On }

internal readonly record struct UdpRelayMemberIdentity(object Session, ushort Actor, long SelectionEpoch);

internal sealed record UdpRelayParticipant(object Session, ushort Actor, long Epoch, Func<bool> Current, string? Account = null, long SelectionEpoch = 0)
{
    internal UdpRelayMemberIdentity Identity => new(Session, Actor, SelectionEpoch);
}

internal sealed partial class PartyUdpRelay : IAsyncDisposable
{
    const int SocketBufferBytes = 1024 * 1024;
    const int RebindIdleMs = 2000;
    const int RetiredSourceMs = 30_000;
    const int RetiredSourceLimit = 4096;
    readonly object gate = new();
    readonly IPAddress listen;
    readonly int[] pool;
    Port[] ports = [];
    readonly uint advertised;
    readonly Dictionary<object, Peer> peers = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<UdpRelayGroup, Group> groups = [];
    readonly TimeProvider clock;
    readonly ServerLog? log;
    readonly CancellationTokenSource stop = new();
    Task[] loops = [];
    long learned, forwarded, learningDrops;

    readonly record struct Source(uint Address, ushort Port)
    {
        internal IPEndPoint EndPoint() => new(new IPAddress(Address), Port);
    }

    // UDP 正文不带局次。已学习的完整源与只发布未收包的方向都必须随原局退休。
    readonly record struct Direction(UdpRelayGroup Key, Guid Generation, ushort From, ushort To);
    readonly record struct RetiredSource(object Session, Direction Path, long At);

    sealed class Port(Socket socket)
    {
        internal readonly Socket Socket = socket;
        internal readonly ushort Number = checked((ushort)((IPEndPoint)socket.LocalEndPoint!).Port);
        internal readonly ConcurrentDictionary<Source, Binding> Routes = new();
        internal readonly ConcurrentDictionary<Source, RetiredSource> Retired = new();
        internal readonly ConcurrentDictionary<uint, long> RetiredPublished = new();
        // 只在 gate 内访问；同 IP 的普通队退出不能缩短或延长决斗的隔离期。
        internal readonly Dictionary<uint, (Direction Path, long At)> ArenaRetired = [];
    }

    sealed record Peer(uint Address, ushort ReportedPort, byte Nat);

    sealed class Group(UdpRelayGroup key, Guid generation)
    {
        internal readonly UdpRelayGroup Key = key;
        internal readonly Guid Generation = generation;
        internal readonly object Gate = new();
        internal Member?[] ByPort = [];
    }

    sealed class Member(Group group, UdpRelayParticipant participant, Peer peer, int index, int portCount)
    {
        internal readonly Group Group = group;
        internal readonly UdpRelayParticipant Participant = participant;
        internal Peer Peer = peer;
        internal readonly int Index = index;
        internal readonly Binding?[] Sources = new Binding?[portCount];
        internal readonly ushort?[] Published = new ushort?[portCount];
        internal bool Active = true;
        internal bool IsCurrent => Active && Participant.Current();
    }

    sealed class Binding(Member member, Member target, Source source, long now)
    {
        internal readonly Member Member = member, Target = target;
        internal readonly Source Source = source;
        internal readonly IPEndPoint EndPoint = source.EndPoint();
        internal long Seen = now;
    }

    internal PartyUdpRelay(IPAddress listen, IPAddress advertised, int[] pool, TimeProvider? clock = null, ServerLog? log = null, bool auto = false, bool shadow = false)
    {
        this.listen = listen;
        this.pool = pool;
        this.advertised = AddressValue(advertised);
        this.clock = clock ?? TimeProvider.System;
        this.log = log;
        partyMode = auto ? PartyRelayMode.Auto : PartyRelayMode.On;
        if (shadow) shadowNat = new (long, long)[256];
    }

    internal ushort[] PortNumbers => ports.Select(port => port.Number).ToArray();

    internal void Start()
    {
        var opened = new List<Port>(pool.Length);
        try
        {
            foreach (int number in pool)
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    socket.ExclusiveAddressUse = true;
                    socket.ReceiveBufferSize = SocketBufferBytes;
                    socket.SendBufferSize = SocketBufferBytes;
                    socket.Bind(new IPEndPoint(listen, number));
                    opened.Add(new Port(socket));
                }
                catch (SocketException error)
                {
                    socket.Dispose();
                    throw new IOException($"无法绑定 UDP 中继端口 {number}", error);
                }
            }
        }
        catch
        {
            foreach (var port in opened) port.Socket.Dispose();
            throw;
        }
        ports = opened.ToArray();
        loops = ports.Select((port, index) => ReceiveAsync(port, index, stop.Token)).ToArray();
        log?.Write("party_udp_relay_started", new { Ports = PortNumbers, Address = new IPAddress(advertised).ToString() });
    }

    internal void Observe(object session, IPAddress address, ushort reportedPort, byte nat = 0)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return;
        lock (gate)
        {
            var peer = new Peer(AddressValue(address), reportedPort, nat);
            peers[session] = peer;
            foreach (var group in groups.Values)
                lock (group.Gate)
                    foreach (var member in group.ByPort)
                        if (member is not null && ReferenceEquals(member.Participant.Session, session))
                            member.Peer = peer;
        }
    }

    internal void Forget(object session)
    {
        lock (gate)
        {
            peers.Remove(session);
            ForgetAuto(session);
            foreach (var group in groups.Values)
                lock (group.Gate)
                    foreach (var member in group.ByPort)
                        if (member is not null && ReferenceEquals(member.Participant.Session, session))
                            Remove(member);
        }
    }

    internal void SetRoster(UdpRelayGroup key, Guid generation, UdpRelayParticipant[] roster)
    {
        lock (gate)
        {
            groups.TryGetValue(key, out var group);
            if (group is not null && (group.Generation != generation || roster.Length < 2 || roster.Length > ports.Length))
            {
                lock (group.Gate)
                    foreach (var member in group.ByPort)
                        if (member is not null) Remove(member);
                groups.Remove(key);
                log?.Write("party_udp_relay_group_released", new { key.PartyId, key.ArenaInstance, Counters = ReadCounters() });
                group = null;
            }
            if (roster.Length < 2 || roster.Length > ports.Length) return;
            if (group is null)
            {
                group = new Group(key, generation) { ByPort = new Member?[ports.Length] };
                groups.Add(key, group);
            }
            lock (group.Gate)
            {
                foreach (var existing in group.ByPort)
                    if (existing is not null && !roster.Any(row => SameParticipant(existing.Participant, row)))
                        Remove(existing);
                foreach (var participant in roster)
                {
                    if (!peers.TryGetValue(participant.Session, out var peer) ||
                        group.ByPort.Any(member => member is not null && SameParticipant(member.Participant, participant)))
                        continue;
                    int index = ChoosePort(group, participant, peer, roster);
                    if (index < 0)
                    {
                        // 没有安全入口时不可留下半组可学习的路由。下一次名册更新仍可重试。
                        foreach (var row in group.ByPort) if (row is not null) Remove(row);
                        groups.Remove(key);
                        return;
                    }
                    group.ByPort[index] = new Member(group, participant, peer, index, ports.Length);
                }
            }
        }
    }

    static bool SameParticipant(UdpRelayParticipant a, UdpRelayParticipant b) =>
        ReferenceEquals(a.Session, b.Session) && a.Epoch == b.Epoch && a.Actor == b.Actor && a.SelectionEpoch == b.SelectionEpoch;

    int ChoosePort(Group group, UdpRelayParticipant participant, Peer peer, UdpRelayParticipant[] roster)
    {
        // 优先让同公网 IP 的现有队伍和新队伍使用不同的目标端口，满池时继续复用。
        Span<int> costs = stackalloc int[ports.Length];
        costs.Clear();
        foreach (var other in groups.Values)
        {
            if (ReferenceEquals(group, other)) continue;
            foreach (var member in other.ByPort)
                if (member is not null && other.ByPort.Any(row => row is not null && row.Index != member.Index && row.Peer.Address == peer.Address))
                    costs[member.Index]++;
        }
        int best = -1;
        for (int i = 0; i < costs.Length; i++)
            if (group.ByPort[i] is null && !LegacyConflicts(group, participant, peer, i, roster) && (best == -1 || costs[i] < costs[best]))
                best = i;
        return best;
    }

    void Remove(Member member)
    {
        member.Active = false;
        var group = member.Group;
        group.ByPort[member.Index] = null;
        for (int i = 0; i < ports.Length; i++) Retire(member, i, retirePublished: true);
        // 旧目标槽的入站绑定随目标一起退休，不能被下一个成员继承。
        foreach (var other in group.ByPort)
            if (other is not null) Retire(other, member.Index, retirePublished: true);
    }

    void Retire(Member member, int index, bool retirePublished = false)
    {
        var port = ports[index];
        long now = Now();
        Direction Path(ushort target) => new(member.Group.Key, member.Group.Generation, member.Participant.Actor, target);
        if (retirePublished && member.Published[index] is { } target)
        {
            member.Published[index] = null;
            port.RetiredPublished[member.Peer.Address] = now;
            if (member.Group.Key.ArenaInstance != Guid.Empty)
                port.ArenaRetired[member.Peer.Address] = (Path(target), now);
        }
        if (member.Sources[index] is not { } prior) return;
        member.Sources[index] = null;
        port.Routes.TryRemove(prior.Source, out _);
        var path = Path(prior.Target.Participant.Actor);
        if (retirePublished && path.Key.ArenaInstance != Guid.Empty)
            port.ArenaRetired[prior.Source.Address] = (path, now);
        if (port.Retired.Count >= RetiredSourceLimit) PruneRetired(port, now);
        if (port.Retired.Count < RetiredSourceLimit)
            port.Retired[prior.Source] = new(member.Participant.Session, path, now);
    }

    internal PartyEndpointRow[] Rewrite(UdpRelayGroup key, PartyEndpointRow[] rows, Guid generation = default, object? recipient = null)
    {
        lock (gate)
        {
            if (!groups.TryGetValue(key, out var group) || group.Generation != generation || rows.Length < 2)
                return rows;
            Member? recipientMember = null;
            if (recipient is not null)
            {
                recipientMember = Array.Find(group.ByPort, member => ReferenceEquals(member?.Participant.Session, recipient));
                if (recipientMember is null || !recipientMember.IsCurrent) return rows;
            }
            var rewritten = new PartyEndpointRow[rows.Length];
            var members = new Member[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                var member = Array.Find(group.ByPort, member => member?.Participant.Actor == row.Actor);
                // 整组使用同一种寻址方式，部分成员缺失时沿用已上报端点。
                if (member is null || !member.IsCurrent) return rows;
                members[i] = member;
                rewritten[i] = row with { Endpoint = row.Endpoint with
                {
                    InnerAddress = advertised, OuterAddress = advertised, Port = ports[member.Index].Number
                } };
            }
            // 投影可能立即入队。先标记已通告的有向入口，覆盖发送与退休交错的窗口。
            if (recipientMember is not null) MarkPublished(recipientMember);
            else
                foreach (var source in members) MarkPublished(source);

            void MarkPublished(Member source)
            {
                foreach (var target in members)
                    if (!ReferenceEquals(source, target)) source.Published[target.Index] = target.Participant.Actor;
            }
            return rewritten;
        }
    }

    async Task ReceiveAsync(Port port, int ingress, CancellationToken cancel)
    {
        var buffer = new byte[65507];
        var address = new SocketAddress(AddressFamily.InterNetwork);
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                int length = await port.Socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, address, cancel);
                var source = new Source(BinaryPrimitives.ReadUInt32LittleEndian(address.Buffer.Span.Slice(4, 4)),
                    BinaryPrimitives.ReadUInt16BigEndian(address.Buffer.Span.Slice(2, 2)));
                long now = Now();
                if (TryReceiveAuto(ingress, source, buffer.AsMemory(0, length), now, cancel, out var send))
                {
                    await send;
                    continue;
                }
                if (!port.Routes.TryGetValue(source, out var route))
                {
                    route = Learn(port, ingress, source, now);
                    if (route is null)
                    {
                        Interlocked.Increment(ref learningDrops);
                        continue;
                    }
                }
                await ForwardAsync(route, ingress, buffer.AsMemory(0, length), now, cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or
                SocketError.ConnectionRefused or SocketError.MessageSize) { }
            catch (SocketException error)
            {
                log?.Write("party_udp_relay_receive_error", new { Port = port.Number, Code = error.SocketErrorCode });
                await Task.Delay(100, cancel).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    Binding? Learn(Port port, int ingress, Source source, long now)
    {
        lock (gate)
        {
            if (port.Routes.TryGetValue(source, out var existing)) return existing;
            // 满池共用入口时，另一局可能在本组分配后才退休。迟到包未必有精确源端口记录；
            // 仅阻止同地址、同入口的歧义新学习，不撤销上方已命中的合法绑定。
            if (port.ArenaRetired.TryGetValue(source.Address, out var arena) && now - arena.At < RetiredSourceMs) return null;
            if (AutoOwnsEntry(source.Address, ingress)) return null;
            bool isRetired = port.Retired.TryGetValue(source, out var retired) && now - retired.At < RetiredSourceMs;
            object? reportingSession = null;
            foreach (var (session, peer) in peers)
            {
                if (peer.Address != source.Address || peer.ReportedPort != source.Port) continue;
                if (reportingSession is not null)
                {
                    // 重复上报端口只使该提示失效，仍可利用已学路由或唯一候选。
                    reportingSession = null;
                    break;
                }
                reportingSession = session;
            }

            Member? known = null, candidate = null, reported = null;
            int possible = 0;
            foreach (var group in groups.Values)
            {
                var target = group.ByPort[ingress];
                foreach (var member in group.ByPort)
                {
                    if (member is null || member.Peer.Address != source.Address || !member.IsCurrent) continue;
                    if (member.Sources.Any(binding => binding?.Source == source))
                    {
                        if (known is not null && !ReferenceEquals(known, member)) return null;
                        known = member;
                    }
                    if (target is null || !target.IsCurrent || ReferenceEquals(member, target)) continue;
                    possible++;
                    candidate = member;
                    if (ReferenceEquals(member.Participant.Session, reportingSession)) reported = member;
                }
            }
            // 不透明 UDP 没有会话凭据。同 IP、同入口的新来源必须能唯一关联到当前成员。
            var sender = known ?? (reportingSession is not null ? reported : possible == 1 ? candidate : null);
            if (sender is null || sender.Group.ByPort[ingress] is not { } recipient ||
                ReferenceEquals(sender, recipient) || !recipient.IsCurrent) return null;
            // 普通组队仍允许同会话重学。决斗即使复用同一 socket，也不能借上一局身份重学。
            if (isRetired && (!ReferenceEquals(sender.Participant.Session, retired.Session) ||
                (retired.Path.Key.ArenaInstance != Guid.Empty || sender.Group.Key.ArenaInstance != Guid.Empty) &&
                retired.Path != new Direction(sender.Group.Key, sender.Group.Generation, sender.Participant.Actor, recipient.Participant.Actor)))
                return null;
            lock (sender.Group.Gate)
            {
                if (sender.Sources[ingress] is { } prior)
                {
                    if (now - prior.Seen < RebindIdleMs) return null;
                    Retire(sender, ingress);
                }
                var binding = new Binding(sender, recipient, source, now);
                sender.Sources[ingress] = binding;
                port.Routes[source] = binding;
                Interlocked.Increment(ref learned);
                return binding;
            }
        }
    }

    async ValueTask ForwardAsync(Binding route, int ingress, ReadOnlyMemory<byte> payload, long now, CancellationToken cancel)
    {
        ValueTask<int> sent;
        lock (route.Member.Group.Gate)
        {
            if (!route.Member.IsCurrent || !route.Target.IsCurrent ||
                !ReferenceEquals(route.Member.Sources[ingress], route)) return;
            route.Seen = now;
            int egress = route.Member.Index;
            // 对称 NAT 可能按服务器端口映射。以接收者之前打到这个出站端口的真实来源为准。
            if (route.Target.Sources[egress] is not { } reverse || !ReferenceEquals(reverse.Member, route.Target) ||
                !ReferenceEquals(reverse.Target, route.Member)) return;
            sent = ports[egress].Socket.SendToAsync(payload, SocketFlags.None, reverse.EndPoint, cancel);
        }
        try
        {
            await sent;
            Interlocked.Increment(ref forwarded);
        }
        catch (SocketException) { } // UDP 发送失败由客户端的下一个数据报自然重试。
    }

    object ReadCounters() => new
    {
        Learned = Interlocked.Read(ref learned),
        Forwarded = Interlocked.Read(ref forwarded),
        LearningDrops = Interlocked.Read(ref learningDrops)
    };

    static void PruneRetired(Port port, long now)
    {
        foreach (var row in port.Retired.Where(row => now - row.Value.At >= RetiredSourceMs).ToArray())
            port.Retired.TryRemove(row.Key, out _);
    }

    static uint AddressValue(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out _)) throw new ArgumentException("需要 IPv4 地址", nameof(address));
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    long Now() => (long)clock.GetElapsedTime(0, clock.GetTimestamp()).TotalMilliseconds;

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await Task.WhenAll(loops); }
        finally
        {
            foreach (var port in ports) port.Socket.Dispose();
            stop.Dispose();
            log?.Write("party_udp_relay_stopped", ReadCounters());
        }
    }
}
