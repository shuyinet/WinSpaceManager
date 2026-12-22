using SysMgr.Modules.Migration;
using Xunit;
namespace SysMgr.Modules.Tests;
public sealed class FolderMigrationSelectionTests
{
    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"\\server\share\")]
    [InlineData(@"\\?\C:\")]
    public void LargeIndependentSelectionAndRootCollisionAreOrderIndependent(string root)
    {
        var paths = Enumerable.Range(0, 5000).Select(index => Path.Combine(root, "app-" + index)).ToArray();
        FolderMigrationSelection.ValidateNoOverlaps(paths);
        FolderMigrationSelection.ValidateNoOverlaps(paths.Reverse());
        var collision = paths.Append(Path.Combine(paths[4200], "plugins")).ToArray();
        Assert.Throws<ArgumentException>(() => FolderMigrationSelection.ValidateNoOverlaps(collision));
        Assert.Throws<ArgumentException>(() => FolderMigrationSelection.ValidateNoOverlaps(collision.Reverse()));
        Assert.Throws<ArgumentException>(() => FolderMigrationSelection.ValidateNoOverlaps(paths.Append(root)));
    }

    [Theory]
    [InlineData(@"C:\apps", false)]
    [InlineData(@"C:\apps", true)]
    [InlineData(@"\\server\share\apps", false)]
    [InlineData(@"\\server\share\apps", true)]
    public void SummaryDeduplicatesNestedRangesAndKeepsPartialLowerBound(string root, bool partial)
    {
        var sources = new[] { (root, partial ? 30L : 100L, !partial), (root + @"\a", 40L, true),
            (root + @"\b", 50L, true), (root + "-neighbor", 25L, true), (root + @"\a\.", 40L, true) };
        var summary = FolderMigrationSelection.Summarize(sources);
        Assert.Equal(partial ? 115 : 125, summary.Bytes);
        Assert.Equal(partial, summary.IsLowerBound);
        Assert.True(summary.HasOverlappingPaths);
        Assert.Equal(summary, FolderMigrationSelection.Summarize(sources.Reverse()));
    }

    [Theory]
    [InlineData(@"F:\Apps\A", @"f:\apps\a\.")]
    [InlineData(@"F:\Apps\A", @"F:\Apps\A\plugins")]
    [InlineData(@"F:\Apps\A\plugins", @"F:\Apps\A")]
    public void RejectsRepeatedOrNestedFolders(string first, string second)
        => Assert.Throws<ArgumentException>(() => FolderMigrationSelection.ValidateNoOverlaps(new[] { first, second }));
    [Fact]
    public void SimilarNamesAreIndependent()
        => FolderMigrationSelection.ValidateNoOverlaps(new[] { @"F:\Apps\A", @"F:\Apps\A-extra", @"F:\Apps\Other" });
}
