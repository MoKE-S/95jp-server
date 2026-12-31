using DfoServer.Game.Accounts;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

// 790 的名单为解析器产出的不可变数组，顺序也属于请求；null 表示整份，不能与空名单合并。
internal sealed record WeeklyReply(RaidWeeklyCycle? Cycle, byte Key, string Action, Func<bool> Guard,
    IReadOnlyList<string>? Names, long Epoch)
{
    internal bool SameRequest(WeeklyReply other) => Epoch == other.Epoch && Key == other.Key && Action == other.Action &&
        Cycle == other.Cycle && (Names is null ? other.Names is null : other.Names is not null && Names.SequenceEqual(other.Names));

    internal bool Current(GameConnectionContext c) => !c.Stop.IsCancellationRequested && c.Owner.IsCurrent &&
        Epoch == c.Session.SelectionEpoch && Guard();

    internal Task<bool> SendAsync(GameConnectionContext c, WeeklyRosterReceipt row, CancellationToken stop = default) =>
        c.Sender.SendConfirmedAsync(0,
        (ushort)NotiPacketType.WEEKLY_DUNGEON_INFO, AdventurePackets.WeeklyDungeonInfo(Key, row.Rows, Names),
        Action, () => !stop.IsCancellationRequested && Current(c) && c.Session.WeeklyCurrent(row));
}

// 仅三次连续版本失效才启动。每连接一个消费者，按轮共享读取；不持命令门禁，不在泵上读库。
internal sealed class WeeklyReplyQueue(ServerLog? log = null, TimeProvider? time = null) : IAsyncDisposable
{
    const int Capacity = 32;
    readonly List<WeeklyReply> waiting = [];
    CancellationTokenSource? cancellation;
    Task? worker;
    internal Task Completion { get { lock (waiting) return worker ?? Task.CompletedTask; } }

    internal void Enqueue(GameConnectionContext context, WeeklyReply request)
    {
        if (context.Stop.IsCancellationRequested) return;
        lock (waiting)
        {
            waiting.RemoveAll(r => r.Epoch != request.Epoch || r.SameRequest(request));
            if (waiting.Count == Capacity)
            {
                // 持续过载只淘汰最老的展示，不以某个请求的名单替答另一个请求。
                waiting.RemoveAt(0);
                log?.Write("adventure_weekly_reply_overflow", new { Connection = context.Id });
            }
            waiting.Add(request);
            cancellation ??= CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
            worker ??= RunAsync(context, cancellation.Token);
        }
    }

    async Task RunAsync(GameConnectionContext context, CancellationToken stop)
    {
        try
        {
            for (int delay = 200; ; delay = Math.Min(delay * 2, 1000))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delay), time ?? TimeProvider.System, stop);
                WeeklyReply[] batch;
                lock (waiting) batch = [.. waiting];
                foreach (var group in batch.GroupBy(r => r.Cycle))
                {
                    WeeklyRosterReceipt? receipt = null;
                    foreach (var request in group)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (request.Current(context))
                        {
                            receipt ??= context.Session.CaptureWeeklyRoster(group.Key);
                            if (!await request.SendAsync(context, receipt, stop).WaitAsync(stop) && request.Current(context) &&
                                !context.Session.WeeklyCurrent(receipt)) continue;
                        }
                        lock (waiting) waiting.RemoveAll(item => ReferenceEquals(item, request));
                    }
                }
                lock (waiting)
                {
                    if (waiting.Count != 0) continue;
                    worker = null;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (AccountOwners.Lease.StaleGenerationException error) when (error.Matches(context.Owner)) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log?.Write("adventure_weekly_reply_failed", new { Connection = context.Id, Error = error.GetType().Name });
        }
        lock (waiting) { waiting.Clear(); worker = null; }
    }

    public async ValueTask DisposeAsync()
    {
        if (cancellation is null) return;
        cancellation.Cancel();
        await Completion;
        cancellation.Dispose();
    }
}
