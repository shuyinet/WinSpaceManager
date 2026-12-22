using SysMgr.App.ViewModels;
using SysMgr.Core.Safety;
using SysMgr.Modules.Cleanup;
using Xunit;

namespace SysMgr.App.Tests;

public sealed class CleanupSummaryCacheTests
{
    [Fact]
    public void FailedRecalculationCannotPublishOldSummaryForDifferentInputs()
    {
        var cache = new CleanupSummaryCache();
        var item = Item(@"C:\cache", 10);
        var previous = cache.Get([item]);
        var invalid = new[] { Item(@"C:\first", long.MaxValue), Item(@"C:\second", long.MaxValue) };
        Assert.Throws<OverflowException>(() => cache.Get(invalid));
        Assert.Throws<OverflowException>(() => cache.Get(invalid));
        Assert.Same(previous, cache.Get([item]));
    }

    private static JunkItem Item(string path, long size) => new(Guid.NewGuid(), JunkKind.AppCache, null, path,
        new(SafetyLevel.High, "test", []), size, false, "sample");

    [Fact]
    public void RepeatedLargeSummaryReadsReuseResultButReplacementAndSelectionChangesRecompute()
    {
        var cache = new CleanupSummaryCache();
        var items = Enumerable.Range(0, 1000).Select(index => Item(@"C:\cache\" + index, 10)).ToList();
        var first = cache.Get(items);
        Assert.Equal(10000, first.Bytes);
        for (var i = 0; i < 100; i++) Assert.Same(first, cache.Get(items));
        items[0] = items[0] with { EstimatedSizeBytes = 100 };
        Assert.Equal(10090, cache.Get(items).Bytes);
        Assert.Equal(9990, cache.Get(items.Skip(1)).Bytes);
        items.Clear();
        Assert.Equal(0, cache.Get(items).Bytes);
    }

    [Fact]
    public void MutableExclusionListCannotLeaveStaleOverlapSummary()
    {
        var exclusions = new List<string>();
        var parent = Item(@"C:\cache", 4) with { ScanExcludedPaths = exclusions };
        var child = Item(@"C:\cache\child", 5);
        var cache = new CleanupSummaryCache();
        var first = cache.Get([parent, child]);
        Assert.Equal(5, first.Bytes);
        Assert.True(first.HasUnresolvedOverlap);
        exclusions.Add(child.Target);
        var changed = cache.Get([parent, child]);
        Assert.Equal(9, changed.Bytes);
        Assert.False(changed.HasUnresolvedOverlap);
        exclusions.Clear();
        Assert.True(cache.Get([parent, child]).HasUnresolvedOverlap);
    }
}
