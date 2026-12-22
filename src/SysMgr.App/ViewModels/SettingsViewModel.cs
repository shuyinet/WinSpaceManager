using SysMgr.Modules.Cleanup;
using SysMgr.Core.Config;

namespace SysMgr.App.ViewModels;

/// <summary>应用级设置（持久化到 config.json 的 "app" 节）。</summary>
public sealed record AppSettingsData(
    string Theme = "Dark",
    int LargeFileThresholdMb = 100,
    int RollbackRetentionDays = 30,
    bool TelemetryEnabled = false,
    string ExcludePaths = "");

/// <summary>设置页 ViewModel：加载/保存全局偏好与帮助信息。</summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private const string Section = "app";
    private readonly IConfigStore _config;
    private readonly Func<string, string?, string?> _chooseCacheDirectory;
    private bool _isSaving;
    private bool _isLoading;

    private int _largeFileThresholdMb = 100;
    private int _rollbackRetentionDays = 30;
    private bool _telemetryEnabled;
    private string _excludePaths = string.Empty;
    private string _browserLocationsText = string.Empty;
    private string _pipCachePath = string.Empty;
    private string _npmCachePath = string.Empty;
    private string _npmLogsPath = string.Empty;
    private string _nuGetPackagesPath = string.Empty;
    private string _nuGetHttpCachePath = string.Empty;
    private string _nuGetPluginsCachePath = string.Empty;
    private string _statusText = "更改后点击保存";

    public SettingsViewModel(SysMgrServices services) : this(services.Config) { }

    internal SettingsViewModel(IConfigStore config, Func<string, string?, string?>? chooseCacheDirectory = null)
    {
        _config = config;
        _chooseCacheDirectory = chooseCacheDirectory ?? ChooseCacheDirectory;
        SaveCommand = new AsyncRelayCommand(_ => SaveAsync(), _ => !IsBusy);
        BrowsePipCacheCommand = new RelayCommand(_ => BrowseCache("pip", () => PipCachePath, path => PipCachePath = path), _ => !IsBusy);
        BrowseNpmCacheCommand = new RelayCommand(_ => BrowseCache("npm", () => NpmCachePath, path => NpmCachePath = path), _ => !IsBusy);
        BrowseNpmLogsCommand = new RelayCommand(_ => BrowseCache("npm 日志", () => NpmLogsPath, path => NpmLogsPath = path), _ => !IsBusy);
        BrowseNuGetPackagesCommand = new RelayCommand(_ => BrowseCache("NuGet 全局包", () => NuGetPackagesPath, path => NuGetPackagesPath = path), _ => !IsBusy);
        BrowseNuGetHttpCacheCommand = new RelayCommand(_ => BrowseCache("NuGet HTTP", () => NuGetHttpCachePath, path => NuGetHttpCachePath = path), _ => !IsBusy);
        BrowseNuGetPluginsCacheCommand = new RelayCommand(_ => BrowseCache("NuGet 插件", () => NuGetPluginsCachePath, path => NuGetPluginsCachePath = path), _ => !IsBusy);
    }

    public int LargeFileThresholdMb
    {
        get => _largeFileThresholdMb;
        set => Set(ref _largeFileThresholdMb, value);
    }

    public int RollbackRetentionDays
    {
        get => _rollbackRetentionDays;
        set => Set(ref _rollbackRetentionDays, value);
    }

    public bool TelemetryEnabled
    {
        get => _telemetryEnabled;
        set => Set(ref _telemetryEnabled, value);
    }

    public string ExcludePaths
    {
        get => _excludePaths;
        set => Set(ref _excludePaths, value);
    }

    public string BrowserLocationsText { get => _browserLocationsText; set => Set(ref _browserLocationsText, value); }
    public string PipCachePath { get => _pipCachePath; set => Set(ref _pipCachePath, value); }
    public string NpmCachePath { get => _npmCachePath; set => Set(ref _npmCachePath, value); }
    public string NpmLogsPath { get => _npmLogsPath; set => Set(ref _npmLogsPath, value); }
    public string NuGetPackagesPath { get => _nuGetPackagesPath; set => Set(ref _nuGetPackagesPath, value); }
    public string NuGetHttpCachePath { get => _nuGetHttpCachePath; set => Set(ref _nuGetHttpCachePath, value); }
    public string NuGetPluginsCachePath { get => _nuGetPluginsCachePath; set => Set(ref _nuGetPluginsCachePath, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public AsyncRelayCommand SaveCommand { get; }
    public RelayCommand BrowsePipCacheCommand { get; }
    public RelayCommand BrowseNpmCacheCommand { get; }
    public RelayCommand BrowseNpmLogsCommand { get; }
    public RelayCommand BrowseNuGetPackagesCommand { get; }
    public RelayCommand BrowseNuGetHttpCacheCommand { get; }
    public RelayCommand BrowseNuGetPluginsCacheCommand { get; }
    public bool IsBusy => _isSaving || _isLoading;
    public bool CanEditSettings => !IsBusy;

    private void RefreshBusy()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanEditSettings));
        SaveCommand.RaiseCanExecuteChanged();
        BrowsePipCacheCommand.RaiseCanExecuteChanged();
        BrowseNpmCacheCommand.RaiseCanExecuteChanged();
        BrowseNpmLogsCommand.RaiseCanExecuteChanged();
        BrowseNuGetPackagesCommand.RaiseCanExecuteChanged();
        BrowseNuGetHttpCacheCommand.RaiseCanExecuteChanged();
        BrowseNuGetPluginsCacheCommand.RaiseCanExecuteChanged();
    }

    private void BrowseCache(string tool, Func<string> getPath, Action<string> setPath)
    {
        if (IsBusy) return;
        try
        {
            var selected = _chooseCacheDirectory(tool, getPath());
            if (string.IsNullOrWhiteSpace(selected)) return;
            var path = DeveloperCacheLocations.NormalizePath(selected, tool)!;
            if (IsBusy) return;
            setPath(path);
            StatusText = "已选择目录，请保存设置后重新扫描";
        }
        catch (Exception ex) { StatusText = $"选择目录失败：{ex.Message}"; }
    }

    private static string? ChooseCacheDirectory(string tool, string? current)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = $"选择 {tool} 缓存根目录", Multiselect = false };
        if (!string.IsNullOrWhiteSpace(current) && System.IO.Path.IsPathFullyQualified(current) && System.IO.Directory.Exists(current))
            dialog.InitialDirectory = current;
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    /// <summary>从配置中心加载已保存的偏好。</summary>
    public async Task LoadAsync()
    {
        if (IsBusy) return;
        _isLoading = true;
        RefreshBusy();
        StatusText = "正在加载设置…";
        try
        {
            var developerLocations = (await _config.GetAsync<DeveloperCacheLocations>("developerCacheLocations", CancellationToken.None))?.Normalize();
            var locations = await _config.GetAsync<Dictionary<JunkBrowser, string>>("browserLocations", CancellationToken.None);
            var saved = await _config.GetAsync<AppSettingsData>(Section, CancellationToken.None);
            PipCachePath = developerLocations?.PipRoot ?? string.Empty;
            NpmCachePath = developerLocations?.NpmRoot ?? string.Empty;
            NpmLogsPath = developerLocations?.NpmLogsRoot ?? string.Empty;
            NuGetPackagesPath = developerLocations?.NuGetPackagesRoot ?? string.Empty;
            NuGetHttpCachePath = developerLocations?.NuGetHttpRoot ?? string.Empty;
            NuGetPluginsCachePath = developerLocations?.NuGetPluginsRoot ?? string.Empty;
            BrowserLocationsText = locations is null ? string.Empty : string.Join("\n", locations.Select(pair => $"{pair.Key}={pair.Value}"));
            StatusText = "已加载设置，更改后点击保存";
            if (saved is null)
            {
                return;
            }

            LargeFileThresholdMb = saved.LargeFileThresholdMb;
            RollbackRetentionDays = saved.RollbackRetentionDays;
            TelemetryEnabled = saved.TelemetryEnabled;
            ExcludePaths = saved.ExcludePaths ?? string.Empty;
        }
        catch (Exception ex) { StatusText = $"设置加载失败，原文件保留：{ex.Message}"; }
        finally { _isLoading = false; RefreshBusy(); }
    }

    internal async Task SaveAsync()
    {
        if (IsBusy) return;
        _isSaving = true;
        RefreshBusy();
        StatusText = "正在保存设置…";
        try
        {
            var locations = BrowserLocationSettings.Parse(BrowserLocationsText);
            var developerLocations = new DeveloperCacheLocations(PipCachePath, NpmCachePath,
                NuGetPackagesPath, NuGetHttpCachePath, NuGetPluginsCachePath, NpmLogsRoot: NpmLogsPath).Normalize();
            var data = new AppSettingsData(
                "Dark",
                Math.Clamp(LargeFileThresholdMb, 1, 1_000_000),
                Math.Clamp(RollbackRetentionDays, 1, 3650),
                TelemetryEnabled,
                NormalizeExcludes(ExcludePaths));

            await _config.UpdateSectionsAsync(new Dictionary<string, object?>
            {
                ["developerCacheLocations"] = developerLocations,
                ["browserLocations"] = locations,
                [Section] = data
            }, CancellationToken.None);
            ExcludePaths = data.ExcludePaths;
            PipCachePath = developerLocations.PipRoot ?? string.Empty;
            NpmCachePath = developerLocations.NpmRoot ?? string.Empty;
            NpmLogsPath = developerLocations.NpmLogsRoot ?? string.Empty;
            NuGetPackagesPath = developerLocations.NuGetPackagesRoot ?? string.Empty;
            NuGetHttpCachePath = developerLocations.NuGetHttpRoot ?? string.Empty;
            NuGetPluginsCachePath = developerLocations.NuGetPluginsRoot ?? string.Empty;
            StatusText = $"已保存 · {DateTime.Now:HH:mm:ss}，缓存和浏览器路径将在下次扫描生效";
        }
        catch (Exception ex) { StatusText = $"保存失败：{ex.Message}"; }
        finally { _isSaving = false; RefreshBusy(); }
    }

    private static string NormalizeExcludes(string raw)
        => string.Join("\n", PathExclusionSettings.Parse(raw));
}
