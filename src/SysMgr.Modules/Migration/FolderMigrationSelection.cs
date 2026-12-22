namespace SysMgr.Modules.Migration;

public static class FolderMigrationSelection
{
    public sealed record SizeSummary(long Bytes, bool IsLowerBound, bool HasOverlappingPaths);

    public static SizeSummary Summarize(IEnumerable<(string Path, long Bytes, bool Complete)> sources)
    {
        var nodes = sources.GroupBy(source => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(source.Path)),
                StringComparer.OrdinalIgnoreCase)
            .Select(group => new SizeNode(group.Key, group.Max(source => source.Bytes),
                group.Any(source => !source.Complete) || group.Select(source => source.Bytes).Distinct().Skip(1).Any(), group.Count() > 1))
            .OrderBy(node => node.Path.Length).ToArray();
        var byPath = nodes.ToDictionary(node => node.Path, StringComparer.OrdinalIgnoreCase);
        var roots = new List<SizeNode>();
        foreach (var node in nodes)
        {
            if (node.Bytes < 0) throw new ArgumentOutOfRangeException(nameof(sources));
            var ancestor = System.IO.Path.GetDirectoryName(node.Path);
            SizeNode? parent = null;
            while (!string.IsNullOrEmpty(ancestor))
            {
                if (byPath.TryGetValue(ancestor, out parent)) break;
                ancestor = System.IO.Path.GetDirectoryName(ancestor);
            }
            if (parent is null) roots.Add(node);
            else { parent.Children.Add(node); parent.Overlap = true; }
        }
        SizeSummary Measure(SizeNode node)
        {
            var children = node.Children.Select(Measure).ToArray();
            var childBytes = children.Sum(child => child.Bytes);
            return new(Math.Max(node.Bytes, childBytes), node.Partial || childBytes > node.Bytes || children.Any(child => child.IsLowerBound),
                node.Overlap || children.Any(child => child.HasOverlappingPaths));
        }
        var summaries = roots.Select(Measure).ToArray();
        return new(summaries.Sum(summary => summary.Bytes), summaries.Any(summary => summary.IsLowerBound),
            summaries.Any(summary => summary.HasOverlappingPaths));
    }

    private sealed class SizeNode(string path, long bytes, bool partial, bool overlap)
    {
        public string Path { get; } = path;
        public long Bytes { get; } = bytes;
        public bool Partial { get; } = partial;
        public bool Overlap { get; set; } = overlap;
        public List<SizeNode> Children { get; } = [];
    }

    public static void ValidateNoOverlaps(IEnumerable<string> sources)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in sources.Select(source => Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)))
                     .OrderBy(path => path.Length))
        {
            if (!seen.Add(path))
                throw new ArgumentException($"所选安装目录重复，请只选择一个范围：{path}");
            var ancestor = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(ancestor))
            {
                if (seen.Contains(ancestor))
                    throw new ArgumentException($"所选安装目录嵌套，请只选择一个范围：{ancestor}；{path}");
                ancestor = Path.GetDirectoryName(ancestor);
            }
        }
    }
}
