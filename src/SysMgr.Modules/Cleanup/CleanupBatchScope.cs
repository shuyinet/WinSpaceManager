using SysMgr.Modules.Internal;

namespace SysMgr.Modules.Cleanup;

/// <summary>批量清理中单个目标的复核范围。</summary>
public static class CleanupBatchScope
{
    public sealed record SizeSummary(long Bytes, bool HasUnresolvedOverlap);

    public static SizeSummary Summarize(IEnumerable<JunkItem> items)
    {
        var nodes = items.Where(item => item.CanClean).GroupBy(TargetKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SizeNode(group.Key, group.ToArray())).OrderBy(node => node.Path.Length).ToArray();
        var byPath = nodes.ToDictionary(node => node.Path, StringComparer.OrdinalIgnoreCase);
        var roots = new List<SizeNode>();
        for (var i = 0; i < nodes.Length; i++)
        {
            SizeNode? parent = null;
            // Query only actual ancestors, rather than comparing every preceding result.
            var ancestor = Path.IsPathFullyQualified(nodes[i].Path) ? Path.GetDirectoryName(nodes[i].Path) : null;
            while (!string.IsNullOrEmpty(ancestor))
            {
                if (byPath.TryGetValue(ancestor, out var candidate)
                    && !candidate.Scopes.All(scope => scope.Any(excluded => FileUtilities.IsNormalizedPathUnder(nodes[i].Path, excluded))))
                { parent = candidate; break; }
                ancestor = Path.GetDirectoryName(ancestor);
            }
            if (parent is null) roots.Add(nodes[i]);
            else parent.Children.Add(nodes[i]);
        }
        var summaries = roots.Select(SummarizeNode).ToArray();
        return new(summaries.Sum(summary => summary.Bytes), summaries.Any(summary => summary.HasUnresolvedOverlap));
    }

    private sealed class SizeNode(string path, JunkItem[] items)
    {
        public string Path { get; } = path;
        public JunkItem[] Items { get; } = items;
        public List<SizeNode> Children { get; } = new();
        public HashSet<string>[] Scopes { get; } = items.Select(ExclusionSet).ToArray();
        public HashSet<string> Exclusions => Scopes[0];
    }

    private static HashSet<string> ExclusionSet(JunkItem item) => (item.ScanExcludedPaths ?? Array.Empty<string>())
        .Select(path => Path.TrimEndingDirectorySeparator(FileUtilities.Normalize(path))).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static SizeSummary SummarizeNode(SizeNode node)
    {
        var own = node.Items.Max(item => item.EstimatedSizeBytes);
        var children = node.Children.Select(SummarizeNode).ToArray();
        var childBytes = children.Sum(summary => summary.Bytes);
        var uncertain = node.Scopes.Any(scope => !node.Exclusions.SetEquals(scope))
            || node.Items.Any(item => item.IncludesAlternateStreams != node.Items[0].IncludesAlternateStreams)
            || children.Any(summary => summary.HasUnresolvedOverlap)
            || (children.Length > 0 && (node.Items.Any(item => !item.MeasurementComplete) || childBytes > own
                || node.Children.Any(child => !node.Exclusions.SetEquals(child.Exclusions)
                    || child.Items.Any(item => item.IncludesAlternateStreams != node.Items[0].IncludesAlternateStreams))));
        // 完整且同口径的父计量已涵盖子范围；其他情况只给不重复累加的下限。
        return new(Math.Max(own, childBytes), uncertain);
    }

    public static string TargetKey(JunkItem item) => item.Kind == JunkKind.RecycleBin
        ? "$RecycleBin" : Path.TrimEndingDirectorySeparator(FileUtilities.Normalize(item.Target));

    public static JunkItem ForVerification(JunkItem item, IReadOnlyList<JunkItem> batch)
    {
        var key = TargetKey(item);
        var retained = (item.ScanExcludedPaths ?? Array.Empty<string>())
            .Concat(batch.SelectMany(candidate => candidate.ScanExcludedPaths ?? Array.Empty<string>()));
        var children = item.Kind == JunkKind.RecycleBin ? Array.Empty<string>() : batch
            .Where(candidate => candidate.Kind != JunkKind.RecycleBin).Select(TargetKey)
            .Where(path => !path.Equals(key, StringComparison.OrdinalIgnoreCase)
                && FileUtilities.IsNormalizedPathUnder(path, key));
        return item with { ScanExcludedPaths = retained.Concat(children).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    public static VerificationScope PrepareVerification(IReadOnlyList<JunkItem> batch, CancellationToken ct = default)
        => new(batch, ct);

    /// <summary>一次批量复核的路径索引；不读取磁盘，不在各目标间重复规范化整批路径。</summary>
    public sealed class VerificationScope
    {
        private readonly JunkItem[] _batch;
        private readonly string[] _retained;
        private readonly Dictionary<string, List<string>> _children = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool _lexicalFallback;

        internal VerificationScope(IReadOnlyList<JunkItem> batch, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _batch = batch.Select(item => item with { ScanExcludedPaths = item.ScanExcludedPaths?.ToArray() }).ToArray();
            _retained = _batch.SelectMany(item => item.ScanExcludedPaths ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var item in _batch)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Kind == JunkKind.RecycleBin) continue;
                var key = TargetKey(item);
                _keys.Add(key);
                _lexicalFallback |= !Path.IsPathFullyQualified(key);
            }
            if (_lexicalFallback) return;
            foreach (var key in _keys)
            {
                ct.ThrowIfCancellationRequested();
                var ancestor = Path.GetDirectoryName(key);
                while (!string.IsNullOrEmpty(ancestor))
                {
                    ct.ThrowIfCancellationRequested();
                    if (_keys.Contains(ancestor))
                    {
                        if (!_children.TryGetValue(ancestor, out var children)) _children[ancestor] = children = [];
                        children.Add(key);
                    }
                    ancestor = Path.GetDirectoryName(ancestor);
                }
            }
        }

        public JunkItem ForItem(JunkItem item)
        {
            var key = TargetKey(item);
            // An item outside this batch is supported by the existing lexical semantics.
            if (_lexicalFallback || item.Kind != JunkKind.RecycleBin && !_keys.Contains(key))
                return ForVerification(item, _batch);
            var children = item.Kind != JunkKind.RecycleBin && _children.TryGetValue(key, out var found)
                ? (IEnumerable<string>)found : [];
            return item with { ScanExcludedPaths = (item.ScanExcludedPaths ?? []).Concat(_retained)
                .Concat(children).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
        }
    }

    public static bool HasOverlappingTargets(IReadOnlyList<JunkItem> batch)
    {
        var keys = batch.Select(TargetKey).ToArray();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
            if (!paths.Add(keys[i])) return true;

        // Malformed legacy targets retain the original lexical comparison semantics.
        if (keys.Where((_, index) => batch[index].Kind != JunkKind.RecycleBin).Any(key => !Path.IsPathFullyQualified(key)))
            return HasLexicalOverlap(batch, keys);

        for (var i = 0; i < keys.Length; i++)
        {
            if (batch[i].Kind == JunkKind.RecycleBin) continue;
            var ancestor = Path.GetDirectoryName(keys[i]);
            while (!string.IsNullOrEmpty(ancestor))
            {
                if (paths.Contains(ancestor)) return true;
                ancestor = Path.GetDirectoryName(ancestor);
            }
        }
        return false;
    }

    private static bool HasLexicalOverlap(IReadOnlyList<JunkItem> batch, string[] keys)
    {
        for (var i = 0; i < keys.Length; i++)
            for (var j = i + 1; j < keys.Length; j++)
                if (keys[i].Equals(keys[j], StringComparison.OrdinalIgnoreCase)
                    || (batch[i].Kind != JunkKind.RecycleBin && batch[j].Kind != JunkKind.RecycleBin
                        && (FileUtilities.IsNormalizedPathUnder(keys[i], keys[j]) || FileUtilities.IsNormalizedPathUnder(keys[j], keys[i]))))
                    return true;
        return false;
    }

    public static bool CanCompareScanEstimates(IReadOnlyList<JunkItem> batch)
    {
        if (HasOverlappingTargets(batch) || batch.Any(item => !item.MeasurementComplete)) return false;
        var retained = batch.SelectMany(item => item.ScanExcludedPaths ?? Array.Empty<string>())
            .Select(path => Path.TrimEndingDirectorySeparator(FileUtilities.Normalize(path))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return !batch.Any(item => HasAdditionalRetainedPaths(item, retained));
    }

    internal static bool HasAdditionalRetainedPaths(JunkItem item, IEnumerable<string> retained)
    {
        if (item.Kind == JunkKind.RecycleBin) return false;
        var key = TargetKey(item);
        var original = (item.ScanExcludedPaths ?? Array.Empty<string>()).Select(FileUtilities.Normalize).ToArray();
        foreach (var candidate in retained)
        {
            var path = FileUtilities.Normalize(candidate);
            if ((FileUtilities.IsNormalizedPathUnder(path, key) || FileUtilities.IsNormalizedPathUnder(key, path))
                && !original.Any(excluded => FileUtilities.IsNormalizedPathUnder(path, excluded))) return true;
        }
        return false;
    }
}
