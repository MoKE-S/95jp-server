using System.Threading.Channels;
using DfoServer.Infrastructure;

namespace DfoServer.Network;

// 独立Native连接的唯一写入者；不占用队伍/账号门禁等待慢接收者，正文不进入普通抓包。
internal sealed class NativeConnectionSender : IAsyncDisposable
{
    sealed record Message(byte[] Frame, Func<bool> Current);
    internal const int Capacity = 1024;
    internal const int WriteTimeoutMilliseconds = 15000;
    readonly Channel<Message> messages = Channel.CreateBounded<Message>(new BoundedChannelOptions(Capacity)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });
    readonly ConnectionContext connection;
    readonly Action disconnect;
    readonly CancellationTokenSource stop;
    readonly Task pending;
    readonly ServerLog? log;
    int overflowLogged;
    int completed;

    public NativeConnectionSender(ConnectionContext connection, CancellationToken mainStop, Action disconnect, ServerLog? log = null)
    {
        this.connection = connection;
        this.disconnect = disconnect;
        this.log = log;
        stop = CancellationTokenSource.CreateLinkedTokenSource(connection.Stop, mainStop);
        pending = RunAsync();
    }

    public bool Post(byte[] frame, Func<bool> current)
    {
        if (frame.Length > Parsers.NativeGameplayRecords.MaximumLength + 13 || stop.IsCancellationRequested) return false;
        if (messages.Writer.TryWrite(new(frame, current))) return true;
        // 完成/取消与满队列分开：只有仍存活的有界通道拒绝写入才是积压溢出。
        if (stop.IsCancellationRequested || Volatile.Read(ref completed) != 0) return false;
        if (Interlocked.Exchange(ref overflowLogged, 1) == 0)
            log?.Write("native_send_overflow", new { Connection = connection.Id, Capacity, FrameLength = frame.Length });
        disconnect();
        return false;
    }

    async Task RunAsync()
    {
        try
        {
            await foreach (var message in messages.Reader.ReadAllAsync(stop.Token))
            {
                if (!message.Current()) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(WriteTimeoutMilliseconds);
                try { await connection.Stream.WriteAsync(message.Frame, timeout.Token); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested && timeout.IsCancellationRequested)
                {
                    log?.Write("native_send_timeout", new { Connection = connection.Id, TimeoutMs = WriteTimeoutMilliseconds });
                    disconnect();
                    return;
                }
                connection.CaptureNative(message.Frame.Length, message.Frame.Length - 13, true);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            disconnect();
        }
        finally { Volatile.Write(ref completed, 1); messages.Writer.TryComplete(); }
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref completed, 1);
        messages.Writer.TryComplete();
        await stop.CancelAsync();
        await pending;
        stop.Dispose();
    }
}
