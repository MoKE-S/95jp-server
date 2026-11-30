using DfoServer.Infrastructure;

namespace DfoServer.Network;

// 仅在诊断开启时构造。积压按已预留但尚未出队的字节计，出队后不含正在写的帧。
internal sealed class NativePumpDiagnostics(int connection, ServerLog log, TimeProvider clock)
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    long windowStart = clock.GetTimestamp();
    long queuedBytes;
    long peakBytes;
    int dequeued, written, stale, timedOut;
    double queueTotal, queueMax, writeTotal, writeMax;

    public long OnPosting(int bytes)
    {
        long timestamp = clock.GetTimestamp();
        Interlocked.Add(ref queuedBytes, bytes);
        return timestamp;
    }

    public void OnRejected(int bytes) => Interlocked.Add(ref queuedBytes, -bytes);

    public void OnDequeued(int bytes, long enqueuedAt)
    {
        long before = Interlocked.Add(ref queuedBytes, -bytes) + bytes;
        peakBytes = Math.Max(peakBytes, before);
        long now = clock.GetTimestamp();
        double wait = clock.GetElapsedTime(enqueuedAt, now).TotalMilliseconds;
        dequeued++;
        queueTotal += wait;
        queueMax = Math.Max(queueMax, wait);
    }

    public long WriteStartedAt() => clock.GetTimestamp();

    public void OnStale()
    {
        stale++;
        PublishIfDue();
    }

    public void OnWrite(long startedAt, bool timeout = false)
    {
        double elapsed = clock.GetElapsedTime(startedAt).TotalMilliseconds;
        if (timeout) timedOut++;
        else written++;
        writeTotal += elapsed;
        writeMax = Math.Max(writeMax, elapsed);
        PublishIfDue();
    }

    void PublishIfDue()
    {
        long now = clock.GetTimestamp();
        var elapsed = clock.GetElapsedTime(windowStart, now);
        if (elapsed < Interval) return;
        int writes = written + timedOut;
        log.Write("native_send_pump", new
        {
            Connection = connection,
            WindowMs = elapsed.TotalMilliseconds,
            Dequeued = dequeued,
            Written = written,
            Stale = stale,
            TimedOut = timedOut,
            QueuedBytes = Interlocked.Read(ref queuedBytes),
            PeakDequeuedBacklogBytes = peakBytes,
            QueueMeanMs = dequeued == 0 ? 0 : queueTotal / dequeued,
            QueueMaxMs = queueMax,
            WriteMeanMs = writes == 0 ? 0 : writeTotal / writes,
            WriteMaxMs = writeMax
        });
        windowStart = now;
        peakBytes = 0;
        dequeued = written = stale = timedOut = 0;
        queueTotal = queueMax = writeTotal = writeMax = 0;
    }
}
