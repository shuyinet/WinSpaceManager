using System.Collections.ObjectModel;
using SysMgr.App.Collections;
using System.ComponentModel;
using System.IO;
using System.Windows;
using SysMgr.App.Converters;
using SysMgr.Core.Queue;
using SysMgr.Modules;
using SysMgr.Modules.Migration;

namespace SysMgr.App.ViewModels;

/// <summary>
/// 大文件搬家页 ViewModel：扫描常见大文件目录 → 按分类聚合 → 勾选后搬到其他盘。
/// 搬家沿用迁移引擎（TRUST-02 预演 + OpQueue，SHA-256 校验后再删除源文件）。
/// </summary>
public sealed class MigrationViewModel : ViewModelBase
{
    private const string DestinationFolderName = "大文件搬家";

    /// <summary>会话级扫描缓存：同一会话内回到本页不重复全盘扫描。</summary>
    private static List<LargeFileEntry>? _sessionCache;
    private static DateTimeOffset? _sessionCacheScannedAt;
    private static string[] _sessionCacheExclusions = [];
    private string[] _scanExclusions = [];
    private string[] _appliedExclusions = [];
    private readonly Func<CancellationToken, Task<string[]>> _loadExclusions;

    private readonly SysMgrServices _services;
    private readonly string _scanRoot;
    private readonly Func<Task<string>> _loadDefaultDestination;
    private Task<string>? _defaultDestinationTask;
    private bool _destinationEdited;
    private readonly Func<IProgress<int>?, CancellationToken, Task<List<LargeFileEntry>>> _scan;
    private readonly Func<MigrationRequest, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>> _migrate;
    private readonly Func<IEnumerable<string>, string, CancellationToken, Task<string>> _validateDestination;
    private readonly Action<string, string, MessageBoxImage> _showMessage;
    private LargeFileScanReport? _lastScanReport;
    private CancellationTokenSource? _operationCts;
    private string _destinationPath;
    private string _statusText = "准备扫描可搬家的大文件…";
    private bool _isScanning;
    private bool _isMigrating;
    private bool _showRecords;
    private bool _hasScanned;
    private long _totalBytes;

    public MigrationViewModel(SysMgrServices services) : this(services, null) { }

    internal MigrationViewModel(SysMgrServices services, Func<IProgress<int>?, CancellationToken, Task<List<LargeFileEntry>>>? scan,
        Func<MigrationRequest, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>>? migrate = null,
        Action<string, string, MessageBoxImage>? showMessage = null,
        Func<IEnumerable<string>, string, CancellationToken, Task<string>>? validateDestination = null,
        Func<CancellationToken, Task<string[]>>? loadExclusions = null,
        Func<Task<string>>? loadDefaultDestination = null)
    {
        _services = services;
        _scanRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))
            ?? throw new IOException("无法确认系统盘位置");
        _loadExclusions = loadExclusions ?? (services is null ? _ => Task.FromResult(Array.Empty<string>())
            : token => SysMgr.Core.Config.PathExclusionSettings.LoadAsync(services.Config, token));
        _scan = scan ?? ScanWithCoverageAsync;
        _migrate = migrate ?? ((request, progress, token) => _services.Migration.EnqueueMigrationAsync(request, progress, token));
        _validateDestination = validateDestination ?? MigrationPathPolicy.ValidateSpaceRecoveryDestinationAsync;
        _showMessage = showMessage ?? ((message, title, icon) => MessageBox.Show(message, title, MessageBoxButton.OK, icon));
        _destinationPath = string.Empty;
        _loadDefaultDestination = loadDefaultDestination ?? (() => Task.Run(() => BuildDefaultDestination(_scanRoot)));

        ScanCommand = new AsyncRelayCommand(_ => ScanAsync(), _ => !IsBusy);
        CancelCommand = new RelayCommand(_ => CancelOperation(), _ => IsBusy && _operationCts is { IsCancellationRequested: false });
        MigrateCommand = new AsyncRelayCommand(_ => MigrateSelectedAsync(), _ => !IsBusy && HasDestination && SelectedCount > 0);
        MigrateSingleCommand = new AsyncRelayCommand(
            p => MigrateSingleAsync(p as LargeFileItemViewModel),
            p => !IsBusy && HasDestination && p is LargeFileItemViewModel);
        ToggleRecordsCommand = new RelayCommand(_ => ShowRecords = !ShowRecords);
        CopyPathCommand = new RelayCommand(value =>
        {
            if (value is not string path || string.IsNullOrWhiteSpace(path)) return;
            try { Clipboard.SetText(path); }
            catch (System.Runtime.InteropServices.ExternalException)
            { StatusText = "剪贴板暂时不可用，请稍后重试复制路径"; }
        });
    }

    public ObservableCollection<LargeFileGroupViewModel> Groups { get; } = new();
    public ObservableCollection<MigrationRecordViewModel> Records { get; } = new();

    public AsyncRelayCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncRelayCommand MigrateCommand { get; }
    public AsyncRelayCommand MigrateSingleCommand { get; }
    public RelayCommand ToggleRecordsCommand { get; }
    public RelayCommand CopyPathCommand { get; }

    public bool IsBusy => _isScanning || _isMigrating;
    public bool CanEditSelection => !IsBusy;

    private void CancelOperation()
    {
        StatusText = "正在取消，请等待当前步骤及必要的恢复处理结束…";
        _operationCts?.Cancel();
        CancelCommand.RaiseCanExecuteChanged();
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (Set(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanEditSelection));
                RefreshCommands();
            }
        }
    }

    public bool IsMigrating
    {
        get => _isMigrating;
        private set
        {
            if (Set(ref _isMigrating, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanEditSelection));
                RefreshCommands();
            }
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    private string _executionDetails = string.Empty;
    public string ExecutionDetails
    {
        get => _executionDetails;
        private set
        {
            if (Set(ref _executionDetails, value)) OnPropertyChanged(nameof(HasExecutionDetails));
        }
    }
    public bool HasExecutionDetails => ExecutionDetails.Length > 0;
    private string _scanCoverageDetails = string.Empty;
    public string ScanCoverageDetails
    {
        get => _scanCoverageDetails;
        private set
        {
            if (Set(ref _scanCoverageDetails, value)) OnPropertyChanged(nameof(HasScanCoverageDetails));
        }
    }
    public bool HasScanCoverageDetails => ScanCoverageDetails.Length > 0;

    public string DestinationPath
    {
        get => _destinationPath;
        set
        {
            if (!IsBusy) _destinationEdited = true;
            if (!IsBusy && Set(ref _destinationPath, value))
            {
                OnPropertyChanged(nameof(DestinationDisplayText));
                OnPropertyChanged(nameof(HasDestination));
                MigrateCommand.RaiseCanExecuteChanged();
                MigrateSingleCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public bool HasDestination => !string.IsNullOrWhiteSpace(DestinationPath);
    public string DestinationDisplayText => !HasDestination
        ? "请先选择其他卷的目标位置" : DestinationPath;

    public bool ShowRecords { get => _showRecords; private set => Set(ref _showRecords, value); }

    public bool HasScanned { get => _hasScanned; private set => Set(ref _hasScanned, value); }

    public bool HasResults => Groups.Count > 0;

    public long TotalBytes { get => _totalBytes; private set { if (Set(ref _totalBytes, value)) OnPropertyChanged(nameof(TotalText)); } }

    public string TotalText => BytesFormatter.Format(TotalBytes) ?? "0 B";

    public int SelectedCount => Groups.Sum(g => g.Items.Count(i => i.IsSelected));

    public long SelectedBytes => Groups.Sum(g => g.Items.Where(i => i.IsSelected).Sum(i => i.SizeBytes));

    public string SelectedText => BytesFormatter.Format(SelectedBytes) ?? "0 B";

    /// <summary>页面首次进入时调用：命中会话缓存则直接展示，否则扫描。</summary>
    public async Task EnsureLoadedAsync()
    {
        if (IsBusy)
        {
            return;
        }
        var recommendation = !_destinationEdited ? (_defaultDestinationTask ??= ReadDefaultDestinationAsync()) : null;
        await LoadResultsAsync();
        if (recommendation is not null)
        {
            var destination = await recommendation;
            if (!_destinationEdited && !IsBusy) DestinationPath = destination;
        }
    }

    private async Task<string> ReadDefaultDestinationAsync()
    {
        try { return await _loadDefaultDestination(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return string.Empty; }
    }

    private async Task LoadResultsAsync()
    {
        string[] exclusions;
        try { exclusions = await _loadExclusions(CancellationToken.None); }
        catch (Exception error) { StatusText = $"无法读取排除设置：{error.Message}；请检查设置后重新扫描"; return; }
        if (IsBusy) return;
        if (HasScanned && exclusions.SequenceEqual(_appliedExclusions, StringComparer.OrdinalIgnoreCase)) return;

        if (_sessionCache is { } cached && exclusions.SequenceEqual(_sessionCacheExclusions, StringComparer.OrdinalIgnoreCase))
        {
            _appliedExclusions = exclusions.ToArray();
            ApplyEntries(cached);
            StatusText = cached.Count == 0
                ? "上次扫描未发现 50MB 以上的大文件；可重新扫描更新"
                : $"已加载上次扫描的 {cached.Count} 个大文件，逻辑大小 {TotalText}；可重新扫描更新";
            if (_sessionCacheScannedAt is { } scannedAt)
                StatusText += $"（扫描时间：{scannedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}）";
            return;
        }

        await ScanAsync();
    }

    public async Task ScanAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _operationCts = cancellation;
        IsScanning = true;

        try
        {
            _scanExclusions = await _loadExclusions(cancellation.Token);
            var progress = new Progress<int>(n =>
            {
                if (ReferenceEquals(_operationCts, cancellation) && !cancellation.IsCancellationRequested)
                    StatusText = $"正在扫描系统盘 {_scanRoot}… 已检查 {n} 个文件";
            });
            var entries = await _scan(progress, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            entries = entries.ToList();
            _sessionCache = _lastScanReport is { UnreadableCount: > 0 } ? null : entries;
            _sessionCacheScannedAt = _sessionCache is null ? null : DateTimeOffset.Now;
            _sessionCacheExclusions = _scanExclusions.ToArray();
            _appliedExclusions = _scanExclusions.ToArray();
            ApplyEntries(entries);

            ScanCoverageDetails = _lastScanReport is { UnreadableCount: > 0 } coverage
                ? $"{coverage.UnreadableCount} 处无法读取；以下为记录的路径样本，并非全部遗漏位置。"
                    + Environment.NewLine + string.Join(Environment.NewLine, coverage.Samples)
                : string.Empty;
            StatusText = DescribeScanResult(entries.Count, TotalText, _lastScanReport);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = HasScanned ? "扫描已取消，保留上一次扫描结果" : "扫描已取消，请重新扫描";
        }
        catch (Exception ex)
        {
            StatusText = $"扫描失败：{ex.Message}" + (HasScanned ? "；保留上一次扫描结果及选择" : string.Empty);
        }
        finally
        {
            _operationCts = null;
            cancellation.Dispose();
            IsScanning = false;
        }
    }

    private async Task<List<LargeFileEntry>> ScanWithCoverageAsync(IProgress<int>? progress, CancellationToken ct)
    {
        var report = await new LargeFileScanner().ScanWithReportAsync(_scanRoot, LargeFileScanner.DefaultMinSizeBytes, progress, ct, _scanExclusions);
        _lastScanReport = report;
        return report.Entries;
    }

    internal static string DescribeScanResult(int count, string size, LargeFileScanReport? report)
    {
        if (report is { UnreadableCount: > 0 })
            return $"扫描不完整，已发现 {count} 个大文件（逻辑大小 {size}）；{report.UnreadableCount} 处无法读取。"
                + string.Join("；", report.Samples.Take(3));
        return count == 0 ? "所选范围未发现 50MB 以上的大文件"
            : $"扫描完成，共发现 {count} 个大文件，逻辑大小 {size}";
    }

    private void ApplyEntries(IReadOnlyList<LargeFileEntry> entries)
    {
        foreach (var oldGroup in Groups)
        {
            oldGroup.BatchSelectionChanged -= OnSelectionChanged;
            foreach (var item in oldGroup.Items) item.PropertyChanged -= OnItemPropertyChanged;
        }
        Groups.Clear();

        var order = new[]
        {
            LargeFileCategory.Installer,
            LargeFileCategory.Archive,
            LargeFileCategory.Log,
            LargeFileCategory.Video,
            LargeFileCategory.Image,
            LargeFileCategory.Other
        };
        var titles = new Dictionary<LargeFileCategory, string>
        {
            [LargeFileCategory.Installer] = "可执行文件与安装包",
            [LargeFileCategory.Archive] = "压缩包",
            [LargeFileCategory.Log] = "日志、转储与备份",
            [LargeFileCategory.Video] = "视频",
            [LargeFileCategory.Image] = "镜像与虚拟磁盘",
            [LargeFileCategory.Other] = "其他大文件"
        };

        foreach (var category in order)
        {
            var groupEntries = entries.Where(e => e.Category == category).ToList();
            if (groupEntries.Count == 0)
            {
                continue;
            }

            var group = new LargeFileGroupViewModel(titles[category], groupEntries);
            group.BatchSelectionChanged += OnSelectionChanged;
            foreach (var item in group.Items)
            {
                item.PropertyChanged += OnItemPropertyChanged;
            }
            Groups.Add(group);
        }

        TotalBytes = entries.Sum(e => e.SizeBytes);
        HasScanned = true;
        OnPropertyChanged(nameof(HasResults));
        OnSelectionChanged();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LargeFileItemViewModel.IsSelected))
        {
            return;
        }

        if (sender is LargeFileItemViewModel item)
        {
            if (item.Group.IsUpdatingSelection) return;
            item.Group.NotifySelectionChanged();
        }
        OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedBytes));
        OnPropertyChanged(nameof(SelectedText));
        MigrateCommand.RaiseCanExecuteChanged();
    }

    private void RefreshCommands()
    {
        CancelCommand.RaiseCanExecuteChanged();
        ScanCommand.RaiseCanExecuteChanged();
        MigrateCommand.RaiseCanExecuteChanged();
        MigrateSingleCommand.RaiseCanExecuteChanged();
    }

    private Task MigrateSelectedAsync()
    {
        var selected = Groups
            .SelectMany(g => g.Items)
            .Where(i => i.IsSelected)
            .ToList();

        if (selected.Count == 0)
        {
            StatusText = "请先勾选要搬家的文件";
            return Task.CompletedTask;
        }

        return MigrateItemsAsync(selected);
    }

    private Task MigrateSingleAsync(LargeFileItemViewModel? item)
        => item is null ? Task.CompletedTask : MigrateItemsAsync(new[] { item });

    internal async Task MigrateItemsAsync(IReadOnlyList<LargeFileItemViewModel> items)
    {
        if (IsBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(DestinationPath))
        {
            StatusText = "请先选择搬家的目标位置";
            return;
        }

        var destination = DestinationPath;
        items = items.ToArray();
        var finished = false;
        var cancellation = new CancellationTokenSource();
        _operationCts = cancellation;
        IsMigrating = true;
        ExecutionDetails = string.Empty;
        var sizeText = BytesFormatter.Format(items.Sum(i => i.SizeBytes)) ?? "0 B";
        StatusText = $"正在搬家 {items.Count} 个文件（{sizeText}）…";

        try
        {
            StatusText = "正在复核排除设置…";
            var exclusions = await _loadExclusions(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            var excluded = items.Where(item => exclusions.Any(path => IsUnderExcludedPath(item.Path, path))).ToArray();
            if (excluded.Length > 0)
            {
                StatusText = $"未提交搬家：{excluded.Length} 个文件已在排除范围中；请重新扫描或调整设置";
                ExecutionDetails = string.Join(Environment.NewLine, excluded.Select(item => item.Path));
                return;
            }
            StatusText = "正在确认目标磁盘…";
            try { destination = await _validateDestination(items.Select(item => item.Path), destination, cancellation.Token); }
            catch (ArgumentException ex) { StatusText = ex.Message; return; }
            cancellation.Token.ThrowIfCancellationRequested();
            var request = new MigrationRequest(
                Guid.NewGuid(),
                MigrationKind.File,
                items.Select(i => i.Path).ToList(),
                destination,
                CreateJunction: false,
                DeleteSourceAfterVerify: true);

            var progress = new Progress<OperationProgress>(p =>
            {
                if (!finished && ReferenceEquals(_operationCts, cancellation) && !cancellation.IsCancellationRequested)
                    StatusText = $"搬家进行中：{OperationProgressPresentation.Format(p)}";
            });

            var result = await _migrate(
                request, progress, cancellation.Token);
            finished = true;

            ExecutionDetails = OperationResultPresentation.Details(result);
            if (!result.Success)
            {
                StatusText = OperationResultPresentation.Failure(result, "搬家", cancellation.IsCancellationRequested);
                if (cancellation.IsCancellationRequested || result.RequiresManualRecovery)
                {
                    return;
                }
                _showMessage(
                    $"搬家未完成：{result.Error ?? "未知原因"}\n\n请查看执行和回滚结果；如有冲突，请保留现有文件并按恢复报告处理。",
                    "大文件搬家", MessageBoxImage.Warning);
                return;
            }

            RemoveItems(items);
            Records.Insert(0, new MigrationRecordViewModel(
                DateTime.Now, items.Count, sizeText, destination));

            StatusText = $"搬家完成：{items.Count} 个文件（{sizeText}）已搬到 {destination}"
                + OperationResultPresentation.WarningSuffix(result.Warnings);
            _showMessage(
                $"已搬走 {items.Count} 个文件，源文件逻辑大小共 {sizeText}。\n目标位置：{destination}",
                "搬家完成", MessageBoxImage.Information);
        }
        catch (OperationCanceledException ex) when (cancellation.IsCancellationRequested)
        {
            finished = true;
            ExecutionDetails = ex.Message;
            StatusText = "搬家已取消，请查看执行状态；可重新扫描确认文件位置";
        }
        catch (Exception ex)
        {
            finished = true;
            ExecutionDetails = ex.Message;
            StatusText = $"搬家异常：{ex.Message}";
            _showMessage($"搬家失败：{ex.Message}", "大文件搬家", MessageBoxImage.Error);
        }
        finally
        {
            finished = true;
            _operationCts = null;
            cancellation.Dispose();
            IsMigrating = false;
        }
    }

    private static bool IsUnderExcludedPath(string candidate, string excluded)
    {
        var fullPath = Path.GetFullPath(candidate);
        var root = Path.GetFullPath(excluded).TrimEnd(Path.DirectorySeparatorChar);
        return fullPath.Equals(root, StringComparison.OrdinalIgnoreCase)
            || (fullPath.Length > root.Length && fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && fullPath[root.Length] == Path.DirectorySeparatorChar);
    }

    private void RemoveItems(IReadOnlyList<LargeFileItemViewModel> migrated)
    {
        var paths = migrated.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _sessionCache = _sessionCache?.Where(e => !paths.Contains(e.Path)).ToList();

        foreach (var group in Groups.ToList())
        {
            var removed = group.Items.Where(i => paths.Contains(i.Path)).ToArray();
            if (removed.Length == 0) continue;
            foreach (var item in removed)
            {
                item.PropertyChanged -= OnItemPropertyChanged;
            }
            group.Items.ReplaceAll(group.Items.Where(item => !paths.Contains(item.Path)).ToArray());

            group.NotifyItemsChanged();
            if (group.Items.Count == 0)
            {
                Groups.Remove(group);
            }
        }

        TotalBytes = Groups.SelectMany(g => g.Items).Sum(i => i.SizeBytes);
        OnPropertyChanged(nameof(HasResults));
        OnSelectionChanged();
    }

    private static string BuildDefaultDestination(string sourceRoot)
        => MigrationDestinationDefaults.Build(sourceRoot, DestinationFolderName);

    internal static string ChooseDefaultDestination(string sourceRoot, IEnumerable<(string Root, long AvailableBytes)> candidates,
        Func<string, string?> volumeRoot)
        => MigrationDestinationDefaults.Choose(sourceRoot, candidates, volumeRoot, DestinationFolderName);
}
/// <summary>大文件行。</summary>
public sealed class LargeFileItemViewModel : ViewModelBase
{
    private bool _isSelected;

    public LargeFileItemViewModel(LargeFileEntry entry, LargeFileGroupViewModel group)
    {
        Path = entry.Path;
        Name = entry.Name;
        SizeBytes = entry.SizeBytes;
        Folder = System.IO.Path.GetDirectoryName(entry.Path) ?? string.Empty;
        SizeText = BytesFormatter.Format(entry.SizeBytes) ?? string.Empty;
        Group = group;
    }

    public string Path { get; }
    public string Name { get; }
    public string Folder { get; }
    public long SizeBytes { get; }
    public string SizeText { get; }
    public LargeFileGroupViewModel Group { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

/// <summary>按分类聚合的分组（可折叠、可整组勾选）。</summary>
public sealed class LargeFileGroupViewModel : ViewModelBase
{
    private bool _isExpanded = true;
    private bool _suppressSync;
    internal bool IsUpdatingSelection => _suppressSync;
    internal event Action? BatchSelectionChanged;

    internal LargeFileGroupViewModel(string title, IEnumerable<LargeFileEntry> entries)
    {
        Title = title;
        Items = new BulkObservableCollection<LargeFileItemViewModel>();
        Items.ReplaceAll(entries.Select(e => new LargeFileItemViewModel(e, this)));
        ToggleCommand = new RelayCommand(_ => IsExpanded = !IsExpanded);
    }

    public RelayCommand ToggleCommand { get; }

    public string Title { get; }
    public BulkObservableCollection<LargeFileItemViewModel> Items { get; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ChevronGlyph));
            }
        }
    }

    public string ChevronGlyph => IsExpanded ? "\uE70D" : "\uE76C";

    public long TotalBytes => Items.Sum(i => i.SizeBytes);
    public string TotalText => BytesFormatter.Format(TotalBytes) ?? "0 B";
    public string CountText => $"{Items.Count} 项";

    public bool IsAllSelected
    {
        get => Items.Count > 0 && Items.All(i => i.IsSelected);
        set
        {
            if (_suppressSync)
            {
                return;
            }

            _suppressSync = true;
            try
            {
                foreach (var item in Items) item.IsSelected = value;
            }
            finally { _suppressSync = false; }
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectionState));
            BatchSelectionChanged?.Invoke();
        }
    }

    public bool? SelectionState
    {
        get => IsAllSelected ? true : Items.Any(item => item.IsSelected) ? null : false;
        set { if (value is { } selected) IsAllSelected = selected; }
    }

    internal void NotifySelectionChanged()
    {
        if (!_suppressSync)
        {
            OnPropertyChanged(nameof(IsAllSelected));
            OnPropertyChanged(nameof(SelectionState));
        }
    }

    internal void NotifyItemsChanged()
    {
        OnPropertyChanged(nameof(TotalBytes));
        OnPropertyChanged(nameof(TotalText));
        OnPropertyChanged(nameof(CountText));
        NotifySelectionChanged();
    }
}

/// <summary>搬家记录（本次运行内）。</summary>
public sealed record MigrationRecordViewModel(
    DateTime Time,
    int FileCount,
    string SizeText,
    string Destination)
{
    public string TimeText => Time.ToString("HH:mm:ss");
    public string Summary => $"{FileCount} 个文件 · {SizeText}";
}
