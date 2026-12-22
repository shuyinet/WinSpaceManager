using System.Diagnostics;
using System.Text.Json;
using SysMgr.Core.Safety;
using SysMgr.Modules.Cleanup;

internal static class CleanupOverlapProbe
{
    public static void Run()
    {
        JunkItem[] Create(int count) => Enumerable.Range(0, count).Select(i => new JunkItem(Guid.NewGuid(),
            JunkKind.AppLogs, null, @"C:\synthetic-logs\item-" + i + ".log",
            new(SafetyLevel.High, "synthetic", []), 1, false, "synthetic")).ToArray();
        Baseline(Create(100));
        CleanupBatchScope.HasOverlappingTargets(Create(100));
        var runs = new List<object>();
        foreach (var count in new[] { 1000, 5000, 10000 })
        {
            var items = Create(count);
            for (var round = 0; round < 3; round++)
            foreach (var implementation in round % 2 == 0 ? new[] { "pairwise", "indexed" } : new[] { "indexed", "pairwise" })
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                var result = implementation == "pairwise" ? Baseline(items) : CleanupBatchScope.HasOverlappingTargets(items);
                timer.Stop();
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (result) throw new InvalidOperationException("Independent targets were reported as overlapping");
                runs.Add(new { count, round, implementation, elapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
                    allocatedBytes = allocated, hasOverlap = result });
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
            note = "In-memory independent synthetic paths, sequential alternating warmed runs. No filesystem writes or GUI. Current-thread managed allocations are not peak memory. Measures overlap detection only, not total cleanup or competitor performance.", runs },
            new JsonSerializerOptions { WriteIndented = true }));
    }

    // Frozen former pairwise implementation for a controlled same-process comparison.
    private static bool Baseline(IReadOnlyList<JunkItem> batch)
    {
        var keys = batch.Select(CleanupBatchScope.TargetKey).ToArray();
        bool Under(string candidate, string ancestor)
        {
            var root = ancestor.TrimEnd(Path.DirectorySeparatorChar);
            return candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
                || candidate.Length > root.Length && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    && candidate[root.Length] == Path.DirectorySeparatorChar;
        }
        for (var i = 0; i < keys.Length; i++)
            for (var j = i + 1; j < keys.Length; j++)
                if (keys[i].Equals(keys[j], StringComparison.OrdinalIgnoreCase)
                    || batch[i].Kind != JunkKind.RecycleBin && batch[j].Kind != JunkKind.RecycleBin
                        && (Under(keys[i], keys[j]) || Under(keys[j], keys[i]))) return true;
        return false;
    }
}
