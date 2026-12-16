using System.Diagnostics;

namespace DfoServer.Game;

internal static partial class DirectoryMetrics
{
    // 仅诊断打开时建立；只配对同一连接的热选角和紧随其后的屏障，不保存角色或包体。
    static readonly AsyncLocal<HotSelection?> selection = new();
    internal static HotSelection? Selection => Enabled ? selection.Value : null;
    internal readonly struct SelectionScope : IDisposable
    {
        internal SelectionScope(HotSelection? value) => selection.Value = value;
        public void Dispose() { if (Enabled) selection.Value = null; }
    }

    internal sealed class HotSelection(object connectionKey)
    {
        readonly long start = Stopwatch.GetTimestamp();
        long ack, executions, sqlTicks, afterAckSql, queueTicks, occupiedTicks, writeTicks, rentTicks, afterAckRent;
        // 连接重置时 Open 内部也会 Execute SET，计算总耗时时剔除重复区间。
        internal readonly struct Rent(HotSelection? sample) : IDisposable
        {
            readonly long began = Stopwatch.GetTimestamp();
            readonly long before = sample is null ? 0 : Interlocked.Read(ref sample.sqlTicks);
            public void Dispose()
            {
                if (sample is null) return;
                long extra = Math.Max(0, Stopwatch.GetElapsedTime(began).Ticks - (Interlocked.Read(ref sample.sqlTicks) - before));
                Interlocked.Add(ref sample.rentTicks, extra);
                if (sample.Acknowledged) Interlocked.Add(ref sample.afterAckRent, extra);
            }
        }
        int inventory;
        internal object ConnectionKey => connectionKey;
        internal (long Total, long Occupied, long Wakeup) QueueTimes => (queueTicks, occupiedTicks, queueTicks - occupiedTicks);
        internal bool Acknowledged => Volatile.Read(ref ack) != 0;
        internal void Sql(long ticks)
        {
            Interlocked.Increment(ref executions);
            Interlocked.Add(ref sqlTicks, ticks);
            if (Acknowledged) Interlocked.Add(ref afterAckSql, ticks);
        }

        internal readonly record struct Read(long Start, long Sql);
        internal Read BeforeRead() => new(Stopwatch.GetTimestamp(), Interlocked.Read(ref executions));
        internal void Unchanged(Read read, bool cycle)
        {
            string key = cycle ? "hot.cycle" : Interlocked.Increment(ref inventory) switch
            {
                1 => "hot.inventory1", 2 => "hot.inventory2", _ => "hot.inventoryOther"
            };
            Record(key, Stopwatch.GetElapsedTime(read.Start).Ticks);
            Add(key + ".sql", (int)(Interlocked.Read(ref executions) - read.Sql));
        }

        // FIFO 单读者：前项完成前不能消费当前项。其余为可消费到取出，包括续体调度和读队列开销。
        internal static (long Total, long Occupied) Split(long queued, long previousCompleted, long dequeued) =>
            (Stopwatch.GetElapsedTime(queued, dequeued).Ticks,
             Stopwatch.GetElapsedTime(queued, Math.Clamp(previousCompleted, queued, dequeued)).Ticks);

        // 由该连接唯一写泵在成功后调用；不让发布到别的连接的消息参与归因。
        internal void Confirm(long queued, long previousCompleted, long dequeued, bool selected, bool barrier)
        {
            long now = Stopwatch.GetTimestamp();
            if (selected)
            {
                Volatile.Write(ref ack, now);
                Record("hot.beforeAck", Stopwatch.GetElapsedTime(start, now).Ticks);
                return;
            }
            if (ack == 0) return;
            var (total, occupied) = Split(queued, previousCompleted, dequeued);
            queueTicks += total;
            occupiedTicks += occupied;
            SamplePool();
            writeTicks += Stopwatch.GetElapsedTime(dequeued, now).Ticks;
            if (!barrier) return;
            Record("hot.ackToBarrier", Stopwatch.GetElapsedTime(ack, now).Ticks);
            Record("hot.dbTotal", Interlocked.Read(ref sqlTicks) + Interlocked.Read(ref rentTicks));
            Record("hot.dbAfterAck", Interlocked.Read(ref afterAckSql) + Interlocked.Read(ref afterAckRent));
            Record("hot.sqlTotal", Interlocked.Read(ref sqlTicks));
            Record("hot.sqlAfterAck", Interlocked.Read(ref afterAckSql));
            Record("hot.queue", queueTicks);
            Record("hot.queue.occupied", occupiedTicks);
            Record("hot.queue.wakeup", queueTicks - occupiedTicks);
            Record("hot.confirm", writeTicks);
        }
    }
}
