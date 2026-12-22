using SysMgr.App.ViewModels;
using SysMgr.Core.Config;
using SysMgr.Modules.Cleanup;
using Xunit;

namespace SysMgr.App.Tests;

public sealed class DeveloperCacheSettingsTests
{
    [Fact]
    public void NpmLogPickerChangesOnlyLogLocationWithoutSaving()
    {
        var config = new SettingsStore();
        var model = new SettingsViewModel(config, (tool, current) =>
        {
            Assert.Equal("npm 日志", tool);
            Assert.Equal(@"D:\logs", current);
            return @" E:\npm-logs\ ";
        }) { NpmLogsPath = @"D:\logs", NpmCachePath = @"D:\npm-cache" };
        model.BrowseNpmLogsCommand.Execute(null);
        Assert.Equal(@"E:\npm-logs", model.NpmLogsPath);
        Assert.Equal(@"D:\npm-cache", model.NpmCachePath);
        Assert.Empty(config.Values);
    }

    [Theory]
    [InlineData(Environment.SpecialFolder.UserProfile)]
    [InlineData(Environment.SpecialFolder.LocalApplicationData)]
    [InlineData(Environment.SpecialFolder.ApplicationData)]
    [InlineData(Environment.SpecialFolder.MyDocuments)]
    [InlineData(Environment.SpecialFolder.DesktopDirectory)]
    public void BroadPersonalDirectoryIsRejectedButSpecificCacheAndPrefixSiblingAreAllowed(Environment.SpecialFolder folder)
    {
        var root = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        Assert.False(string.IsNullOrWhiteSpace(root));
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NpmLogsRoot: root).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetPackagesRoot: root).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetHttpRoot: root).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetPluginsRoot: root).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetPackagesRoot: @"\\?\" + root).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetHttpRoot: @"\\?\" + root + @"\cache\..").Normalize());
        var child = System.IO.Path.Combine(root, "specific-tool-cache");
        Assert.Equal(child, new DeveloperCacheLocations(NuGetHttpRoot: child).Normalize().NuGetHttpRoot);
        var sibling = root.TrimEnd('\\') + "-cache";
        Assert.Equal(sibling, new DeveloperCacheLocations(NuGetHttpRoot: sibling).Normalize().NuGetHttpRoot);
    }

    [Fact]
    public async Task BroadNuGetRootFailsBeforeSettingsAreWritten()
    {
        var config = new SettingsStore();
        var model = new SettingsViewModel(config)
        { NuGetPackagesPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify) };
        await model.SaveAsync();
        Assert.Contains("保存失败", model.StatusText);
        Assert.Contains("保护范围", model.StatusText);
        Assert.Empty(config.Values);
        Assert.Equal(0, config.BatchWrites);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NuGetDirectoryPickerUpdatesOnlyItsOwnField(int selected)
    {
        var config = new SettingsStore();
        var labels = new[] { "NuGet 全局包", "NuGet HTTP", "NuGet 插件" };
        var paths = new[] { @"D:\packages", @"D:\http", @"D:\plugins" };
        var model = new SettingsViewModel(config, (tool, current) =>
        {
            Assert.Equal(labels[selected], tool);
            Assert.Equal(paths[selected], current);
            return @" E:\cache\ ";
        }) { NuGetPackagesPath = paths[0], NuGetHttpCachePath = paths[1], NuGetPluginsCachePath = paths[2] };
        var commands = new[] { model.BrowseNuGetPackagesCommand, model.BrowseNuGetHttpCacheCommand, model.BrowseNuGetPluginsCacheCommand };
        commands[selected].Execute(null);
        var actual = new[] { model.NuGetPackagesPath, model.NuGetHttpCachePath, model.NuGetPluginsCachePath };
        for (var i = 0; i < actual.Length; i++) Assert.Equal(i == selected ? @"E:\cache" : paths[i], actual[i]);
        Assert.Empty(config.Values);
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\cache\..")]
    [InlineData(@"\\server\share\")]
    public void DeveloperCacheLocationRejectsVolumeAndShareRoots(string path)
    {
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(PipRoot: path).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NpmRoot: path).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NpmLogsRoot: path).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetPackagesRoot: path).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetHttpRoot: path).Normalize());
        Assert.Throws<ArgumentException>(() => new DeveloperCacheLocations(NuGetPluginsRoot: path).Normalize());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryPickerUpdatesOnlyChosenFieldWithoutSaving(bool pip)
    {
        var config = new SettingsStore();
        var model = new SettingsViewModel(config, (tool, current) =>
        {
            Assert.Equal(pip ? "pip" : "npm", tool);
            Assert.Equal(pip ? @"D:\pip" : @"D:\npm", current);
            return @"E:\old\..\cache\";
        }) { PipCachePath = @"D:\pip", NpmCachePath = @"D:\npm" };
        (pip ? model.BrowsePipCacheCommand : model.BrowseNpmCacheCommand).Execute(null);
        Assert.Equal(pip ? @"E:\cache" : @"D:\pip", model.PipCachePath);
        Assert.Equal(pip ? @"D:\npm" : @"E:\cache", model.NpmCachePath);
        Assert.Contains("请保存", model.StatusText);
        Assert.Empty(config.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanceledOrFailedDirectorySelectionKeepsPreviousPath(bool fails)
    {
        var model = new SettingsViewModel(new SettingsStore(), (_, _) => fails ? throw new System.IO.IOException("unavailable") : null)
            { PipCachePath = @"D:\previous" };
        model.BrowsePipCacheCommand.Execute(null);
        Assert.Equal(@"D:\previous", model.PipCachePath);
        if (fails) Assert.Contains("选择目录失败", model.StatusText);
    }

    [Fact]
    public async Task SavingLocksEditingAndRejectsLoadSaveAndBrowseReentry()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = new SettingsStore { SaveGate = release.Task };
        var pickerCalls = 0;
        var model = new SettingsViewModel(config, (_, _) => { pickerCalls++; return @"E:\new"; }) { PipCachePath = @"D:\pip" };
        var saving = model.SaveAsync();
        try
        {
            Assert.True(model.IsBusy);
            Assert.False(model.CanEditSettings);
            Assert.False(model.SaveCommand.CanExecute(null));
            Assert.False(model.BrowsePipCacheCommand.CanExecute(null));
            Assert.False(model.BrowseNuGetPackagesCommand.CanExecute(null));
            Assert.False(model.BrowseNuGetHttpCacheCommand.CanExecute(null));
            Assert.False(model.BrowseNuGetPluginsCacheCommand.CanExecute(null));
            await model.SaveAsync();
            await model.LoadAsync();
            model.BrowsePipCacheCommand.Execute(null);
            model.BrowseNuGetPackagesCommand.Execute(null);
            model.BrowseNuGetHttpCacheCommand.Execute(null);
            model.BrowseNuGetPluginsCacheCommand.Execute(null);
            Assert.Equal(1, config.BatchWrites);
            Assert.Equal(0, pickerCalls);
            Assert.Equal(@"D:\pip", model.PipCachePath);
        }
        finally { release.TrySetResult(); await saving.WaitAsync(TimeSpan.FromSeconds(3)); }
        Assert.False(model.IsBusy);
        Assert.True(model.CanEditSettings);
        Assert.True(model.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task LaterSectionLoadFailurePreservesAllPreviousFields()
    {
        var config = new SettingsStore { FailReadSection = "app" };
        config.Values["developerCacheLocations"] = new DeveloperCacheLocations(@"E:\loaded");
        config.Values["browserLocations"] = new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = @"E:\browser" };
        var model = new SettingsViewModel(config) { PipCachePath = @"D:\previous", BrowserLocationsText = "previous", LargeFileThresholdMb = 321 };
        await model.LoadAsync();
        Assert.Equal(@"D:\previous", model.PipCachePath);
        Assert.Equal("previous", model.BrowserLocationsText);
        Assert.Equal(321, model.LargeFileThresholdMb);
        Assert.Contains("加载失败", model.StatusText);
        Assert.True(model.CanEditSettings);
    }

    [Fact]
    public async Task SaveAndLoadNormalizeDeveloperRootsAndBlankRestoresDefault()
    {
        var config = new SettingsStore();
        var model = new SettingsViewModel(config) { PipCachePath = @" D:\Caches\old\..\pip\ ", NpmCachePath = @" E:\npm-cache\ ",
            NuGetPackagesPath = @" D:\nuget\packages\ ", NuGetHttpCachePath = @" E:\nuget\v3-cache\ ", NuGetPluginsCachePath = @" E:\nuget\plugins-cache\ ",
            NpmLogsPath = @" E:\npm-logs\ " };
        await model.SaveAsync();
        Assert.Contains("已保存", model.StatusText);
        Assert.Equal(1, config.BatchWrites);
        Assert.Equal(0, config.SingleWrites);
        var saved = await config.GetAsync<DeveloperCacheLocations>("developerCacheLocations", CancellationToken.None);
        Assert.Equal(@"D:\Caches\pip", saved!.PipRoot);
        Assert.Equal(@"E:\npm-cache", saved.NpmRoot);
        Assert.Equal(@"E:\npm-logs", saved.NpmLogsRoot);
        Assert.Equal(@"D:\nuget\packages", saved.NuGetPackagesRoot);
        Assert.Equal(@"E:\nuget\v3-cache", saved.NuGetHttpRoot);
        Assert.Equal(@"E:\nuget\plugins-cache", saved.NuGetPluginsRoot);
        var reloaded = new SettingsViewModel(config);
        await reloaded.LoadAsync();
        Assert.Equal(saved.PipRoot, reloaded.PipCachePath);
        Assert.Equal(saved.NpmRoot, reloaded.NpmCachePath);
        Assert.Equal(saved.NpmLogsRoot, reloaded.NpmLogsPath);
        Assert.Equal(saved.NuGetPackagesRoot, reloaded.NuGetPackagesPath);
        Assert.Equal(saved.NuGetHttpRoot, reloaded.NuGetHttpCachePath);
        Assert.Equal(saved.NuGetPluginsRoot, reloaded.NuGetPluginsCachePath);
        reloaded.PipCachePath = " ";
        reloaded.NpmCachePath = "";
        reloaded.NpmLogsPath = " ";
        reloaded.NuGetPackagesPath = "";
        reloaded.NuGetHttpCachePath = " ";
        reloaded.NuGetPluginsCachePath = "";
        await reloaded.SaveAsync();
        saved = await config.GetAsync<DeveloperCacheLocations>("developerCacheLocations", CancellationToken.None);
        Assert.Null(saved!.PipRoot);
        Assert.Null(saved.NpmRoot);
        Assert.Null(saved.NpmLogsRoot);
        Assert.Null(saved.NuGetPackagesRoot);
        Assert.Null(saved.NuGetHttpRoot);
        Assert.Null(saved.NuGetPluginsRoot);
    }

    [Theory]
    [InlineData("relative", "")]
    [InlineData("", @"E:relative")]
    public async Task InvalidCacheRootIsRejectedBeforeAnySettingIsWritten(string pip, string npm)
    {
        var config = new SettingsStore();
        var model = new SettingsViewModel(config) { PipCachePath = pip, NpmCachePath = npm };
        await model.SaveAsync();
        Assert.Contains("保存失败", model.StatusText);
        Assert.Contains("绝对路径", model.StatusText);
        Assert.Empty(config.Values);
    }

    private sealed class SettingsStore : IConfigStore
    {
        public Dictionary<string, object> Values { get; } = new();
        public int BatchWrites { get; private set; }
        public int SingleWrites { get; private set; }
        public Task? SaveGate { get; init; }
        public string? FailReadSection { get; init; }
        public Task<T?> GetAsync<T>(string key, CancellationToken ct) => key == FailReadSection
            ? Task.FromException<T?>(new System.IO.IOException("read failed")) : Task.FromResult(Values.TryGetValue(key, out var value) ? (T)value : default);
        public Task UpdateAsync<T>(string key, T value, CancellationToken ct) { SingleWrites++; Values[key] = value!; return Task.CompletedTask; }
        public async Task UpdateSectionsAsync(IReadOnlyDictionary<string, object?> values, CancellationToken ct)
        { BatchWrites++; if (SaveGate is not null) await SaveGate; foreach (var pair in values) Values[pair.Key] = pair.Value!; }
        public Task ResetAsync(string key, CancellationToken ct) { Values.Remove(key); return Task.CompletedTask; }
    }
}
