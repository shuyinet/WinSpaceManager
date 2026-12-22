using SysMgr.Modules.Internal;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class FileMeasurementTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyDirectoryTraversalReportsLocationAndCanBeCanceled(bool cancel)
    {
        using var ws = new TempWorkspace();
        using var cancellation = new CancellationTokenSource();
        var root = ws.CreateDirectory("cache");
        for (var i = 0; i < 64; i++) ws.CreateDirectory("cache/child-" + i);
        var visitedChild = false;
        long Measure() => FileUtilities.Measure(root, null, out _, cancellation.Token, progress: (path, files, bytes) =>
        {
            Assert.Equal(0, files);
            Assert.Equal(0, bytes);
            if (path == root) return;
            visitedChild = true;
            if (cancel) cancellation.Cancel();
        });
        if (cancel) Assert.ThrowsAny<OperationCanceledException>(() => Measure());
        else Assert.Equal(0, Measure());
        Assert.True(visitedChild);
        Assert.Equal(64, Directory.GetDirectories(root).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryReplacedDuringMeasurementIsIncompleteAndDoesNotCountExternalStreams(bool deep)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("cache");
        var held = Path.Combine(ws.Root, "original-cache");
        var external = ws.CreateDirectory("external");
        foreach (var name in new[] { "a", "b" })
        {
            var file = ws.CreateFile("cache/" + name, "data");
            File.WriteAllText(file + ":metadata", "x");
            ws.CreateFile("external/" + name, new string('e', 10000));
            File.WriteAllText(Path.Combine(external, name) + ":metadata", new string('s', 20000));
        }
        var replaced = false;
        try
        {
            var size = FileUtilities.Measure(root, null, out var complete, includeStreams: deep, progress: (_, count, _) =>
            {
                if (count != 1 || replaced) return;
                Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(root)));
                Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(held)));
                Directory.Move(root, held);
                new SysMgr.Infra.LinkManager().CreateJunction(root, external);
                replaced = true;
            });
            Assert.True(replaced);
            Assert.False(complete);
            Assert.InRange(size, deep ? 5L : 4L, deep ? 5L : 8L);
            foreach (var name in new[] { "a", "b" })
            {
                Assert.Equal("data", File.ReadAllText(Path.Combine(held, name)));
                Assert.Equal(20000, File.ReadAllText(Path.Combine(external, name) + ":metadata").Length);
            }
        }
        finally { if (replaced) Directory.Delete(root, recursive: false); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeasurementProgressCountsRetainedScopeAndSupportsCancellation(bool cancel)
    {
        using var ws = new TempWorkspace();
        using var cancellation = new CancellationTokenSource();
        var root = ws.CreateDirectory("cache");
        for (var i = 0; i < 32; i++) ws.CreateFile("cache/" + i, "data");
        var excluded = ws.CreateFile("cache/keep", "retained content");
        var reports = new List<(int Files, long Bytes)>();
        long Measure() => FileUtilities.Measure(root, null, out _, cancellation.Token, [excluded], progress: (path, count, bytes) =>
        {
            Assert.True(Path.IsPathFullyQualified(path));
            reports.Add((count, bytes));
            if (cancel && count > 0) cancellation.Cancel();
        });
        if (cancel) Assert.ThrowsAny<OperationCanceledException>(() => Measure());
        else
        {
            Assert.Equal(128, Measure());
            Assert.Equal((32, 128L), reports.Last());
        }
        Assert.Equal((0, 0L), reports.First());
        Assert.True(reports.Zip(reports.Skip(1)).All(pair => pair.First.Files <= pair.Second.Files && pair.First.Bytes <= pair.Second.Bytes));
        Assert.Equal(33, Directory.GetFiles(root).Length);
        Assert.Equal("retained content", File.ReadAllText(excluded));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StreamAwareMeasurementIncludesNamedStreamsAndHonorsExclusions(bool singleFile)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("cache");
        var file = ws.CreateFile("cache/data", "1234");
        File.WriteAllBytes(file + ":metadata", new byte[123]);
        File.WriteAllBytes(file + ":second", new byte[7]);
        var excluded = ws.CreateFile("cache/excluded", "abc");
        File.WriteAllBytes(excluded + ":metadata", new byte[1000]);
        var path = singleFile ? file : root;
        Assert.Equal(134, FileUtilities.Measure(path, null, out var complete, excludedPaths: [excluded], includeStreams: true));
        Assert.True(complete);
        Assert.Equal(4, FileUtilities.Measure(path, null, out complete, excludedPaths: [excluded]));
        Assert.True(complete);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => FileUtilities.Measure(path, null, out _, cancellation.Token, includeStreams: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InternalDirectoryLinksAreIncompleteUnlessExplicitlyExcluded(bool excluded)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("cache");
        ws.CreateFile("cache/local", "1234");
        var external = ws.CreateDirectory("external");
        var content = ws.CreateFile("external/data", "outside");
        var link = Path.Combine(root, "linked");
        new SysMgr.Infra.LinkManager().CreateJunction(link, external);
        try
        {
            Assert.Equal(4, FileUtilities.Measure(root, null, out var completed, excludedPaths: excluded ? [link] : null));
            Assert.Equal(excluded, completed);
            Assert.Equal("outside", File.ReadAllText(content));
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredBudgetAppliesToBothFileAndDirectory(bool singleFile)
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("data.bin", "data");
        var measured = FileUtilities.Measure(singleFile ? file : ws.Root, TimeSpan.Zero, out var complete);
        Assert.Equal(0, measured);
        Assert.False(complete);
        Assert.Equal("data", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MaximumBudgetDoesNotOverflowAndMeasuresWholeSample(bool singleFile)
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("data.bin", "data");
        Assert.Equal(4, FileUtilities.Measure(singleFile ? file : ws.Root, TimeSpan.MaxValue, out var complete));
        Assert.True(complete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeasurementDoesNotFollowAncestorDirectoryAlias(bool file)
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        ws.CreateFile("external/nested/data.txt", "external content");
        var alias = Path.Combine(ws.Root, "alias");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, external);
        try
        {
            var path = Path.Combine(alias, "nested");
            if (file) path = Path.Combine(path, "data.txt");
            Assert.Equal(0, FileUtilities.Measure(path, null, out var complete));
            Assert.False(complete);
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public void MixedDirectoryMeasurementKeepsExcludedSubtreeAndPrefixSiblingSeparate()
    {
        using var ws = new TempWorkspace();
        var excluded = ws.CreateDirectory("cache");
        ws.CreateFile("cache/skip.bin", "excluded");
        ws.CreateFile("cache-other/keep.bin", "12345");
        ws.CreateFile("nested/data.bin", "123");
        Assert.Equal(8, FileUtilities.Measure(ws.Root, null, out var complete, excludedPaths: [excluded + Path.DirectorySeparatorChar]));
        Assert.True(complete);
    }

    [Theory]
    [InlineData(@"C:\cache\data.zip", @"C:\cache", true)]
    [InlineData(@"C:\cache-other\data.zip", @"C:\cache", false)]
    [InlineData(@"c:\CACHE", @"C:\cache\", true)]
    [InlineData(@"C:\cache\data.zip", @"C:\", true)]
    public void NormalizedExclusionsKeepDirectoryBoundaries(string path, string root, bool expected)
        => Assert.Equal(expected, FileUtilities.IsNormalizedPathUnder(path, root));

    [Fact]
    public void ExcludedSubtreeIsNotCounted()
    {
        using var ws = new TempWorkspace();
        ws.CreateFile("included.txt", "1234");
        var excluded = ws.CreateDirectory("excluded");
        ws.CreateFile("excluded/data.txt", "123456789");
        var size = FileUtilities.Measure(ws.Root, null, out var completed, excludedPaths: new[] { excluded });
        Assert.True(completed);
        Assert.Equal(new FileInfo(Path.Combine(ws.Root, "included.txt")).Length, size);
    }

    [Fact]
    public void ExhaustedBudgetReturnsIncompleteResult()
    {
        using var ws = new TempWorkspace();
        ws.CreateFile("data.txt", "data");
        var size = FileUtilities.Measure(ws.Root, TimeSpan.FromTicks(-1), out var completed);
        Assert.False(completed);
        Assert.Equal(0, size);
    }

    [Fact]
    public void CanceledMeasurementThrows()
    {
        using var ws = new TempWorkspace();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => FileUtilities.Measure(ws.Root, null, out _, cts.Token));
    }
}
