using SysMgr.Core.Config;
using Xunit;
namespace SysMgr.Core.Tests;
public sealed class PathExclusionSettingsTests
{
    [Fact]
    public void NormalizesAndDeduplicatesAbsolutePaths()
    {
        var paths = PathExclusionSettings.Parse(" F:\\Data\\sub\\..\\keep\r\nf:\\data\\keep\n\n");
        Assert.Equal(new[] { @"F:\Data\keep" }, paths);
    }
    [Theory]
    [InlineData("relative")]
    [InlineData("C:relative")]
    public void RejectsRelativePaths(string path) => Assert.Throws<ArgumentException>(() => PathExclusionSettings.Parse(path));
}
