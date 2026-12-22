using SysMgr.Modules.Cleanup;
using Xunit;
namespace SysMgr.Modules.Tests;
public sealed class BrowserLocationSettingsTests
{
    [Fact]
    public void ParsesPathsWithSpacesAndEquals()
    {
        var parsed = BrowserLocationSettings.Parse("Chrome=F:\\Portable Apps\\Profile=1\nEdge=F:\\Edge");
        Assert.Equal(@"F:\Portable Apps\Profile=1", parsed[JunkBrowser.Chrome]);
        Assert.Equal(2, parsed.Count);
    }
    [Theory]
    [InlineData("Unknown=F:\\Data")]
    [InlineData("Chrome=relative")]
    [InlineData("Chrome=F:\\One\nchrome=F:\\Two")]
    public void RejectsInvalidConfiguration(string text) => Assert.Throws<ArgumentException>(() => BrowserLocationSettings.Parse(text));
}
