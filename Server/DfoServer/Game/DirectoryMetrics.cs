using System.Collections.Concurrent;
using System.Diagnostics;

namespace DfoServer.Game;

// 单进程诊断；键仅取自固定业务枚举，绝不记录 SQL、角色或账号。
internal static partial class DirectoryMetrics
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("DFO_DIRECTORY_DIAGNOSTICS") == "1";
    static readonly AsyncLocal<string?> origin = new();
    static readonly ConcurrentDictionary<string, Counter> counters = new();
    sealed class Counter
    {
        internal long Count, Ticks;
        internal readonly long[] Histogram = new long[20];
    }

    static DirectoryMetrics()
    {
        if (!Enabled) return;
        ActivitySource.AddActivityListener(new ActivityListener
        {
            ShouldListenTo = source => source.Name == "MySqlConnector",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName != "Execute") return;
                Record(Source + ".sql", activity.Duration.Ticks);
                selection.Value?.Sql(activity.Duration.Ticks);
            }
        });
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(Snapshot()));
    }

    // 事件采样，不建轮询定时器。直方图按待办数量分桶，峰值为采样峰值。
    internal static void SamplePool()
    {
        if (!Enabled) return;
        long pending = ThreadPool.PendingWorkItemCount;
        var counter = Get("pool.pending");
        Interlocked.Increment(ref counter.Count);
        int bucket = pending == 0 ? 0 : Math.Min(19, 1 + System.Numerics.BitOperations.Log2((ulong)pending));
        Interlocked.Increment(ref counter.Histogram[bucket]);
        var peak = Get("pool.pendingPeak");
        long seen = Volatile.Read(ref peak.Count);
        while (seen < pending)
        {
            long actual = Interlocked.CompareExchange(ref peak.Count, pending, seen);
            if (actual == seen) break;
            seen = actual;
        }
    }

    internal static long StartScheduling()
    {
        if (!Enabled) return 0;
        SamplePool();
        return Stopwatch.GetTimestamp();
    }

    internal static void Scheduled(string key, long start)
    {
        if (!Enabled) return;
        Record(key, Stopwatch.GetElapsedTime(start).Ticks);
        SamplePool();
    }

    internal static string Source => origin.Value ?? "other";
    static Counter Get(string key) => counters.GetOrAdd(key, static _ => new());
    internal static void Add(string key, int delta = 1)
    {
        if (Enabled) Interlocked.Add(ref Get(key).Count, delta);
    }
    static void Record(string key, long ticks)
    {
        var counter = Get(key);
        long count = Interlocked.Increment(ref counter.Count);
        Interlocked.Add(ref counter.Ticks, ticks);
        if ((count & 31) == 1)
            Interlocked.Increment(ref counter.Histogram[Math.Min(19, System.Numerics.BitOperations.Log2((ulong)Math.Max(1, ticks / 10)))]);
    }
    internal static long Count(string name) => counters.TryGetValue(name, out var value) ? Interlocked.Read(ref value.Count) : 0;
    internal static object Snapshot() => counters.ToDictionary(x => x.Key,
        x => new { x.Value.Count, Milliseconds = x.Value.Ticks / 10000d, x.Value.Histogram });

    internal static Scope Begin(string key, bool source = true) => Enabled ? new(key, source) : default;
    internal readonly struct Scope : IDisposable
    {
        readonly string? key, previous;
        readonly bool change;
        readonly long start;
        internal Scope(string key, bool source)
        {
            this.key = key;
            change = source;
            if (source) { previous = origin.Value; origin.Value = key; }
            start = Stopwatch.GetTimestamp();
        }
        public void Dispose()
        {
            if (key is null) return;
            if (change) origin.Value = previous;
            Record(key, Stopwatch.GetElapsedTime(start).Ticks);
        }
    }
}
