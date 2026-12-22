using System.IO;
using SysMgr.App;
using SysMgr.App.ViewModels;
using SysMgr.Core.Config;
using Xunit;

namespace SysMgr.App.Tests;

public sealed class ApplicationDataPathsTests : IDisposable
{
    private readonly string _parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    private readonly string _root;
    public ApplicationDataPathsTests()
    {
        _root = Path.Combine(_parent, "sysmgr-portable-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "application"));
    }

    [Fact]
    public void NormalModeKeepsExistingLocationAndResolutionDoesNotWriteData()
    {
        var local = Path.Combine(_root, "local");
        var paths = ApplicationDataPaths.Resolve(Path.Combine(_root, "application"), local, []);
        Assert.False(paths.Portable);
        Assert.Equal(Path.Combine(local, "sysmgr"), paths.Directory);
        Assert.Equal(Path.Combine(local, "sysmgr", "config.json"), paths.ConfigurationFile);
        Assert.False(Directory.Exists(local));
    }

    [Theory]
    [InlineData("--PORTABLE", true)]
    [InlineData("--portable-other", false)]
    public void PortableSwitchRequiresExactArgument(string argument, bool expected)
    {
        var app = Path.Combine(_root, "application");
        var paths = ApplicationDataPaths.Resolve(app, Path.Combine(_root, "local"), [argument]);
        Assert.Equal(expected, paths.Portable);
        if (expected)
        {
            Assert.Equal(Path.Combine(app, "sysmgr-data"), paths.Directory);
            Assert.Equal(Path.Combine(app, "sysmgr_portable.json"), paths.ConfigurationFile);
        }
    }

    [Fact]
    public async Task MarkerEnablesPortableConfigurationAndPersistenceStaysBesideApplication()
    {
        var app = Path.Combine(_root, "application");
        var marker = Path.Combine(app, "sysmgr_portable.json");
        await File.WriteAllTextAsync(marker, "{}");
        var paths = ApplicationDataPaths.Resolve(app, Path.Combine(_root, "local"), []);
        Assert.True(paths.Portable);
        var store = new JsonConfigStore(paths.ConfigurationFile);
        await store.UpdateAsync("sample", 42, CancellationToken.None);
        Assert.Equal(42, await new JsonConfigStore(marker).GetAsync<int>("sample", CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(_root, "local")));
    }

    [Fact]
    public async Task InvalidPortableMarkerDoesNotFallBackOrOverwriteOriginalFile()
    {
        var app = Path.Combine(_root, "application");
        var marker = Path.Combine(app, "sysmgr_portable.json");
        await File.WriteAllTextAsync(marker, "{broken");
        var paths = ApplicationDataPaths.Resolve(app, Path.Combine(_root, "local"), []);
        Assert.True(paths.Portable);
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => new JsonConfigStore(paths.ConfigurationFile).UpdateAsync("sample", 42, CancellationToken.None));
        Assert.Equal("{broken", await File.ReadAllTextAsync(marker));
        Assert.False(Directory.Exists(Path.Combine(_root, "local")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PortableModeDoesNotStartAutomaticUpdateDownload(bool portable)
    {
        var calls = 0;
        var model = new MainWindowViewModel(null!, portable, () => { calls++; return Task.CompletedTask; });
        model.StartUpdateCheck();
        model.StartUpdateCheck();
        Assert.Equal(portable ? 0 : 1, calls);
    }

    public void Dispose()
    {
        var resolved = Path.GetFullPath(_root);
        if (!string.Equals(Path.GetDirectoryName(resolved), _parent, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(resolved).StartsWith("sysmgr-portable-test-", StringComparison.Ordinal)) throw new IOException("Unexpected test cleanup path");
        Directory.Delete(resolved, recursive: true);
    }
}
