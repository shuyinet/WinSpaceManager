using SysMgr.Core.Safety;
using SysMgr.Modules.Cleanup;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class CleanupBatchScopeTests
{
    [Theory]
    [InlineData(@"C:\verify")]
    [InlineData(@"\\server\share\verify")]
    [InlineData(@"\\?\C:\verify")]
    public void PreparedVerificationMatchesOriginalScopesForEveryItem(string root)
    {
        var random = new Random(43219);
        var targets = new[] { root, root + "-neighbor" }.SelectMany(parent => Enumerable.Range(0, 5)
            .SelectMany(i => new[] { parent, Path.Combine(parent, "branch-" + i), Path.Combine(parent, "branch-" + i, "child") })).ToArray();
        for (var round = 0; round < 100; round++)
        {
            var batch = Enumerable.Range(0, 20).Select(_ => Item(targets[random.Next(targets.Length)], 1,
                excluded: Enumerable.Range(0, random.Next(3)).Select(_ => targets[random.Next(targets.Length)] + "\\keep").ToArray())
                with { Kind = random.Next(10) == 0 ? JunkKind.RecycleBin : JunkKind.AppCache }).ToArray();
            var scope = CleanupBatchScope.PrepareVerification(batch);
            foreach (var item in batch.Concat([Item(root + "\\outside-batch", 1)]))
            {
                var expected = CleanupBatchScope.ForVerification(item, batch);
                var actual = scope.ForItem(item);
                Assert.Equal(expected with { ScanExcludedPaths = actual.ScanExcludedPaths }, actual);
                Assert.Equal(expected.ScanExcludedPaths!.Order(StringComparer.OrdinalIgnoreCase),
                    actual.ScanExcludedPaths!.Order(StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void PreparedVerificationSnapshotsSharedExclusionsAndSupportsCancellation()
    {
        var exclusions = new List<string> { @"C:\verify\keep" };
        var parent = Item(@"C:\verify", 1);
        var child = Item(@"C:\verify\child", 1, excluded: []) with { ScanExcludedPaths = exclusions };
        var scope = CleanupBatchScope.PrepareVerification([parent, child]);
        exclusions.Clear();
        exclusions.Add(@"C:\unexpected");
        var prepared = scope.ForItem(parent);
        Assert.Contains(@"C:\verify\keep", prepared.ScanExcludedPaths!);
        Assert.Contains(child.Target, prepared.ScanExcludedPaths!);
        Assert.DoesNotContain(@"C:\unexpected", prepared.ScanExcludedPaths!);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => CleanupBatchScope.PrepareVerification([parent, child], cancellation.Token));
    }

    [Theory]
    [InlineData(@"C:\overlap")]
    [InlineData(@"\\server\share\overlap")]
    [InlineData(@"\\?\C:\overlap")]
    public void IndexedOverlapMatchesPairwiseTruthAcrossOrderAndPathBoundaries(string root)
    {
        var random = new Random(98231);
        var targets = Enumerable.Range(0, 20).SelectMany(i => new[]
        {
            Path.Combine(root, "branch-" + i), Path.Combine(root, "branch-" + i, "child"),
            Path.Combine(root + "-neighbor", "branch-" + i)
        }).Concat([root, Path.GetPathRoot(root)!]).ToArray();
        for (var iteration = 0; iteration < 300; iteration++)
        {
            var batch = Enumerable.Range(0, random.Next(0, 12)).Select(_ =>
            {
                var item = Item(targets[random.Next(targets.Length)], 1);
                return random.Next(12) == 0 ? item with { Kind = JunkKind.RecycleBin }
                    : random.Next(5) == 0 ? item with { Target = item.Target.ToUpperInvariant() + "\\" } : item;
            }).ToArray();
            var expected = PairwiseOverlap(batch);
            Assert.Equal(expected, CleanupBatchScope.HasOverlappingTargets(batch));
            Assert.Equal(expected, CleanupBatchScope.HasOverlappingTargets(batch.Reverse().ToArray()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TenThousandIndependentTargetsRemainComparableUntilLastOverlap(bool duplicate)
    {
        var batch = Enumerable.Range(0, 10000).Select(i => Item(@"C:\logs\item-" + i + ".log", 1)).ToList();
        batch.Add(Item("ignored", 1) with { Kind = JunkKind.RecycleBin });
        Assert.False(CleanupBatchScope.HasOverlappingTargets(batch));
        Assert.True(CleanupBatchScope.CanCompareScanEstimates(batch));
        batch.Add(Item(duplicate ? @"c:\LOGS\item-9999.log" : @"C:\logs", 1));
        Assert.True(CleanupBatchScope.HasOverlappingTargets(batch));
        Assert.False(CleanupBatchScope.CanCompareScanEstimates(batch));
    }

    private static bool PairwiseOverlap(IReadOnlyList<JunkItem> batch)
    {
        var keys = batch.Select(CleanupBatchScope.TargetKey).ToArray();
        bool Under(string path, string ancestor) => path.Equals(ancestor.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(ancestor.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
            for (var j = i + 1; j < keys.Length; j++)
                if (keys[i].Equals(keys[j], StringComparison.OrdinalIgnoreCase)
                    || batch[i].Kind != JunkKind.RecycleBin && batch[j].Kind != JunkKind.RecycleBin
                        && (Under(keys[i], keys[j]) || Under(keys[j], keys[i]))) return true;
        return false;
    }

    [Theory]
    [InlineData(@"C:\summary")]
    [InlineData(@"\\server\share\summary")]
    [InlineData(@"\\?\C:\summary")]
    public void MixedScopesNeverExceedKnownUnionAndRemainOrderIndependent(string root)
    {
        var random = new Random(48123);
        var directories = new[] { root, root + "-neighbor" }.SelectMany(parent =>
            new[] { parent }.Concat(Enumerable.Range(0, 4).SelectMany(group =>
                new[] { Path.Combine(parent, "group-" + group) }.Concat(Enumerable.Range(0, 3)
                    .Select(child => Path.Combine(parent, "group-" + group, "child-" + child)))))).ToArray();
        var files = directories.Select(directory => Path.Combine(directory, "data.bin")).ToArray();
        bool Under(string candidate, string ancestor) => candidate.Equals(ancestor, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(ancestor.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        for (var iteration = 0; iteration < 300; iteration++)
        {
            var items = Enumerable.Range(0, 24).Select(_ =>
            {
                var target = directories[random.Next(directories.Length)];
                var exclusions = Enumerable.Range(0, random.Next(4)).Select(_ => directories[random.Next(directories.Length)]).ToArray();
                var bytes = files.Count(file => Under(file, target) && !exclusions.Any(excluded => Under(file, excluded)));
                return Item(target, bytes, excluded: exclusions) with { CanClean = random.Next(8) != 0 };
            }).ToArray();
            var unionBytes = files.Count(file => items.Any(item => item.CanClean && Under(file, item.Target)
                && !(item.ScanExcludedPaths ?? []).Any(excluded => Under(file, excluded))));
            var summary = CleanupBatchScope.Summarize(items);
            Assert.InRange(summary.Bytes, 0, unionBytes);
            if (!summary.HasUnresolvedOverlap) Assert.Equal(unionBytes, summary.Bytes);
            Assert.Equal(summary, CleanupBatchScope.Summarize(items.Reverse()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeSiblingSetsPreserveOverlapsAndExcludedIndependentChildren(bool reverse)
    {
        var items = Enumerable.Range(0, 5000).Select(index => Item(@"C:\cache\item-" + index, 2)).ToList();
        items.Add(Item(@"C:\cache", 10000, excluded: [@"C:\cache\independent"]));
        items.Add(Item(@"C:\cache\independent", 7));
        items.Add(Item(@"C:\cache-other", 11));
        items.Add(Item(@"c:\CACHE\item-1", 2));
        if (reverse) items.Reverse();
        var result = CleanupBatchScope.Summarize(items);
        Assert.Equal(10018, result.Bytes);
        // Child scopes differ from the parent's explicit exclusion set.
        Assert.True(result.HasUnresolvedOverlap);
    }

    [Theory]
    [InlineData(@"C:\", @"C:\cache", @"C:\cache\child")]
    [InlineData(@"\\server\share\", @"\\server\share\cache", @"\\server\share\cache\child")]
    public void ExcludedNearestAncestorStillFindsCoveringVolumeOrShareRoot(string root, string parent, string child)
    {
        var result = CleanupBatchScope.Summarize([Item(root, 100), Item(parent, 40, excluded: [child]), Item(child, 10)]);
        Assert.Equal(100, result.Bytes);
        Assert.True(result.HasUnresolvedOverlap);
    }

    [Theory]
    [InlineData(@"C:\cache\new", true)]
    [InlineData(@"C:\", true)]
    [InlineData(@"C:\cache-other", false)]
    [InlineData(@"C:\cache\kept\nested", false)]
    public void AdditionalRetainedPathsRespectExistingCoverageAndPathBoundaries(string retained, bool changed)
    {
        var item = Item(@"C:\cache", 100, excluded: [@"C:\cache\kept"]);
        Assert.Equal(changed, CleanupBatchScope.HasAdditionalRetainedPaths(item, [retained]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlappingDifferentStreamMeasurementModesAreLowerBounds(bool duplicate)
    {
        var parent = Item(@"C:\cache", 100);
        var child = Item(duplicate ? @"C:\cache" : @"C:\cache\child", 40) with { IncludesAlternateStreams = true };
        var batch = new[] { parent, child };
        var summary = CleanupBatchScope.Summarize(batch);
        Assert.Equal(100, summary.Bytes);
        Assert.True(summary.HasUnresolvedOverlap);
        Assert.False(CleanupBatchScope.CanCompareScanEstimates(batch));
        Assert.False(CleanupBatchScope.ForVerification(parent, batch).IncludesAlternateStreams);
        Assert.True(CleanupBatchScope.ForVerification(child, batch).IncludesAlternateStreams);
    }

    [Fact]
    public void IndependentStreamMeasurementModesCanBeSummedWithoutInventingOverlap()
    {
        var batch = new[] { Item(@"C:\cache-a", 100), Item(@"C:\cache-b", 40) with { IncludesAlternateStreams = true } };
        var summary = CleanupBatchScope.Summarize(batch);
        Assert.Equal(140, summary.Bytes);
        Assert.False(summary.HasUnresolvedOverlap);
        Assert.True(CleanupBatchScope.CanCompareScanEstimates(batch));
    }

    [Fact]
    public void ExplicitlyExcludedChildIsAnIndependentMeasuredScope()
    {
        var summary = CleanupBatchScope.Summarize([
            Item(@"C:\cache", 4, excluded: [@"C:\cache\child"]), Item(@"C:\cache\child", 5)]);
        Assert.Equal(9, summary.Bytes);
        Assert.False(summary.HasUnresolvedOverlap);
    }

    private static JunkItem Item(string path, long bytes, bool complete = true, string[]? excluded = null)
        => new(Guid.NewGuid(), JunkKind.AppCache, null, path, new(SafetyLevel.High, "test", []), bytes, false, "sample", complete, excluded);

    [Fact]
    public void ComparableParentAndDuplicateScopesAreCountedOnceWithoutMergingPrefixSibling()
    {
        var summary = CleanupBatchScope.Summarize([
            Item(@"C:\cache", 100), Item(@"C:\cache\", 100), Item(@"C:\cache\child", 40),
            Item(@"C:\cache\child\nested", 20), Item(@"C:\cache\second", 10), Item(@"C:\cache-other", 25)]);
        Assert.Equal(125, summary.Bytes);
        Assert.False(summary.HasUnresolvedOverlap);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InconsistentOrIncompleteParentRetainsLargestKnownCoverageAsLowerBound(bool incomplete)
    {
        var summary = CleanupBatchScope.Summarize([Item(@"C:\cache", 30, !incomplete), Item(@"C:\cache\a", 40), Item(@"C:\cache\b", 50)]);
        Assert.Equal(90, summary.Bytes);
        Assert.True(summary.HasUnresolvedOverlap);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DifferentExclusionScopesDoNotPretendToBeAnExactCombinedSize(bool sameTarget)
    {
        var summary = CleanupBatchScope.Summarize([
            Item(@"C:\cache", 100, excluded: [@"C:\cache\child\keep"]),
            Item(sameTarget ? @"C:\cache" : @"C:\cache\child", 40)]);
        Assert.Equal(100, summary.Bytes);
        Assert.True(summary.HasUnresolvedOverlap);
    }

    [Fact]
    public void UncleanableDataIsExcludedAndRecycleBinRemainsOneVirtualTarget()
    {
        var summary = CleanupBatchScope.Summarize([
            Item(@"C:\cache", 100) with { CanClean = false },
            Item("$RecycleBin", 32) with { Kind = JunkKind.RecycleBin },
            Item("$RecycleBin", 32) with { Kind = JunkKind.RecycleBin }]);
        Assert.Equal(32, summary.Bytes);
        Assert.False(summary.HasUnresolvedOverlap);
    }
}
