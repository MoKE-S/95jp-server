using DfoServer.Game;
using DfoServer.Game.Accounts;
using DfoServer.Network.Builders;
using System.Threading.Channels;

namespace DfoServer.Network;

internal readonly record struct TownActorStamp(long Generation, long Selection, Game.Session.SocialAppearance Appearance);
internal sealed record RemoteTownActor(ushort Id, long Membership, ReadOnlyMemory<byte> Actor, ReadOnlyMemory<byte> State, ReadOnlyMemory<byte> Position, Func<bool> Visible)
{
    internal TownActorStamp Stamp { get; init; }
    public ReadOnlyMemory<byte> Area { get; init; }
    public ReadOnlyMemory<byte> GuildAura { get; init; }
    public IReadOnlyList<byte[]> EchonSets { get; init; } = [];
}
internal enum SceneActorClear { Delete, Preserve, Hide }
// 一个连接只有一个写入泵；账号 gate 内只入队，网络等待及日志在泵内执行。
internal sealed class GameConnectionSender : IAsyncDisposable
{
    // 按包体及帧头计费，包含活动消息；共享包体在每个接收连接独立计费。
    internal const long MaxPendingBytes = 2 * 1024 * 1024;
    // CMD870：7个内容帧、1094个实体槽排序锁、1个锁列表及末尾ACK。
    internal const int MaxBatchFrames = 1103;
    internal readonly record struct BatchFrame(byte Kind, ushort Opcode, ReadOnlyMemory<byte> Body, string Action, bool Protected = false, Action? AfterWritten = null);
    sealed record Batch(BatchFrame[] Frames, Func<bool> Current, TaskCompletionSource<bool>? Done, bool RecoverExpiredScope);
    sealed record Output(byte Kind, ushort Opcode, byte[] Body, string Action, TaskCompletionSource? Done = null, Func<bool>? CanSend = null, bool Protected = false, Action? Written = null, Func<byte[]?>? Prepare = null, Action? AfterWritten = null, bool AllowShorter = false);
    sealed record Message(long Epoch, Output? Own = null, RemoteTownActor? Enter = null, RemoteTownActor? Move = null,
        (ushort Id, long Membership, byte[]? Effect, Func<bool>? Current, byte[]? Prepare, byte[]? DestinationArea, bool HideActor, Action<TownActorStamp>? Handoff)? Leave = null,
        TaskCompletionSource? Barrier = null, RemoteTownActor? Refresh = null, SceneActorClear Actors = SceneActorClear.Delete, long Bytes = 0, bool IsClear = false,
        Batch? Batch = null, SceneChunk? Chunk = null)
    {
        internal PumpSample? Timing { get; set; }
        internal Action<ushort, TownActorStamp>? Preserve { get; init; }
    }
    sealed record PumpSample(DirectoryMetrics.HotSelection Selection, long Enqueued);
    internal object? DiagnosticKey { get; } = DirectoryMetrics.Enabled ? new() : null;
    readonly AccountOwners.Lease owner;
    readonly Stream stream;
    readonly CancellationTokenSource connection;
    readonly Action<byte, ushort, ushort, ReadOnlyMemory<byte>, string> sent;
    readonly Action<byte[]>? capture;
    readonly Action<string, Exception?>? failed;
    int failureReported;
    readonly Channel<Message> queue = Channel.CreateBounded<Message>(new BoundedChannelOptions(256) { SingleReader = true, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait });
    readonly object queueGate = new();
    readonly Dictionary<ushort, (long Membership, TownActorStamp Stamp)> known = [];
    readonly Task pump;
    readonly Lazy<Task> cancellation;
    readonly AsyncLocal<Func<Func<bool>>?> queuedPublication = new();
    ushort sequence;
    long epoch;
    long pendingBytes;
    int dungeonSceneWritten;
    bool closed;
    public GameConnectionSender(AccountOwners.Lease owner, Stream stream, CancellationTokenSource connection, ushort sequence, Action<byte, ushort, ushort, ReadOnlyMemory<byte>, string> sent, Action<byte[]>? capture = null, Action<string, Exception?>? failed = null)
    {
        this.owner = owner;
        this.stream = stream;
        this.connection = connection;
        this.sequence = sequence;
        this.sent = sent;
        this.capture = capture;
        this.failed = failed;
        cancellation = new(CancelConnection);
        pump = Run();
    }

    public long Epoch => Volatile.Read(ref epoch);
    // 仅记录本连接实际写出的原生场景；不代表Session业务状态或副本准入。
    internal bool DungeonSceneWritten => Volatile.Read(ref dungeonSceneWritten) != 0;
    internal bool IsPublicationQueued => queuedPublication.Value is not null;
    public long PendingBytes { get { lock (queueGate) return pendingBytes; } }

    public int PendingMoves
    {
        get
        {
            lock (queueGate)
                return pendingMoves;
        }
    }

    public Task Send(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null, Action? afterWritten = null)
    {
        if (queuedPublication.Value is { } current) return QueuePublished(kind, opcode, body, action, canSend, current(), afterWritten: afterWritten);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new(Epoch, new(kind, opcode, body, action, done, canSend, AfterWritten: afterWritten))))
            done.TrySetException(new IOException("Game send queue unavailable"));
        return done.Task;
    }

    public Task SendProtected(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null)
    {
        if (queuedPublication.Value is { } current) return QueuePublished(kind, opcode, body, action, canSend, current(), true);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new(Epoch, new(kind, opcode, body, action, done, canSend, Protected: true))))
            done.TrySetException(new IOException("Game send queue unavailable"));
        return done.Task;
    }

    // 自然区域共同入场必须区分真实写帧与守卫失效后的静默跳过。
    internal async Task<bool> SendConfirmedAsync(byte kind, ushort opcode, byte[] body, string action, Func<bool> canSend)
    {
        bool written = false;
        var outer = queuedPublication.Value?.Invoke();
        bool Current() => (outer?.Invoke() ?? true) && canSend();
        if (!owner.Execute(Current)) return false;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new(Epoch, new(kind, opcode, body, action, done, Current, Written: () => written = true))))
            done.TrySetException(new IOException("Game send queue unavailable"));
        await done.Task;
        return written;
    }

    // 原生只读快照排队后仍须复核目录及角色；不改变已提交奖励的原发布语义。
    internal Task SendProtectedRevalidated(byte kind, ushort opcode, byte[] body, string action, Func<bool> canSend)
    {
        if (queuedPublication.Value is not { } captureCurrent) return SendProtected(kind, opcode, body, action, canSend);
        var outer = captureCurrent();
        bool Current() => outer() && canSend();
        if (!owner.Execute(Current)) return Task.CompletedTask;
        return Enqueue(new(Epoch, new(kind, opcode, body, action, CanSend: Current, Protected: true)))
            ? Task.CompletedTask : Task.FromException(new IOException("Game send queue unavailable"));
    }

    // Written仅用于成功写帧后的本人owner内展示记账，不得执行网络等待或SQL。
    public void Post(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null, Action? written = null) =>
        TryPost(kind, opcode, body, action, canSend, written);

    // 返回的是有界队列接收状态，不表示网络已经写出或客户端已经显示。
    // afterWritten在写成功且退出本人owner后同步调用；不得等待网络/SQL，可发布已提交领域变化。
    internal bool TryPost(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null, Action? written = null, Action? afterWritten = null) =>
        Enqueue(new(Epoch, new(kind, opcode, body, action, CanSend: canSend, Written: written, AfterWritten: afterWritten)));

    // 默认固定长度；变长快照可显式按上限预算。泵内不得执行SQL或网络等待，null代表原身份失效。
    internal void PostPrepared(byte kind, ushort opcode, int bodyLength, Func<byte[]?> prepare, string action, Func<bool> canSend,
        bool allowShorter = false, Action? written = null)
    {
        if (bodyLength is < 0 or > 65520) throw new ArgumentOutOfRangeException(nameof(bodyLength));
        Enqueue(new(Epoch, new(kind, opcode, new byte[bodyLength], action, CanSend: canSend, Prepare: prepare, AllowShorter: allowShorter, Written: written)));
    }

    // 共享副本先完整规划并提交；发布只入原有有界发送队列，不持队伍/连接门禁等待慢客户端。
    // 原回执守卫在入队时复核；泵复核原会话，后续合法revision不能吞掉已提交的奖励帧。
    public IDisposable QueuePublication(Func<bool> current) => QueuePublication(() => current);

    public IDisposable QueuePublication(Func<Func<bool>> captureCurrent)
    {
        var previous = queuedPublication.Value;
        queuedPublication.Value = captureCurrent;
        return new PublicationScope(() => queuedPublication.Value = previous);
    }

    sealed class PublicationScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    Task QueuePublished(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend, Func<bool> current, bool protectedFrame = false, Action? afterWritten = null)
    {
        // 本人已提交消息必须在FIFO中的后续清场前写出；不能因同一命令推进场景就丢掉传送效果或奖励。
        var message = new Message(Epoch, new(kind, opcode, body, action, CanSend: current, Protected: protectedFrame, AfterWritten: afterWritten));
        var admission = Admit(message, body.Length + 16L, () => current() && (canSend?.Invoke() ?? true));
        if (admission != Admission.Unavailable) return Task.CompletedTask;
        RejectQueue(message);
        return Task.FromException(new IOException("Game send queue unavailable"));
    }

    // 共享分派只承诺准入；普通调用等待全批实际写完，保持原Send的等待边界。
    internal Task SendBatch(IReadOnlyList<BatchFrame> frames, Func<bool> canAdmit, Func<bool> current, bool recoverExpiredScope = false)
    {
        var done = QueueBatch(frames, canAdmit, current, confirm: !IsPublicationQueued, recoverExpiredScope: recoverExpiredScope);
        return done is null ? Task.CompletedTask : done;
    }

    internal void PostBatch(IReadOnlyList<BatchFrame> frames, Func<bool> canAdmit, Func<bool> current, bool recoverExpiredScope = false) =>
        QueueBatch(frames, canAdmit, current, confirm: false, postOnly: true, recoverExpiredScope: recoverExpiredScope);

    // true仅代表全批写完；开始前scope失效返回false，部分写出或队列失败均异常。
    internal Task<bool> SendBatchConfirmedAsync(IReadOnlyList<BatchFrame> frames, Func<bool> canAdmit, Func<bool> current) =>
        QueueBatch(frames, canAdmit, current, confirm: true) ?? Task.FromResult(false);

    Task<bool>? QueueBatch(IReadOnlyList<BatchFrame> frames, Func<bool> canAdmit, Func<bool> current, bool confirm, bool postOnly = false, bool recoverExpiredScope = false)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(canAdmit);
        ArgumentNullException.ThrowIfNull(current);
        int count = frames.Count;
        if (count is < 1 or > MaxBatchFrames) throw new InvalidDataException("Game batch frame bounds");
        long bytes = 0;
        // 大集合构造与复制均在账号锁和queueGate之外，入队后不借用调用者的可写数组。
        var frozen = new BatchFrame[count];
        for (int i = 0; i < frozen.Length; i++)
        {
            var frame = frames[i];
            if (frame.Kind > 1 || frame.Body.Length > 65520) throw new InvalidDataException("Frame bounds");
            bytes = checked(bytes + frame.Body.Length + 16L);
            if (bytes > MaxPendingBytes)
            {
                RejectQueue(new(Epoch));
                throw new IOException("Game send batch byte budget exceeded");
            }
            frozen[i] = frame with { Body = frame.Body.ToArray() };
        }
        var outer = queuedPublication.Value?.Invoke();
        bool Current() => !connection.IsCancellationRequested && (outer?.Invoke() ?? true) && current();
        var done = confirm ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var message = new Message(Epoch, Batch: new(frozen, Current, done, recoverExpiredScope));
        var admission = Admit(message, bytes, () => Current() && canAdmit(), rejectCanceled: true, postOnly: postOnly);
        if (admission == Admission.Stale) return Task.FromResult(false);
        if (admission == Admission.Accepted) return done?.Task;
        RejectQueue(message);
        if (!postOnly) throw new IOException("Game send queue unavailable");
        return Task.FromResult(false);
    }

    enum Admission { Stale, Accepted, Unavailable }

    // 本人owner→发送锁；receipt复验与准入之间不得插入另一次资产提交。
    Admission Admit(Message message, long bytes, Func<bool> current, bool rejectCanceled = false, bool postOnly = false)
    {
        // 名册广播通过接收者初筛后，对方仍可能退出或被接管。在原账号锁内判定过期，不影响下一位接收者。
        return postOnly ? owner.ExecuteForPublication(EnqueueCurrent, Admission.Stale) : owner.Execute(EnqueueCurrent);

        Admission EnqueueCurrent()
        {
            // 批次取消是发送失败；不能与仍存活连接的过时scope零帧跳过混淆。
            if (!current()) return rejectCanceled && connection.IsCancellationRequested ? Admission.Unavailable : Admission.Stale;
            lock (queueGate)
                return TryEnqueue(message with { Bytes = bytes }, bytes) ? Admission.Accepted : Admission.Unavailable;
        }
    }

    public Task ClearScene(SceneActorClear actors = SceneActorClear.Delete)
    {
        long next = Interlocked.Increment(ref epoch);
        var done = queuedPublication.Value is null ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var preserve = actors == SceneActorClear.Preserve ? CaptureTownPreserve?.Invoke() : null;
        if (!Enqueue(new(next, Barrier: done, Actors: actors, IsClear: true) { Preserve = preserve }))
        {
            var failure = new IOException("Game scene clear queue unavailable");
            if (done is null) return Task.FromException(failure);
            done.TrySetException(failure);
        }
        return done?.Task ?? Task.CompletedTask;
    }

    // 退出应答必须实际写出；调用方释放共享门禁后等待，不额外发送网络帧或清场。
    public Task DrainAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new(Epoch, Barrier: done)))
            done.TrySetException(new IOException("Game send queue unavailable"));
        return done.Task;
    }

    public void InvalidateScene() => Interlocked.Increment(ref epoch);
    public void Enter(RemoteTownActor actor) => Enqueue(new(Epoch, Enter: actor));
    public void Refresh(RemoteTownActor actor) => Enqueue(new(Epoch, Refresh: actor));
    public void Leave(ushort id, long membership, byte[]? departureEffect = null, Func<bool>? current = null,
        byte[]? prepareEffect = null, byte[]? destinationArea = null, bool hideActor = false) =>
        Enqueue(new(Epoch, Leave: (id, membership, departureEffect, current, prepareEffect, destinationArea, hideActor,
            destinationArea is null || hideActor ? null : CaptureTownDeparture?.Invoke(id))));
    public void Move(RemoteTownActor actor) => Enqueue(new(Epoch, Move: actor));

    // 仅限伴随入场的可靠通知；与角色共用队列块，不参与替换。
    internal Func<long>? TownActorSelection { get; set; }
    internal Func<ushort, Action<TownActorStamp>?>? CaptureTownDeparture { get; set; }
    internal Func<Action<ushort, TownActorStamp>?>? CaptureTownPreserve { get; set; }
    internal Action<ushort, TownActorStamp>? TownActorPreserved { get; set; }
    internal Action<ushort>? TownActorRemoved { get; set; }
    internal void PostScene(ushort opcode, byte[] body, string action, Func<bool> current, Action? written = null) =>
        Enqueue(new(Epoch, new(0, opcode, body, action, CanSend: current, AfterWritten: written)), sceneNotice: true);

    // queueGate 保护尚未交给泵的块。一个块至多 32 个动作（包括每个单独的附加通知）。
    // 可靠消息封住替换窗口；不同块只按原 FIFO 顺序消费，泵取走后不可再改。
    const int SceneChunkSize = 32;
    sealed class SceneChunk
    {
        internal readonly List<Message> Entries = [];
        internal long Bytes;
    }
    readonly record struct DisplayKey(long Epoch, ushort Id, long Membership, bool Refresh);
    readonly Dictionary<DisplayKey, (SceneChunk Chunk, int Index)> replaceable = [];
    SceneChunk? tail;
    int pendingMoves;
    internal int PendingMessages => queue.Reader.Count;

    static DisplayKey? Replacement(Message message)
    {
        // 公会光环可能是显式清除，套装可能带多条独立通知，不用后续普通快照覆盖。
        if (message.Move is { } move) return new(message.Epoch, move.Id, move.Membership, false);
        if (message.Refresh is { GuildAura.IsEmpty: true, EchonSets.Count: 0 } refresh)
            return new(message.Epoch, refresh.Id, refresh.Membership, true);
        return null;
    }

    bool QueueScene(Message message)
    {
        if (closed || connection.IsCancellationRequested) return false;
        var key = Replacement(message);
        if (key is { } id && replaceable.TryGetValue(id, out var slot))
        {
            long delta = message.Bytes - slot.Chunk.Entries[slot.Index].Bytes;
            if (delta > MaxPendingBytes - pendingBytes) return false;
            slot.Chunk.Entries[slot.Index] = message;
            slot.Chunk.Bytes += delta;
            pendingBytes += delta;
            if (DirectoryMetrics.Enabled) DirectoryMetrics.Add(id.Refresh ? "scene.refreshMerged" : "scene.moveMerged");
            return true;
        }
        if (message.Bytes > MaxPendingBytes - pendingBytes) return false;
        if (tail is null || tail.Entries.Count == SceneChunkSize)
        {
            var chunk = new SceneChunk();
            if (!TryEnqueue(new(message.Epoch, Chunk: chunk), 0)) return false;
            tail = chunk;
        }
        if (key is { } display) replaceable.Add(display, (tail, tail.Entries.Count));
        else replaceable.Clear();
        if (message.Move is not null) pendingMoves++;
        tail.Entries.Add(message);
        tail.Bytes += message.Bytes;
        pendingBytes += message.Bytes;
        return true;
    }

    long Detach(SceneChunk chunk)
    {
        if (ReferenceEquals(tail, chunk)) tail = null;
        for (int i = 0; i < chunk.Entries.Count; i++)
        {
            var item = chunk.Entries[i];
            if (item.Move is not null) pendingMoves--;
            if (Replacement(item) is { } key && replaceable.TryGetValue(key, out var slot) &&
                ReferenceEquals(slot.Chunk, chunk) && slot.Index == i) replaceable.Remove(key);
        }
        return chunk.Bytes;
    }

    bool Enqueue(Message message, bool sceneNotice = false)
    {
        long bytes = message.Own is { } own ? own.Body.Length + 16L :
            message.Enter is { } enter ? ActorBytes(enter) :
            message.Move is { } move ? ActorBytes(move) :
            message.Refresh is { } refresh ? ActorBytes(refresh) :
            message.Leave is { } left ? 16L + (left.HideActor ? 7 : left.DestinationArea?.Length ?? 2) + (left.Effect is { } effect ? 16L + effect.Length : 0) +
                (left.Prepare is { } prepare ? 16L + prepare.Length : 0) : message.Actors == SceneActorClear.Hide ? 23 : 18;
        bool accepted;
        lock (queueGate)
            accepted = sceneNotice || message.Enter is not null || message.Leave is not null || message.Move is not null || message.Refresh is not null
                ? QueueScene(message with { Bytes = bytes }) : TryEnqueue(message with { Bytes = bytes }, bytes);
        // 标记取消并异步执行回调，不能从源账号/成员锁内重入另一账号。
        if (!accepted) RejectQueue(message);
        return accepted;
    }

    void RejectQueue(Message message)
    {
        if (DirectoryMetrics.Enabled) DirectoryMetrics.Add(connection.IsCancellationRequested ? "queue.stopping" : "queue.rejected");
        ReportFailure("queue", new IOException($"Game send queue rejected action={message.Own?.Action ?? (message.Batch is null ? "scene" : "batch")} pending={queue.Reader.Count} bytes={PendingBytes}"));
        Cancel();
    }

    bool TryEnqueue(Message message, long bytes)
    {
        if (closed || connection.IsCancellationRequested || bytes > MaxPendingBytes - pendingBytes)
            return false;
        if (message.Chunk is null)
        {
            tail = null;
            replaceable.Clear();
        }
        pendingBytes += bytes;
        if (DirectoryMetrics.Enabled) DirectoryMetrics.Add(queue.Reader.Count switch
        {
            0 => "queue.empty", < 64 => "queue.low", < 192 => "queue.medium", _ => "queue.high"
        });
        if (DirectoryMetrics.Enabled && (message.Own?.Done is not null || message.Batch?.Done is not null) &&
            DirectoryMetrics.Selection is { } sample && ReferenceEquals(sample.ConnectionKey, DiagnosticKey))
            message.Timing = new(sample, System.Diagnostics.Stopwatch.GetTimestamp());
        if (queue.Writer.TryWrite(message))
            return true;
        pendingBytes -= bytes;
        return false;
    }

    static long ActorBytes(RemoteTownActor actor) => (long)actor.Actor.Length + actor.State.Length + actor.Position.Length + 3 * 16 +
        (actor.Area.IsEmpty ? 0 : actor.Area.Length + 16L) +
        (actor.GuildAura.IsEmpty ? 0 : actor.GuildAura.Length + 16L) +
        actor.EchonSets.Sum(body => body.Length + 16L);

    internal bool WriterFailed => Volatile.Read(ref failureReported) != 0;

    void ReportFailure(string stage, Exception? error = null)
    {
        if (!connection.IsCancellationRequested && Interlocked.Exchange(ref failureReported, 1) == 0)
            failed?.Invoke(stage, error);
    }

    void Cancel() => _ = cancellation.Value;

    Task CancelConnection()
    {
        try
        {
            return connection.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            return Task.CompletedTask;
        }
    }

    async Task Write(byte kind, ushort opcode, ReadOnlyMemory<byte> body, string action, bool protectedFrame = false)
    {
        owner.Execute(() => true);
        ushort sentSequence = sequence;
        byte[] frame = protectedFrame ? GameFrame.BuildProtected(kind, opcode, body.Span) : GameFrame.Build(kind, opcode, sequence++, body.Span);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var writeSample = DirectoryMetrics.Begin("pump.write", false);
        await stream.WriteAsync(frame, timeout.Token);
        if (DirectoryMetrics.Enabled && action.StartsWith("party_directory_", StringComparison.Ordinal))
            DirectoryMetrics.Add("directory.frames");
        capture?.Invoke(frame);
        owner.Execute(() =>
        {
            if (kind == 0 && opcode == (ushort)NotiPacketType.DUNGEON_INFO)
                Volatile.Write(ref dungeonSceneWritten, 1);
            else if (kind == 0 && opcode == (ushort)NotiPacketType.AREA_USERS)
                Volatile.Write(ref dungeonSceneWritten, 0);
            return true;
        });
        sent(kind, opcode, protectedFrame ? sentSequence : (ushort)(sequence - 1), body, action);
    }

    bool Visible(RemoteTownActor actor, long expected) => owner.Execute(() => Epoch == expected && actor.Visible());
    async Task<bool> EnsureActor(RemoteTownActor actor, long expected)
    {
        if (!Visible(actor, expected))
            return false;
        if (known.TryGetValue(actor.Id, out var current))
        {
            if (current.Membership == actor.Membership)
                return true;
            await Write(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(actor.Id), "town_peer_leave");
            known.Remove(actor.Id);
        }

        if (!Visible(actor, expected))
            return false;
        await Write(0, (ushort)NotiPacketType.USERINFO, actor.Actor, "town_peer_actor");
        if (!actor.GuildAura.IsEmpty && Visible(actor, expected))
            await Write(0, (ushort)NotiPacketType.USERINFO, actor.GuildAura, "town_peer_guild_aura");
        await WriteEchonSets(actor, expected);
        known[actor.Id] = (actor.Membership, actor.Stamp);
        return true;
    }

    async Task WriteEchonSets(RemoteTownActor actor, long expected)
    {
        foreach (var body in actor.EchonSets)
            if (Visible(actor, expected))
                await Write(0, (ushort)NotiPacketType.CUSTOM_ABILITY_PART_SET_OPTION, body, "town_peer_echon_set");
    }

    async Task WriteScene(Message message)
    {
        if (message.Enter is { } enter)
        {
            if (await EnsureActor(enter, message.Epoch) && Visible(enter, message.Epoch))
            {
                await Write(0, (ushort)NotiPacketType.USER_STATE, enter.State, "town_peer_state");
                // 资料包只建立缓存；23的远端分支才为同区域角色创建地图实体。
                if (!enter.Area.IsEmpty && Visible(enter, message.Epoch))
                    await Write(0, (ushort)NotiPacketType.USER_AREA, enter.Area, "town_peer_area");
                if (Visible(enter, message.Epoch))
                    await Write(0, (ushort)NotiPacketType.USER_POSITION, enter.Position, "town_peer_position");
            }
        }
        else if (message.Refresh is { } refreshed)
        {
            bool alreadyKnown = known.TryGetValue(refreshed.Id, out var prior) && prior.Membership == refreshed.Membership;
            if (await EnsureActor(refreshed, message.Epoch) && alreadyKnown && Visible(refreshed, message.Epoch))
            {
                await Write(0, (ushort)NotiPacketType.USERINFO, refreshed.Actor, "town_peer_equipment");
                known[refreshed.Id] = (refreshed.Membership, refreshed.Stamp);
                if (!refreshed.GuildAura.IsEmpty && Visible(refreshed, message.Epoch))
                    await Write(0, (ushort)NotiPacketType.USERINFO, refreshed.GuildAura, "town_peer_guild_aura");
                await WriteEchonSets(refreshed, message.Epoch);
            }
        }
        else if (message.Move is { } latest)
        {
            if (await EnsureActor(latest, message.Epoch) && Visible(latest, message.Epoch))
                await Write(0, (ushort)NotiPacketType.USER_POSITION, latest.Position, "town_peer_position");
        }
        else if (message.Leave is { } left && Epoch == message.Epoch && known.TryGetValue(left.Id, out var departed) && departed.Membership == left.Membership)
        {
            // 出发事件与旧成员离场同队列：源已离场不抹掉已提交事件，未知Actor、旧目标视图或旧源owner仍跳过。
            if (left.Prepare is { } prepare && owner.Execute(() => Epoch == message.Epoch && left.Current?.Invoke() != false))
                await Write(0, (ushort)NotiPacketType.SHOW_EFFECT, prepare, "teleport_party_prepare_peer");
            if (left.Effect is { } effect && owner.Execute(() => Epoch == message.Epoch && left.Current?.Invoke() != false))
                await Write(0, (ushort)NotiPacketType.SHOW_EFFECT, effect, "teleport_aura_departure_peer");
            if (Epoch == message.Epoch)
            {
                if (left.HideActor)
                    await Write(0, (ushort)NotiPacketType.USER_STATE, TownPackets.HideTownEntity(left.Id), "town_peer_phase_leave");
                else if (left.DestinationArea is { } area)
                {
                    await Write(0, (ushort)NotiPacketType.USER_AREA, area, "town_peer_depart_area");
                    if (left.Handoff is { } handoff) handoff(departed.Stamp);
                    else TownActorPreserved?.Invoke(left.Id, departed.Stamp);
                }
                else
                {
                    await Write(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(left.Id), "town_peer_leave");
                    TownActorRemoved?.Invoke(left.Id);
                }
                known.Remove(left.Id);
            }
        }
        else if (message.Own is { } notice && owner.Execute(notice.CanSend!))
        {
            await Write(notice.Kind, notice.Opcode, notice.Body, notice.Action);
            notice.AfterWritten?.Invoke();
        }
    }

    async Task Run()
    {
        Message? active = null;
        long previousCompleted = 0;
        Exception? failure = null;
        try
        {
            await foreach (var message in queue.Reader.ReadAllAsync(connection.Token))
            {
                active = message;
                long dequeued = message.Timing is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
                long activeBytes = message.Bytes;
                bool batchWritten = false;
                if (message.Chunk is { } pending)
                    lock (queueGate) activeBytes = Detach(pending);
                try
                {
                    if (message.Own is { } own)
                    {
                        var body = owner.Execute(() => (own.CanSend?.Invoke() ?? true)
                            ? own.Prepare is { } prepare ? prepare() : own.Body : null);
                        if (body is not null)
                        {
                            if (body.Length > own.Body.Length || !own.AllowShorter && body.Length != own.Body.Length)
                                throw new InvalidDataException("发送时包体长度违反预留预算合同");
                            await Write(own.Kind, own.Opcode, body, own.Action, own.Protected);
                            if (own.Written is { } written) owner.Execute(() => { written(); return true; });
                            own.AfterWritten?.Invoke();
                            if (message.Timing is { } timing)
                                timing.Selection.Confirm(timing.Enqueued, previousCompleted, dequeued,
                                    own is { Kind: 1, Opcode: 4, Action: "select_character" },
                                    own is { Kind: 1, Opcode: 1347, Action: "scene_event_ack" });
                        }
                    }
                    else if (message.Batch is { } batch)
                    {
                        bool current = owner.Execute(batch.Current);
                        connection.Token.ThrowIfCancellationRequested();
                        if (current)
                        {
                            bool CurrentFrame()
                            {
                                connection.Token.ThrowIfCancellationRequested();
                                if (owner.Execute(batch.Current)) return true;
                                // 最新名册可覆盖已写的旧端点，旧名册余帧直接跳过。
                                if (batch.RecoverExpiredScope) return false;
                                throw new InvalidOperationException("Game send batch scope expired");
                            }
                            batchWritten = true;
                            foreach (var frame in batch.Frames)
                            {
                                if (!CurrentFrame()) { batchWritten = false; break; }
                                await Write(frame.Kind, frame.Opcode, frame.Body, frame.Action, frame.Protected);
                                frame.AfterWritten?.Invoke();
                                if (!CurrentFrame()) { batchWritten = false; break; }
                            }
                            if (batchWritten && message.Timing is { } timing)
                                timing.Selection.Confirm(timing.Enqueued, previousCompleted, dequeued, false, false);
                        }
                    }
                    else if (message.IsClear)
                    {
                        // 普通切区由本人AREA_USERS重置地图；USER_LEAVE还会清掉客户端队伍槽，不能用于切区。
                        if (message.Actors != SceneActorClear.Preserve)
                            foreach (ushort id in known.Keys.ToArray())
                            {
                                if (message.Actors == SceneActorClear.Hide)
                                    await Write(0, (ushort)NotiPacketType.USER_STATE, TownPackets.HideTownEntity(id), "town_peer_phase_clear");
                                else
                                {
                                    await Write(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(id), "town_peer_clear");
                                    TownActorRemoved?.Invoke(id);
                                }
                            }
                        else if (message.Preserve is { } preserve)
                            foreach (var row in known) preserve(row.Key, row.Value.Stamp);
                        known.Clear();
                    }
                    else if (message.Chunk is { } chunk)
                    {
                        foreach (var item in chunk.Entries) await WriteScene(item);
                    }
                }
                finally
                {
                    lock (queueGate)
                        pendingBytes -= activeBytes;
                }

                message.Own?.Done?.TrySetResult();
                message.Batch?.Done?.TrySetResult(batchWritten);
                message.Barrier?.TrySetResult();
                active = null;
                if (DirectoryMetrics.Enabled) previousCompleted = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }
        catch (Exception ex)
        {
            // 泵的任何失败都结束该连接并释放等待者；不能留下无人消费的可靠发送任务。
            if (ex is not DfoServer.Game.Accounts.AccountOwners.Lease.StaleGenerationException stale || !stale.Matches(owner))
                ReportFailure("pump", ex);
            failure = ex is IOException or OperationCanceledException or InvalidOperationException ? ex : new IOException("Game sender failed", ex);
            Cancel();
        }
        finally
        {
            failure ??= new IOException("Game sender closed");
            active?.Own?.Done?.TrySetException(failure);
            active?.Batch?.Done?.TrySetException(failure);
            active?.Barrier?.TrySetException(failure);
            lock (queueGate)
            {
                closed = true;
                queue.Writer.TryComplete();
            }
            while (queue.Reader.TryRead(out var message))
            {
                message.Own?.Done?.TrySetException(failure);
                message.Batch?.Done?.TrySetException(failure);
                message.Barrier?.TrySetException(failure);
            }

            lock (queueGate)
            {
                tail = null;
                replaceable.Clear();
                pendingMoves = 0;
                pendingBytes = 0;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        Cancel();
        await pump;
        await cancellation.Value;
    }
}
