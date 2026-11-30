using System.Net;
using System.Text.Json;
using DfoServer.Infrastructure;
using DfoServer.Network;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class NativePumpDiagnosticsTests
{
    public static async Task RunAsync()
    {
        That(!ServerOptions.Load().EnableNativePumpDiagnostics && ServerOptions.Load().PartyLoadingTimeoutMilliseconds == 90_000,
            "写泵诊断默认关闭，组队加载默认90秒");
        var options = ServerOptions.Load(Application.ServerCommand.Parse(
            ["--native-pump-diagnostics", "On", "--party-loading-timeout-ms", "300"]).Options);
        That(options.EnableNativePumpDiagnostics && options.PartyLoadingTimeoutMilliseconds == 300, "入口接受开启诊断和毫秒级加载预算");
        Reject<InvalidDataException>(() => ServerOptions.Load(new Dictionary<string, string> { ["--party-loading-timeout-ms"] = "0" }),
            "不接受无加载等待预算");
        string root = Path.Combine(Path.GetTempPath(), "dfo-native-pump-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (bool enabled in new[] { false, true })
            {
                var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow);
                string directory = Path.Combine(root, enabled ? "on" : "off");
                using var log = new ServerLog(directory);
                using var stop = new CancellationTokenSource();
                using var stream = new PausedStream();
                await using (var sender = new NativeConnectionSender(new(27, IPAddress.Loopback, stream, stop),
                    stop.Token, () => stop.Cancel(), log, enabled, clock))
                {
                    byte[] frame = NativeFrame.Build(7, 8, [9]);
                    That(sender.Post(frame, () => true), "第一帧进入写泵");
                    await stream.Writing.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    That(sender.Post(frame, () => false), "过期测试帧先排队并由写泵重新核验");
                    That(sender.Post(frame, () => true), "第二个有效帧在同队列等待");
                    clock.Advance(TimeSpan.FromSeconds(10));
                    stream.Release.TrySetResult();
                    await stream.SecondWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
                log.Dispose();
                string file = Path.Combine(directory, "server.jsonl");
                var lines = File.Exists(file) ? File.ReadAllLines(file) : [];
                if (!enabled)
                    That(lines.Length == 0, "默认关闭时写泵不记录诊断");
                else
                {
                    using var row = JsonDocument.Parse(lines.Single());
                    var detail = row.RootElement.GetProperty("Detail");
                    That(row.RootElement.GetProperty("Kind").GetString() == "native_send_pump" &&
                        detail.GetProperty("Connection").GetInt32() == 27 && detail.GetProperty("QueuedBytes").GetInt64() == 28 &&
                        detail.GetProperty("WriteMaxMs").GetDouble() == 10_000 && detail.GetProperty("WindowMs").GetDouble() == 10_000,
                        "限频汇总命中真实写入耗时及两帧排队积压，同窗只写一条且不写包体");
                }
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
    }

    sealed class PausedStream : MemoryStream
    {
        int writes;
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++writes == 1)
            {
                Writing.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            else SecondWrite.TrySetResult();
        }
    }
}
