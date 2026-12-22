using System.Diagnostics;
using System.Text.Json;
using SysMgr.Core.Safety;
using SysMgr.Modules.Cleanup;

internal static class CleanupSummaryProbe
{
    public static void Run()
    {
        var runs = new List<object>();
        var warmup = Create(100, false);
        Baseline(warmup);
        CleanupBatchScope.Summarize(warmup);
        foreach (var count in new[] { 5000, 10000 })
        foreach (var overlap in new[] { false, true })
        {
            var items = Create(count, overlap);
            var expected = Baseline(items);
            if (CleanupBatchScope.Summarize(items) != expected) throw new InvalidOperationException("Summary mismatch");
            for (var round = 0; round < 3; round++)
            foreach (var implementation in round % 2 == 0 ? new[] { "baseline", "indexed" } : new[] { "indexed", "baseline" })
            {
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                var result = implementation == "baseline" ? Baseline(items) : CleanupBatchScope.Summarize(items);
                timer.Stop();
                var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (result != expected) throw new InvalidOperationException("Timed summary mismatch");
                runs.Add(new { count, overlap, round, implementation, elapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
                    allocatedBytes = bytes, result.Bytes, result.HasUnresolvedOverlap });
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
            note = "In-memory synthetic paths; no filesystem operations or GUI. Baseline preserves the previous pairwise ancestor search and summary rules. Warmed, sequential, alternating order; allocation counts are current-thread managed bytes, not peak memory. Does not measure frame rate or competitor performance.", runs },
            new JsonSerializerOptions { WriteIndented = true }));
    }

    private static JunkItem[] Create(int count, bool overlap)
    {
        JunkItem Item(string path, long size, string[]? exclusions = null) => new(Guid.NewGuid(), JunkKind.AppCache, null,
            path, new(SafetyLevel.High, "synthetic", []), size, false, "synthetic", true, exclusions);
        var items = Enumerable.Range(0, count).Select(index => Item(@"C:\cache\item-" + index, 2)).ToList();
        if (overlap)
        {
            items.Add(Item(@"C:\cache", count * 2, [@"C:\cache\independent"]));
            items.Add(Item(@"C:\cache\independent", 7));
            items.Add(Item(@"C:\cache-other", 11));
        }
        return items.ToArray();
    }

    // Frozen pre-index implementation, kept only for controlled comparison.
    private static CleanupBatchScope.SizeSummary Baseline(IEnumerable<JunkItem> items)
    {
        var nodes = items.Where(item => item.CanClean).GroupBy(CleanupBatchScope.TargetKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => new Node(group.Key, group.ToArray())).OrderBy(node => node.Path.Length).ToArray();
        var roots = new List<Node>();
        for (var i = 0; i < nodes.Length; i++)
        {
            Node? parent = null;
            for (var j = i - 1; j >= 0; j--)
                if (Under(nodes[i].Path, nodes[j].Path)
                    && !nodes[j].Scopes.All(scope => scope.Any(excluded => Under(nodes[i].Path, excluded))))
                { parent = nodes[j]; break; }
            if (parent is null) roots.Add(nodes[i]); else parent.Children.Add(nodes[i]);
        }
        var summaries = roots.Select(Summarize).ToArray();
        return new(summaries.Sum(summary => summary.Bytes), summaries.Any(summary => summary.HasUnresolvedOverlap));
    }

    private sealed class Node(string path, JunkItem[] items)
    {
        public string Path { get; } = path;
        public JunkItem[] Items { get; } = items;
        public List<Node> Children { get; } = [];
        public HashSet<string>[] Scopes { get; } = items.Select(item => (item.ScanExcludedPaths ?? [])
            .Select(excluded => CleanupBatchScope.TargetKey(item with { Target = excluded }))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)).ToArray();
        public HashSet<string> Exclusions => Scopes[0];
    }

    private static CleanupBatchScope.SizeSummary Summarize(Node node)
    {
        var own = node.Items.Max(item => item.EstimatedSizeBytes);
        var children = node.Children.Select(Summarize).ToArray();
        var childBytes = children.Sum(summary => summary.Bytes);
        var uncertain = node.Scopes.Any(scope => !node.Exclusions.SetEquals(scope))
            || node.Items.Any(item => item.IncludesAlternateStreams != node.Items[0].IncludesAlternateStreams)
            || children.Any(summary => summary.HasUnresolvedOverlap)
            || (children.Length > 0 && (node.Items.Any(item => !item.MeasurementComplete) || childBytes > own
                || node.Children.Any(child => !node.Exclusions.SetEquals(child.Exclusions)
                    || child.Items.Any(item => item.IncludesAlternateStreams != node.Items[0].IncludesAlternateStreams))));
        return new(Math.Max(own, childBytes), uncertain);
    }

    private static bool Under(string candidate, string ancestor)
    {
        var root = ancestor.TrimEnd(System.IO.Path.DirectorySeparatorChar);
        return candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
            || (candidate.Length > root.Length && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && candidate[root.Length] == System.IO.Path.DirectorySeparatorChar);
    }
}
