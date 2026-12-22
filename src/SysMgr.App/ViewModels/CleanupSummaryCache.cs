using SysMgr.Modules.Cleanup;

namespace SysMgr.App.ViewModels;

/// <summary>复用不可变条目快照的范围汇总，绑定重复读取只比较条目与排除列表。</summary>
internal sealed class CleanupSummaryCache
{
    private JunkItem[] _items = [];
    private string[][] _exclusions = [];
    private CleanupBatchScope.SizeSummary? _summary;

    public CleanupBatchScope.SizeSummary Get(IEnumerable<JunkItem> items)
    {
        if (_summary is not null)
        {
            var index = 0;
            var unchanged = true;
            foreach (var item in items)
            {
                if (index >= _items.Length || !ReferenceEquals(item, _items[index])
                    || !SameExclusions(item.ScanExcludedPaths, _exclusions[index]))
                { unchanged = false; break; }
                index++;
            }
            if (unchanged && index == _items.Length) return _summary;
        }
        var replacement = items.ToArray();
        var exclusions = replacement.Select(item => item.ScanExcludedPaths?.ToArray() ?? Array.Empty<string>()).ToArray();
        var summary = CleanupBatchScope.Summarize(replacement);
        _items = replacement;
        _exclusions = exclusions;
        _summary = summary;
        return _summary;
    }

    private static bool SameExclusions(IReadOnlyList<string>? current, string[] previous)
    {
        if ((current?.Count ?? 0) != previous.Length) return false;
        for (var i = 0; i < previous.Length; i++)
            if (!string.Equals(current![i], previous[i], StringComparison.Ordinal)) return false;
        return true;
    }
}
