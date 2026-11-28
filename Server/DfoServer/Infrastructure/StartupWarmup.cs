using System.Diagnostics;
using DfoServer.GameWorld;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Events;
using DfoServer.GameWorld.Items;

namespace DfoServer.Infrastructure;

internal sealed record StartupWarmupItemResult(string Name, double ElapsedMs, bool Success, string? ErrorType);
internal sealed record StartupWarmupResult(double TotalMs, int SuccessCount, int FailureCount, bool Canceled,
    IReadOnlyList<StartupWarmupItemResult> Items);

internal static class StartupWarmup
{
    internal static IEnumerable<CatalogWarmupStep> CreateSteps(ItemResources items, DungeonCatalog dungeons,
        DungeonRoomCatalog? rooms, EventResourceCatalog events, NpcFavorCatalog? npcFavor = null) =>
        items.Items.WarmupItems()
            .Concat(items.RecoveryConsumables.WarmupItems())
            .Concat(dungeons.WarmupItems())
            .Concat(rooms?.WarmupItems() ?? [])
            .Concat(items.Creatures.WarmupItems())
            .Concat(events.WarmupItems())
            .Concat(items.Boosters.WarmupItems())
            .Concat(items.CharacterInvestmentMetadata.WarmupItems())
            .Concat(items.AvatarPackages.WarmupItems())
            .Concat(items.AvatarCompounds.WarmupItems())
            .Concat(items.CreatureGroups.WarmupItems())
            .Concat(items.WarmupItems())
            .Concat(npcFavor?.WarmupItems() ?? []);

    internal static Task<StartupWarmupResult> RunAsync(ServerLog log, IEnumerable<CatalogWarmupStep> steps, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var timer = Stopwatch.StartNew();
            var results = new List<StartupWarmupItemResult>();
            int succeeded = 0, failed = 0;
            bool canceled = false;
            log.Write("startup_warmup_started", new { });
            try
            {
                foreach (var step in steps)
                {
                    ct.ThrowIfCancellationRequested();
                    long started = Stopwatch.GetTimestamp();
                    try
                    {
                        step.Load(ct);
                        succeeded++;
                        var result = new StartupWarmupItemResult(step.Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds, true, null);
                        results.Add(result);
                        log.Write("startup_warmup_item_completed", result);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        failed++;
                        var result = new StartupWarmupItemResult(step.Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds, false, error.GetType().Name);
                        results.Add(result);
                        log.Write("startup_warmup_item_failed", result);
                    }
                    await Task.Yield();
                }
                ct.ThrowIfCancellationRequested();
                return new StartupWarmupResult(timer.Elapsed.TotalMilliseconds, succeeded, failed, false, results.ToArray());
            }
            catch (OperationCanceledException) { canceled = true; throw; }
            finally
            {
                log.Write("startup_warmup_completed", new StartupWarmupResult(timer.Elapsed.TotalMilliseconds,
                    succeeded, failed, canceled, results.ToArray()));
            }
        }, ct);
}
