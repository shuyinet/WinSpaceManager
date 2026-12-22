using System.Diagnostics;
using System.Text.Json;
using SysMgr.Core.Safety;
using SysMgr.Modules.Cleanup;

internal static class CleanupVerificationProbe
{
    public static void Run()
    {
        JunkItem[] Create(int count) => Enumerable.Range(0, count).Select(i => new JunkItem(Guid.NewGuid(),
            JunkKind.AppLogs, null, @"C:\synthetic-logs\item-" + i + ".log",
            new(SafetyLevel.High, "synthetic", []), 1, false, "synthetic")).ToArray();
        long Measure(JunkItem[] items, bool indexed)
        {
            var scope = indexed ? CleanupBatchScope.PrepareVerification(items) : null;
            long exclusions = 0;
            foreach (var item in items)
                exclusions += (scope is null ? CleanupBatchScope.ForVerification(item, items) : scope.ForItem(item)).ScanExcludedPaths!.Count;
            return exclusions;
        }
        Measure(Create(100), false);
        Measure(Create(100), true);
        var runs = new List<object>();
        foreach (var count in new[] { 1000, 5000 })
        {
            var items = Create(count);
            for (var round = 0; round < 3; round++)
            foreach (var implementation in round % 2 == 0 ? new[] { "per-item", "prepared" } : new[] { "prepared", "per-item" })
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                var result = Measure(items, implementation == "prepared");
                timer.Stop();
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (result != 0) throw new InvalidOperationException("Independent targets gained exclusions");
                runs.Add(new { count, round, implementation, elapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
                    allocatedBytes = allocated, exclusionCount = result });
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
            note = "Synthetic independent paths; compares one full pass of scope generation, including index preparation. Previous UI generated each scope twice; this probe compares once for both. Warmed, alternating sequential runs. No filesystem operations, no GUI, no physical memory peak or end-to-end cleanup timing.", runs },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
