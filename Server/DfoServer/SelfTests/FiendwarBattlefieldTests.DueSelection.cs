using System.Collections.Immutable;
using DfoServer.Game.Raids;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    static void VerifyDueSelection(FiendwarFieldState initial, DateTimeOffset now)
    {
        var empty = initial with { Timers = initial.Timers.Clear(), PendingMoves = initial.PendingMoves.Clear(),
            PendingProduction = initial.PendingProduction.Clear() };
        var mixed = empty with
        {
            Timers = empty.Timers.Add(new("a", 1), new(now, now)).Add(new("A", 2), new(now, now))
                .Add(new("A", 1), new(now, now)).Add(new("", 0), new(now, now.AddSeconds(-1), TimeSpan.Zero)),
            PendingMoves = empty.PendingMoves.Add(1, new(1, [], now)),
            PendingProduction = empty.PendingProduction.Add(0, new(0, new(1, 1), now))
        };
        That(FiendwarBattlefield.TrySelectNextDue(mixed, now, out var next) && next == (now, 0, 1L, "A"),
            "同刻Timer优先于Move/Production，Key按Ordinal再按Id；冻结项不参与");
        mixed = mixed with { Timers = mixed.Timers.Remove(new("A", 1)) };
        That(FiendwarBattlefield.TrySelectNextDue(mixed, now, out next) && next == (now, 0, 2L, "A"), "同键Timer按区域Id排序");
        mixed = mixed with { Timers = mixed.Timers.Clear(), PendingMoves = mixed.PendingMoves.Add(2, new(2, [], now)) };
        That(FiendwarBattlefield.TrySelectNextDue(mixed, now, out next) && next == (now, 1, 1L, ""), "同刻Move优先于Production并按Serial排序");
        mixed = mixed with { PendingMoves = mixed.PendingMoves.Clear(),
            PendingProduction = mixed.PendingProduction.Add(-1, new(-1, new(2, 1), now)) };
        That(FiendwarBattlefield.TrySelectNextDue(mixed, now, out next) && next == (now, 2, -1L, ""), "同刻Production按Lane排序");
        mixed = mixed with { Timers = mixed.Timers.Add(new("z", 9), new(now, now.AddSeconds(-1))) };
        That(FiendwarBattlefield.TrySelectNextDue(mixed, now, out next) && next.At == now.AddSeconds(-1), "At早于类型和键的优先级");
        That(!FiendwarBattlefield.TrySelectNextDue(empty, now, out _) &&
            !FiendwarBattlefield.TrySelectNextDue(empty with { Timers = empty.Timers.Add(new("future", 1), new(now, now.AddTicks(1))) }, now, out _),
            "空集合和未来事件不被提前消费");

        var random = new Random(9527);
        for (int sample = 0; sample < 64; sample++)
        {
            var state = empty;
            for (int i = 0; i < 12; i++)
            {
                var at = now.AddSeconds(random.Next(-2, 3));
                state = state with
                {
                    Timers = state.Timers.Add(new(new[] { "a", "A", "ä", "" }[random.Next(4)], i),
                        new(now, at, random.Next(4) == 0 ? TimeSpan.Zero : null)),
                    PendingMoves = state.PendingMoves.Add(i, new(i, [], now.AddSeconds(random.Next(-2, 3)))),
                    PendingProduction = state.PendingProduction.Add(i, new(i, new(i, 1), now.AddSeconds(random.Next(-2, 3))))
                };
            }
            // 以本次替换前的排序表达式作差分基准，独立核四级顺序和筛选结果。
            var expected = state.Timers.Where(row => row.Value.FrozenRemaining is null)
                .Select(row => (At: row.Value.End, Type: 0, Id: (long)row.Key.Area, Key: row.Key.Kind))
                .Concat(state.PendingMoves.Values.Select(row => (At: row.Due, Type: 1, Id: row.Serial, Key: "")))
                .Concat(state.PendingProduction.Values.Select(row => (At: row.Due, Type: 2, Id: (long)row.Lane, Key: "")))
                .Where(row => row.At <= now).OrderBy(row => row.At).ThenBy(row => row.Type)
                .ThenBy(row => row.Key, StringComparer.Ordinal).ThenBy(row => row.Id).Take(1).ToArray();
            bool found = FiendwarBattlefield.TrySelectNextDue(state, now, out next);
            That(found == (expected.Length != 0) && (!found || next == expected[0]), "混合时间轴与原LINQ排序差分一致");
        }
        for (int i = 0; i < 100; i++) _ = FiendwarBattlefield.TrySelectNextDue(mixed, now, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) _ = FiendwarBattlefield.TrySelectNextDue(mixed, now, out _);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        That(allocated == 0, "预热后的到期候选扫描不分配托管临时集合");
        Console.WriteLine($"Fiendwar due selection: iterations=1000 allocated_bytes={allocated}");
    }
}
