using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DfoServer.GameWorld;
using DfoServer.GameWorld.Channels;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Events;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Network;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class StartupWarmupTests
{
    internal static async Task RunCoreAsync()
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "s5a9-warmup-" + Guid.NewGuid().ToString("N"));
        try
        {
            await CheckRunnerAsync(root);
            foreach (string mode in new[] { "default", "slow", "complete", "fault", "sync-fault", "shutdown", "timer-fault" })
                await CheckHostAsync(Path.Combine(root, mode), mode);
        }
        finally { TestFiles.DeleteDirectory(root, recursive: true); }
        Console.WriteLine($"PASS {Count - before} StartupWarmup生命周期、单步隔离与顺序取消断言");
    }

    static async Task CheckRunnerAsync(string root)
    {
        using var output = new StringWriter();
        using var log = new ServerLog(root, output);
        var order = new List<int>();
        var failure = new Lazy<int>(() =>
        {
            order.Add(1);
            That(CatalogWarmupScope.IsActive, "聚合工厂处于顺序预热上下文");
            throw new IOException("fixture lazy");
        });
        var success = new Lazy<int>(() => { order.Add(2); return 7; });
        var result = await StartupWarmup.RunAsync(log,
            [CatalogWarmupStep.From("bad", failure), CatalogWarmupStep.From("good", success)], CancellationToken.None);
        That(result is { SuccessCount: 1, FailureCount: 1, Canceled: false } && order.SequenceEqual(new[] { 1, 2 }) && success.Value == 7,
            "一项抛错被隔离，后续项按顺序成功发布");
        That(!CatalogWarmupScope.IsActive, "成功和异常均不泄漏顺序预热上下文到业务调用方");
        That(output.ToString().Contains("Startup cache warmup started.") && output.ToString().Contains("Startup cache warmup completed. TotalMs="),
            "预热开始和汇总可通过英文纯文本控制台直接观测");
        log.Flush();
        var events = ReadEvents(root);
        That(events.Count(e => e.Kind == "startup_warmup_item_failed") == 1 &&
            events.Last(e => e.Kind == "startup_warmup_completed").Detail.GetProperty("Items").GetArrayLength() == 2,
            "结构化日志保留单项失败、总耗时及逐项耗时明细");

        using var stop = new CancellationTokenSource();
        var entered = Signal();
        bool next = false;
        var running = StartupWarmup.RunAsync(log,
            [new("cancel", ct => { entered.TrySetResult(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); }),
             new("never", _ => next = true)], stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var watch = Stopwatch.StartNew();
        stop.Cancel();
        try { await running.WaitAsync(TimeSpan.FromSeconds(3)); That(false, "取消应向上传播"); }
        catch (OperationCanceledException) { That(!next && watch.Elapsed < TimeSpan.FromSeconds(3), "取消及时停止当前可取消项，不再启动下一项"); }
        log.Flush();
        That(ReadEvents(root).Last(e => e.Kind == "startup_warmup_completed").Detail.GetProperty("Canceled").GetBoolean(),
            "取消也记录完整收尾状态");

        using var syncStop = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var initializing = Signal();
        var lazy = new Lazy<int>(() => { initializing.TrySetResult(); release.Wait(); return 42; });
        bool afterSync = false;
        var sync = StartupWarmup.RunAsync(log, [CatalogWarmupStep.From("sync-lazy", lazy), new("after-sync", _ => afterSync = true)], syncStop.Token);
        try
        {
            await initializing.Task.WaitAsync(TimeSpan.FromSeconds(3));
            syncStop.Cancel();
            That(!sync.IsCompleted, "同步Lazy初始化不能强行中断或丢给后台继续使用已释放PVF");
        }
        finally { release.Set(); }
        try { await sync.WaitAsync(TimeSpan.FromSeconds(3)); That(false, "步骤边界应传播取消"); }
        catch (OperationCanceledException) { That(lazy.IsValueCreated && lazy.Value == 42 && !afterSync, "当前同步项完整发布，下一步取消且不毒化Lazy"); }
    }

    static async Task CheckHostAsync(string root, string mode)
    {
        var options = new ServerOptions { ChannelPort = 0, GamePort = 0, RechargeWebPort = 0, LogDirectory = root };
        var catalog = ChannelCatalog.Parse("[server]\n2\n10 `<warmup>` 22 `[normal]` 0 0 0 0 0 0 0 0 0 0 0 `name`\n[/server]");
        var channels = new GameChannelListeners(options, catalog);
        using var log = new ServerLog(root);
        using var stop = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = Signal();
        var canceled = Signal();
        var allowExit = Signal();
        bool readyBeforeWarmup = false, exited = false, defaultCalled = false;
        Task? work = null;
        var memory = new MemoryProbe(() => exited || mode is not ("shutdown" or "timer-fault"));
        var host = new ServerHost(options, new Ping(), new Ping(), null, static () => [], () => { }, log, channels,
            runtimeMemory: memory, gameplayTimers: mode == "timer-fault" ? new FailedTimer() : null)
        { Warmup = _ => { defaultCalled = true; return Task.CompletedTask; } };
        Task Run(CancellationToken ct)
        {
            readyBeforeWarmup = File.Exists(Path.Combine(root, "ready.json"));
            log.Flush();
            readyBeforeWarmup &= ReadEvents(root).Any(e => e.Kind == "server_ready");
            started.TrySetResult();
            if (mode == "sync-fault") throw new IOException("fixture sync warmup");
            if (mode == "fault") return work = Task.FromException(new IOException("fixture warmup"));
            if (mode is "shutdown" or "timer-fault") return work = DrainAsync(ct);
            return work = StartupWarmup.RunAsync(log,
                mode == "slow" ? [new("slow", token => release.Wait(token))] : [], ct);
        }
        async Task DrainAsync(CancellationToken ct)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { canceled.TrySetResult(); await allowExit.Task; exited = true; }
        }
        var running = mode == "default" ? host.RunAsync(stop.Token) : host.RunAsync(stop.Token, Run);
        try
        {
            if (mode != "default")
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                That(readyBeforeWarmup, "ready.json和server_ready先于预热启动：" + mode);
            }
            else That(!defaultCalled, "RunAsync默认null不启用Runtime预热，轻量测试不被拖慢");
            await PingAsync();
            That(!running.IsCompleted && (mode != "slow" || !work!.IsCompleted), "慢预热不影响已就绪监听服务");
            if (mode == "slow") { release.Set(); await work!.WaitAsync(TimeSpan.FromSeconds(3)); }
            if (mode is "slow" or "complete" or "fault" or "sync-fault")
            {
                That(await Task.WhenAny(running, Task.Delay(80)) != running, "预热完成/失败不触发Host的WhenAny退出");
                await PingAsync();
            }
            stop.Cancel();
            if (mode is "shutdown" or "timer-fault")
            {
                await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
                That(!running.IsCompleted && !memory.Disposed, "取消后仍等待预热收尾，不提前释放运行资源");
                allowExit.TrySetResult();
            }
            try { await running.WaitAsync(TimeSpan.FromSeconds(3)); That(mode != "timer-fault", "原后台错误不能被预热吞掉"); }
            catch (IOException) when (mode == "timer-fault") { That(true, "原玩法时钟错误传播且先等待预热退出"); }
            That(memory.Disposed && memory.Safe, "预热彻底退出后才释放Host资源");
            if (mode is "fault" or "sync-fault")
            {
                log.Flush();
                That(ReadEvents(root).Any(e => e.Kind == "startup_warmup_failed"), "Host记录非取消预热异常并继续服务");
            }
        }
        finally
        {
            release.Set(); allowExit.TrySetResult(); stop.Cancel();
            try { await running.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (IOException) when (mode == "timer-fault") { }
        }

        async Task PingAsync()
        {
            using var peer = new TcpClient();
            await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)channels.Bound.Single().Listener.LocalEndpoint).Port);
            var body = new byte[1];
            That(await peer.GetStream().ReadAsync(body).AsTask().WaitAsync(TimeSpan.FromSeconds(3)) == 1 && body[0] == 90,
                "使用真实游戏监听探测预热期间/完成后的可用性");
        }
    }

    internal static async Task RunResourcesAsync(string pvfPath, string root)
    {
        int before = Count;
        using var archive = PvfArchive.Open(pvfPath);
        var items = new ItemResources(archive);
        var dungeons = DungeonCatalog.Load(archive);
        var rooms = DungeonRoomCatalog.Load(archive);
        var events = new EventResourceCatalog(archive);
        var npcFavor = new NpcFavorCatalog(archive);
        var steps = StartupWarmup.CreateSteps(items, dungeons, rooms, events, npcFavor).ToArray();
        using var log = new ServerLog(Path.Combine(root, "startup-warmup-resources"));
        var first = await StartupWarmup.RunAsync(log, steps, CancellationToken.None);
        var second = new List<object>();
        foreach (var step in steps)
        {
            long started = Stopwatch.GetTimestamp();
            step.Load(CancellationToken.None);
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            second.Add(new { step.Name, ElapsedMs = ms });
            That(ms < 1, "预热后二次聚合读取小于1ms：" + step.Name);
        }
        var report = new { Cold = first, Hot = second, RuneCount = items.Items.RuneCandidates(0).Count, TalismanCount = items.Items.TalismanCandidates(2).Count };
        string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        string? receipts = Environment.GetEnvironmentVariable("DFO_TEST_RECEIPTS_DIR");
        if (!string.IsNullOrEmpty(receipts))
        {
            Directory.CreateDirectory(receipts);
            File.WriteAllText(Path.Combine(receipts, "startup-warmup-resources.metrics.json"), json);
        }
        Console.WriteLine("STARTUP_WARMUP_METRICS " + JsonSerializer.Serialize(report));
        That(first.FailureCount == 0 && first.SuccessCount == steps.Length, "真实PVF完整聚合预热无失败");
        // 用独立未预热实例的原业务并行路径作差分，验证顺序预热没有增删/重排候选池。
        var ordinary = new ItemResources(archive).Items;
        for (int grade = 0; grade <= byte.MaxValue; grade++)
            That(items.Items.RuneCandidates((byte)grade).SequenceEqual(ordinary.RuneCandidates((byte)grade)),
                "符文聚合顺序预热与业务并行构建候选完全相同：" + grade);
        for (int rarity = -1; rarity <= 10; rarity++)
            That(items.Items.TalismanCandidates(rarity).SequenceEqual(ordinary.TalismanCandidates(rarity)),
                "护石聚合顺序预热与业务并行构建候选完全相同：" + rarity);
        Console.WriteLine($"PASS {Count - before} StartupWarmup真实PVF冷/热读取断言");
    }

    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    static (string Kind, JsonElement Detail)[] ReadEvents(string root)
    {
        // Windows读活动日志须允许原写入器继续持有句柄；不修改生产日志的共享合同。
        using var stream = new FileStream(Path.Combine(root, "server.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            using var doc = JsonDocument.Parse(line);
            return (doc.RootElement.GetProperty("Kind").GetString()!, doc.RootElement.GetProperty("Detail").Clone());
        }).ToArray();
    }
    sealed class Ping : IConnectionProtocol
    {
        public async Task RunAsync(ConnectionContext connection)
        {
            await connection.Stream.WriteAsync(new byte[] { 90 }, connection.Stop);
            await Task.Delay(Timeout.InfiniteTimeSpan, connection.Stop);
        }
    }
    sealed class MemoryProbe(Func<bool> safe) : IDisposable
    {
        internal bool Disposed, Safe;
        public void Dispose() { Safe = safe(); Disposed = true; }
    }
    sealed class FailedTimer : IAsyncDisposable
    {
        int disposed;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0
            ? ValueTask.FromException(new IOException("fixture timer stop")) : ValueTask.CompletedTask;
    }
}
