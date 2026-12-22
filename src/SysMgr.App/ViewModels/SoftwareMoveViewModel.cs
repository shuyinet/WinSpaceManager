using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;
using SysMgr.App.Converters;
using SysMgr.App.Collections;
using SysMgr.Core.Queue;
using SysMgr.Modules;
using SysMgr.Modules.Migration;
using SysMgr.Modules.Uninstall;

namespace SysMgr.App.ViewModels;

/// <summary>
/// 软件搬家页 ViewModel：扫描 C 盘已安装软件 → 勾选 → 整体搬到其他盘。
/// 搬家沿用迁移引擎（Folder 模式 + CreateJunction）：
/// 复制 → SHA-256 校验 → 删除源目录 → 在原位置创建目录联接，软件仍可按原路径启动。
/// 执行失败时尝试回滚；冲突通过恢复报告提示处理。
/// </summary>
public sealed class SoftwareMoveViewModel : ViewModelBase
{
    private const string DestinationFolderName = "软件搬家";

    /// <summary>会话级扫描缓存：同一会话内回到本页不重复扫描与统计体积。</summary>
    private static List<SoftwareMoveEntry>? _sessionCache;
    private static string[] _sessionCacheExclusions = [];
    private string[] _appliedExclusions = [];
    private readonly Func<CancellationToken, Task<string[]>> _loadExclusions;

    private readonly SysMgrServices _services;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _moveCts;
    private readonly Func<MigrationRequest, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>> _enqueue;
    private readonly Func<string, CancellationToken, Task<bool>> _checkRunning;
    private readonly Func<IProgress<ScanProgress>?, CancellationToken, IAsyncEnumerable<UninstallItem>> _inventory;
    private readonly Func<UninstallItem, bool> _isMovable;
    private readonly Func<Task<string>> _loadDefaultDestination;
    private Task<string>? _defaultDestinationTask;
    private bool _destinationEdited;
    private string _destinationPath;
    private string _statusText = "准备扫描可搬家的软件…";
    private string _filter = string.Empty;
    private bool _isScanning;
    private bool _isMoving;
    private bool _showRecords;
    private bool _hasScanned;

    public SoftwareMoveViewModel(SysMgrServices services) : this(services, null, null) { }

    internal SoftwareMoveViewModel(SysMgrServices services,
        Func<MigrationRequest, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>>? enqueue,
        Func<string, CancellationToken, Task<bool>>? checkRunning,
        Func<IProgress<ScanProgress>?, CancellationToken, IAsyncEnumerable<UninstallItem>>? inventory = null,
        Func<CancellationToken, Task<string[]>>? loadExclusions = null,
        Func<UninstallItem, bool>? isMovable = null,
        Func<Task<string>>? loadDefaultDestination = null)
    {
        _services = services;
        _isMovable = isMovable ?? IsMovable;
        _loadExclusions = loadExclusions ?? (services is null ? _ => Task.FromResult(Array.Empty<string>())
            : token => SysMgr.Core.Config.PathExclusionSettings.LoadAsync(services.Config, token));
        _enqueue = enqueue ?? ((request, progress, ct) => _services.Migration.EnqueueMigrationAsync(request, progress, ct));
        _checkRunning = checkRunning ?? ((path, ct) => Task.Run(() => IsRunningUnder(path), ct));
        _inventory = inventory ?? ((progress, ct) => _services.Uninstall.ScanInstalledAsync(progress, ct, measureMissingSizes: false));
        _destinationPath = string.Empty;
        _loadDefaultDestination = loadDefaultDestination ?? (() => Task.Run(BuildDefaultDestination));
        Items.CollectionChanged += (_, _) => { _totalSummary = null; _selectedSummary = null; };

        ItemsView = CollectionViewSource.GetDefaultView(Items);
        ItemsView.Filter = MatchesFilter;

        ScanCommand = new AsyncRelayCommand(_ => ScanAsync(), _ => !IsBusy);
        CancelScanCommand = new RelayCommand(_ =>
        {
            StatusText = "正在取消扫描…";
            _scanCts?.Cancel();
            CancelScanCommand!.RaiseCanExecuteChanged();
        }, _ => IsScanning && _scanCts is { IsCancellationRequested: false });
        CancelMoveCommand = new RelayCommand(_ =>
        {
            StatusText = "正在取消，请等待当前软件的执行及恢复处理结束…";
            _moveCts?.Cancel();
            CancelMoveCommand!.RaiseCanExecuteChanged();
        }, _ => IsMoving && _moveCts is { IsCancellationRequested: false });
        MoveCommand = new AsyncRelayCommand(_ => MoveSelectedAsync(), _ => !IsBusy && HasDestination && SelectedCount > 0);
        MoveSingleCommand = new AsyncRelayCommand(
            p => MoveSingleAsync(p as SoftwareMoveItemViewModel),
            p => !IsBusy && HasDestination && p is SoftwareMoveItemViewModel);
        ToggleRecordsCommand = new RelayCommand(_ => ShowRecords = !ShowRecords);
    }

    public BulkObservableCollection<SoftwareMoveItemViewModel> Items { get; } = new();
    public ObservableCollection<SoftwareMoveRecordViewModel> Records { get; } = new();

    /// <summary>过滤后的列表视图（支持搜索与点列头排序）。</summary>
    public ICollectionView ItemsView { get; }

    public AsyncRelayCommand ScanCommand { get; }
    public RelayCommand CancelScanCommand { get; }
    public RelayCommand CancelMoveCommand { get; }
    public AsyncRelayCommand MoveCommand { get; }
    public AsyncRelayCommand MoveSingleCommand { get; }
    public RelayCommand ToggleRecordsCommand { get; }

    public bool IsBusy => _isScanning || _isMoving;
    public bool CanEditSelection => !IsBusy;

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

    public bool IsMoving
    {
        get => _isMoving;
        private set
        {
            if (Set(ref _isMoving, value))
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

    public string DestinationPath
    {
        get => _destinationPath;
        set
        {
            if (!IsBusy) _destinationEdited = true;
            if (!IsBusy && Set(ref _destinationPath, value))
            {
                OnPropertyChanged(nameof(HasDestination));
                OnPropertyChanged(nameof(DestinationDisplayText));
                MoveCommand.RaiseCanExecuteChanged();
                MoveSingleCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public bool HasDestination => !string.IsNullOrWhiteSpace(DestinationPath);
    public string DestinationDisplayText => HasDestination ? DestinationPath : "请先选择其他卷的目标位置";

    public string Filter
    {
        get => _filter;
        set
        {
            if (Set(ref _filter, value))
            {
                ItemsView.Refresh();
            }
        }
    }

    public bool ShowRecords { get => _showRecords; private set => Set(ref _showRecords, value); }

    public bool HasScanned { get => _hasScanned; private set => Set(ref _hasScanned, value); }

    public bool HasItems => Items.Count > 0;

    public bool IsEmpty => Items.Count == 0;

    private FolderMigrationSelection.SizeSummary? _totalSummary;
    private FolderMigrationSelection.SizeSummary? _selectedSummary;
    private FolderMigrationSelection.SizeSummary TotalSummary => _totalSummary ??= FolderMigrationSelection.Summarize(
        Items.Select(item => (item.InstallPath, item.SizeBytes, item.MeasurementComplete)));
    private FolderMigrationSelection.SizeSummary SelectedSummary => _selectedSummary ??= FolderMigrationSelection.Summarize(
        Items.Where(item => item.IsSelected).Select(item => (item.InstallPath, item.SizeBytes, item.MeasurementComplete)));
    public long TotalBytes => TotalSummary.Bytes;

    /// <summary>页头文案：「发现可搬家软件共 12 款 · 6.32 GB」。</summary>
    public string HeaderText => Items.Count == 0
        ? "发现可搬家软件"
        : $"发现可搬家软件共 {Items.Count} 款 · {(TotalSummary.IsLowerBound ? "至少 " : "")}{BytesFormatter.Format(TotalBytes) ?? "0 B"}"
            + (TotalSummary.HasOverlappingPaths ? "（安装目录重叠，容量已去重估算）" : string.Empty);

    public int SelectedCount => Items.Count(i => i.IsSelected);

    public long SelectedBytes => SelectedSummary.Bytes;

    public string SelectedText => (SelectedSummary.IsLowerBound ? "至少 " : "") + BytesFormatter.Format(SelectedBytes)
        + (SelectedSummary.HasOverlappingPaths ? "（安装目录重叠，请只选择一个范围）" : string.Empty);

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
                ? "上次扫描未发现可以搬家的软件；可重新扫描更新"
                : $"已加载上次扫描的 {cached.Count} 款软件；可重新扫描更新";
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
        _scanCts = cancellation;
        IsScanning = true;
        var stage = 0;
        var lastInventoryCount = -1;

        try
        {
            var exclusions = await _loadExclusions(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            StatusText = "正在扫描已安装软件…";
            var progress = new Progress<ScanProgress>(p =>
            {
                if (stage == 0 && ReferenceEquals(_scanCts, cancellation) && !cancellation.IsCancellationRequested
                    && p.ScannedCount > lastInventoryCount)
                {
                    lastInventoryCount = p.ScannedCount;
                    StatusText = $"正在扫描已安装软件… 已发现 {p.ScannedCount} 项";
                }
            });

            var inventory = new List<UninstallItem>();
            await foreach (var item in _inventory(progress, cancellation.Token))
            {
                cancellation.Token.ThrowIfCancellationRequested();
                inventory.Add(item);
            }

            stage = 1;
            StatusText = $"正在复核 {inventory.Count} 项软件的安装位置…";
            // 注册表里的 EstimatedSize 经常缺失或不准，这里按安装目录实测；
            // 多个安装目录并行统计，避免逐个等待拖慢扫描
            var candidates = await Task.Run(() => inventory.Where(item =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    return _isMovable(item) && !IsExcludedInstallDirectory(item.InstallLocation!.Trim().Trim('"'), exclusions);
                }).GroupBy(item => Path.GetFullPath(item.InstallLocation!.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First() with
                {
                    DisplayName = string.Join(" / ", group.Select(item => item.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase)),
                    InstallLocation = group.Key
                }).ToList(), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            stage = 2;
            var total = candidates.Count;
            var entries = new SoftwareMoveEntry?[total];
            var measured = 0;
            var lastMeasured = -1;
            IProgress<int> sizeProgress = new Progress<int>(n =>
            {
                if (stage == 2 && ReferenceEquals(_scanCts, cancellation) && !cancellation.IsCancellationRequested && n > lastMeasured)
                {
                    lastMeasured = n;
                    StatusText = $"正在统计安装体积（{n}/{total}）…";
                }
            });

            await Parallel.ForEachAsync(
                Enumerable.Range(0, total),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation.Token },
                async (i, token) =>
                {
                    var item = candidates[i];
                    var folder = item.InstallLocation!.Trim().Trim('"');
                    var measurement = await Task.Run(() => FolderSizeEstimate.Measure(folder, token), token);
                    entries[i] = new SoftwareMoveEntry(
                        item.DisplayName,
                        item.Publisher,
                        item.DisplayVersion,
                        folder,
                        measurement.Bytes,
                        item.IconPath,
                        measurement.Complete);
                    sizeProgress.Report(Interlocked.Increment(ref measured));
                });

            stage = 3;
            var result = entries.Where(e => e is not null).Select(e => e!).ToList();
            result.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
            cancellation.Token.ThrowIfCancellationRequested();
            _sessionCache = result;
            _sessionCacheExclusions = exclusions.ToArray();
            _appliedExclusions = exclusions.ToArray();
            ApplyEntries(result);
            StatusText = result.Count == 0
                ? "没有发现可以搬家的软件"
                : $"扫描完成，共 {result.Count} 款软件可搬家，已计量 {(result.Any(item => !item.MeasurementComplete) ? "至少 " : "")}{BytesFormatter.Format(TotalBytes) ?? "0 B"}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = HasScanned ? "扫描已取消，保留上次结果" : "扫描已取消";
        }
        catch (Exception ex)
        {
            StatusText = $"扫描失败：{ex.Message}" + (HasScanned ? "；保留上次结果及选择" : string.Empty);
        }
        finally
        {
            _scanCts = null;
            cancellation.Dispose();
            IsScanning = false;
        }
    }

    internal void ApplyEntries(IReadOnlyList<SoftwareMoveEntry> entries)
    {
        var replacement = entries.Select(entry => new SoftwareMoveItemViewModel(entry)).ToArray();
        foreach (var item in Items) item.PropertyChanged -= OnItemPropertyChanged;
        foreach (var item in replacement)
        {
            item.PropertyChanged += OnItemPropertyChanged;
        }
        Items.ReplaceAll(replacement);

        HasScanned = true;
        NotifyListChanged();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SoftwareMoveItemViewModel.IsSelected))
        {
            OnSelectionChanged();
        }
    }

    private void NotifyListChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(TotalBytes));
        OnPropertyChanged(nameof(HeaderText));
        OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        _selectedSummary = null;
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedBytes));
        OnPropertyChanged(nameof(SelectedText));
        MoveCommand.RaiseCanExecuteChanged();
    }

    private void RefreshCommands()
    {
        CancelMoveCommand.RaiseCanExecuteChanged();
        ScanCommand.RaiseCanExecuteChanged();
        CancelScanCommand.RaiseCanExecuteChanged();
        MoveCommand.RaiseCanExecuteChanged();
        MoveSingleCommand.RaiseCanExecuteChanged();
    }

    private bool MatchesFilter(object obj)
        => obj is SoftwareMoveItemViewModel item
           && (string.IsNullOrWhiteSpace(Filter)
               || item.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)
               || (item.Publisher?.Contains(Filter, StringComparison.OrdinalIgnoreCase) ?? false)
               || item.InstallPath.Contains(Filter, StringComparison.OrdinalIgnoreCase));

    private Task MoveSelectedAsync()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            StatusText = "请先勾选要搬家的软件";
            return Task.CompletedTask;
        }

        return MoveAsync(selected);
    }

    private Task MoveSingleAsync(SoftwareMoveItemViewModel? item)
        => item is null ? Task.CompletedTask : MoveAsync(new[] { item });

    internal async Task MoveAsync(IReadOnlyList<SoftwareMoveItemViewModel> targets)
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

        targets = targets.ToArray();
        try { FolderMigrationSelection.ValidateNoOverlaps(targets.Select(item => item.InstallPath)); }
        catch (ArgumentException ex) { StatusText = ex.Message; return; }
        var destinationRoot = DestinationPath;
        var cancellation = new CancellationTokenSource();
        _moveCts = cancellation;
        IsMoving = true;
        ExecutionDetails = string.Empty;
        var details = new List<string>();
        var total = targets.Count;
        var moved = new List<SoftwareMoveItemViewModel>();
        var executionWarnings = new List<string>();
        long freedBytes = 0;

        try
        {
            StatusText = "正在复核整批软件的排除设置…";
            string[] exclusions;
            try { exclusions = await _loadExclusions(cancellation.Token); }
            catch (Exception error) when (error is not OperationCanceledException)
            { ExecutionDetails = error.Message; StatusText = $"未提交搬家，无法读取排除设置：{error.Message}"; return; }
            cancellation.Token.ThrowIfCancellationRequested();
            var excluded = targets.Where(item => IsExcludedInstallDirectory(item.InstallPath, exclusions)).ToArray();
            if (excluded.Length > 0)
            {
                ExecutionDetails = string.Join(Environment.NewLine, excluded.Select(item => item.Name + "：" + item.InstallPath));
                StatusText = $"未提交搬家：{excluded.Length} 款软件涉及排除范围，请重新扫描或调整设置。"
                    + string.Join("；", excluded.Select(item => item.Name + "：" + item.InstallPath));
                return;
            }
            StatusText = "正在确认目标磁盘…";
            try { destinationRoot = await MigrationPathPolicy.ValidateSpaceRecoveryDestinationAsync(targets.Select(item => item.InstallPath), destinationRoot, cancellation.Token); }
            catch (ArgumentException ex) { StatusText = ex.Message; return; }
            for (var i = 0; i < total; i++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var item = targets[i];
                StatusText = $"正在搬家（{i + 1}/{total}）：{item.Name}";

                if (await _checkRunning(item.InstallPath, cancellation.Token))
                {
                    StatusText = $"「{item.Name}」正在运行，搬家未开始，请退出软件后重试";
                    MessageBox.Show(
                        $"「{item.Name}」正在运行，文件被占用无法搬家。\n\n请先退出该软件后重试，已搬走的软件不受影响。",
                        "软件正在运行", MessageBoxButton.OK, MessageBoxImage.Warning);
                    break;
                }
                cancellation.Token.ThrowIfCancellationRequested();

                StatusText = $"正在选择目标目录（{i + 1}/{total}）：{item.Name}";
                var itemIndex = i;
                var folderName = await Task.Run(() => ChooseFolderName(destinationRoot, item.Name, itemIndex,
                    ct: cancellation.Token), cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                var destination = Path.Combine(destinationRoot, folderName);
                var request = new MigrationRequest(
                    Guid.NewGuid(),
                    MigrationKind.Folder,
                    new[] { item.InstallPath },
                    destination,
                    CreateJunction: true,
                    DeleteSourceAfterVerify: true);

                var finished = false;
                var progress = new Progress<OperationProgress>(p =>
                {
                    if (!finished && ReferenceEquals(_moveCts, cancellation) && !cancellation.IsCancellationRequested)
                        StatusText = $"{item.Name}：{OperationProgressPresentation.Format(p)}";
                });

                var result = await _enqueue(request, progress, cancellation.Token);
                finished = true;
                details.Add($"{item.Name}：{item.InstallPath}{Environment.NewLine}执行编号：{result.PlanId}"
                    + $"{Environment.NewLine}{(result.Success ? "执行完成" : "执行未完成")}{Environment.NewLine}"
                    + OperationResultPresentation.Details(result));
                ExecutionDetails = string.Join(Environment.NewLine + Environment.NewLine, details);
                if (result.Success && result.Warnings is not null)
                    executionWarnings.AddRange(result.Warnings.Take(Math.Max(0, 100 - executionWarnings.Count)));

                if (!result.Success)
                {
                    StatusText = OperationResultPresentation.Failure(result, $"「{item.Name}」搬家", cancellation.IsCancellationRequested);
                    if (cancellation.IsCancellationRequested || result.RequiresManualRecovery) break;
                    MessageBox.Show(
                        $"「{item.Name}」搬家未完成，请查看下方执行及回滚结果。\n\n原因：{result.Error ?? "未知原因"}",
                        "软件搬家", MessageBoxButton.OK, MessageBoxImage.Warning);
                    break;
                }

                moved.Add(item);
                freedBytes += item.SizeBytes;
                Records.Insert(0, new SoftwareMoveRecordViewModel(
                    DateTime.Now, item.Name, item.SizeText, destination));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = "批量搬家已取消，未完成项目保留在列表中";
        }
        catch (OperationCanceledException ex)
        {
            details.Add($"服务意外中止：{ex.Message}；请在历史与回滚中核对执行状态");
            ExecutionDetails = string.Join(Environment.NewLine + Environment.NewLine, details);
            StatusText = "搬家异常中止，未完成项目保留；请核对历史与恢复状态";
        }
        catch (Exception ex)
        {
            details.Add(ex.Message);
            ExecutionDetails = string.Join(Environment.NewLine + Environment.NewLine, details);
            StatusText = $"搬家异常：{ex.Message}";
            MessageBox.Show($"软件搬家失败：{ex.Message}", "软件搬家",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _moveCts = null;
            cancellation.Dispose();
            RemoveItems(moved);
            IsMoving = false;

            if (moved.Count == total && total > 0)
            {
                var freedText = BytesFormatter.Format(freedBytes) ?? "0 B";
                var qualifier = moved.Any(item => !item.MeasurementComplete) ? "至少 " : "";
                StatusText = $"搬家完成：{moved.Count} 款软件，扫描逻辑大小 {qualifier}{freedText}";
                MessageBox.Show(
                    $"已搬走 {moved.Count} 款软件，扫描逻辑大小 {qualifier}{freedText}。\n目标位置：{destinationRoot}\n\n"
                    + "原安装目录已保留为目录联接，请确认软件启动与更新正常。",
                    "搬家完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else if (moved.Count > 0)
            {
                StatusText = $"已完成 {moved.Count}/{total} 款，其余未完成；{StatusText}";
            }
            StatusText += OperationResultPresentation.WarningSuffix(executionWarnings);
        }
    }

    private void RemoveItems(IReadOnlyList<SoftwareMoveItemViewModel> moved)
    {
        if (moved.Count == 0)
        {
            return;
        }

        var paths = moved.Select(i => i.InstallPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _sessionCache = _sessionCache?.Where(e => !paths.Contains(e.InstallPath)).ToList();

        var removed = Items.Where(item => paths.Contains(item.InstallPath)).ToArray();
        foreach (var item in removed)
        {
            item.PropertyChanged -= OnItemPropertyChanged;
        }
        Items.ReplaceAll(Items.Where(item => !paths.Contains(item.InstallPath)));

        NotifyListChanged();
    }

    internal static bool IsExcludedInstallDirectory(string folder, IEnumerable<string> exclusions)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        bool Under(string candidate, string parent) => candidate.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || (candidate.Length > parent.Length && candidate.StartsWith(parent, StringComparison.OrdinalIgnoreCase)
                && candidate[parent.Length] == Path.DirectorySeparatorChar);
        return exclusions.Select(path => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar))
            .Any(path => Under(root, path) || Under(path, root));
    }

    /// <summary>仅推荐实际位于系统卷、有真实安装目录的非系统组件。</summary>
    private static bool IsMovable(UninstallItem item)
        => IsMovableOnSystemVolume(item,
            Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!,
            SysMgr.Infra.Native.FileIdentityNative.TryGetVolumeRoot);

    internal static bool IsMovableOnSystemVolume(UninstallItem item, string systemRoot, Func<string, string?> volumeRoot)
    {
        if (item.IsSystemComponent
            || string.IsNullOrWhiteSpace(item.InstallLocation))
        {
            return false;
        }

        var folder = item.InstallLocation.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
        {
            return false;
        }

        try
        {
            var sourceVolume = volumeRoot(systemRoot);
            var installedVolume = volumeRoot(folder);
            return sourceVolume is not null && installedVolume is not null
                && string.Equals(sourceVolume, installedVolume, StringComparison.OrdinalIgnoreCase)
                && !MigrationPathPolicy.IsProtectedSource(folder)
                && !MigrationPathPolicy.ContainsDirectoryLink(folder)
                && !File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>是否有进程的可执行文件位于该安装目录下（搬家前提示先退出软件）。</summary>
    private static bool IsRunningUnder(string folder)
    {
        var root = folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var running = false;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path)
                    && path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    running = true;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // 受保护的系统进程读不到路径，忽略
            }
            finally
            {
                process.Dispose();
            }
        }

        return running;
    }

    /// <summary>目标子目录名：去掉非法字符，重名时追加序号。</summary>
    internal static string ChooseFolderName(string destinationRoot, string name, int index, Func<string, bool>? exists = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd(' ', '.');
        // Leave room for collision suffixes without splitting a UTF-16 surrogate pair.
        if (cleaned.Length > 120)
        {
            var length = char.IsHighSurrogate(cleaned[119]) ? 119 : 120;
            cleaned = cleaned[..length].TrimEnd(' ', '.');
        }
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = $"软件 {index + 1}";
        }
        var stem = cleaned.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && "123456789¹²³".Contains(stem[3]))) cleaned = "_" + cleaned;
        exists ??= path =>
        {
            try { File.GetAttributes(path); return true; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        };

        var candidate = cleaned;
        for (var i = 1; exists(Path.Combine(destinationRoot, candidate)); i++)
        {
            ct.ThrowIfCancellationRequested();
            candidate = $"{cleaned} ({i})";
        }

        ct.ThrowIfCancellationRequested();
        return candidate;
    }

    private static string BuildDefaultDestination()
        => MigrationDestinationDefaults.Build(
            Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!, DestinationFolderName);
}
/// <summary>可搬家软件条目（扫描结果快照）。</summary>
public sealed record SoftwareMoveEntry(
    string Name,
    string? Publisher,
    string? Version,
    string InstallPath,
    long SizeBytes,
    string? IconPath,
    bool MeasurementComplete = true);

/// <summary>可搬家软件行。</summary>
public sealed class SoftwareMoveItemViewModel : ViewModelBase
{
    private bool _isSelected;

    public SoftwareMoveItemViewModel(SoftwareMoveEntry entry)
    {
        Name = entry.Name;
        Publisher = entry.Publisher;
        Version = entry.Version;
        InstallPath = entry.InstallPath;
        SizeBytes = entry.SizeBytes;
        IconPath = entry.IconPath;
        MeasurementComplete = entry.MeasurementComplete;
        SizeText = entry.MeasurementComplete ? BytesFormatter.Format(entry.SizeBytes)
            : entry.SizeBytes == 0 ? "未完整统计" : $"至少 {BytesFormatter.Format(entry.SizeBytes)}";
    }

    public string Name { get; }
    public string? Publisher { get; }
    public string? Version { get; }
    public string InstallPath { get; }
    public long SizeBytes { get; }
    public string SizeText { get; }
    public bool MeasurementComplete { get; }
    public string? IconPath { get; }

    /// <summary>名称 + 发布者 + 版本，列表副标题用。</summary>
    public string Subtitle
    {
        get
        {
            var parts = new[] { Publisher, Version }.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            return parts.Length == 0 ? InstallPath : string.Join(" · ", parts);
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

/// <summary>搬家记录（本次运行内）。</summary>
public sealed record SoftwareMoveRecordViewModel(
    DateTime Time,
    string Name,
    string SizeText,
    string Destination)
{
    public string TimeText => Time.ToString("HH:mm:ss");
    public string Summary => $"{Name} · {SizeText}";
}
