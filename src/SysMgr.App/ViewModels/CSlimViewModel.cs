using System.Collections.ObjectModel;
using SysMgr.App.Collections;
using SysMgr.Core.Queue;
using SysMgr.Modules;
using SysMgr.Modules.CSlim;

namespace SysMgr.App.ViewModels;

/// <summary>
/// C 盘瘦身页 ViewModel（FR-CSLIM-01/02/05/08）。
/// 分析 → 大文件扫描/迁移 → Windows 残留检测/清除 → 保存位置建议。
/// </summary>
public sealed class CSlimViewModel : ViewModelBase
{
    private readonly SysMgrServices _services;
    private readonly Func<CancellationToken, Task<IReadOnlyList<SaveLocationSuggestion>>> _loadSaveLocations;
    private readonly Func<IReadOnlyList<SaveLocationCategory>, string, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>> _applySaveLocations;
    private readonly Func<bool, IProgress<ScanProgress>?, CancellationToken, Task<CDriveAnalysis>> _analyze;
    private readonly Func<IReadOnlyList<WindowsResidualItem>> _detectResidual;
    private readonly Func<IReadOnlyList<WindowsResidualItem>, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>> _cleanResidual;
    private readonly Func<long, IProgress<ScanProgress>?, CancellationToken, IAsyncEnumerable<LargeFileItem>> _scanLarge;
    private readonly Func<IReadOnlyList<LargeFileItem>, string, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>> _migrateLarge;
    private CancellationTokenSource? _scanCts;
    private bool _isResidualCleaning;
    private bool _isScanning;
    private string _statusText = "点击“快速分析”或“完整分析”查看空间分布";
    private CDriveAnalysis? _analysis;
    private long _minSizeMb = 100;
    private bool _updatingLargeSelection;
    private readonly Dictionary<SelectableLargeFile, bool> _largeSelectionStates = new();
    private int _selectedLargeCount;
    private long _selectedLargeBytes;
    private string _largeFileSearch = string.Empty;
    private string _largeFileSearchTerm = string.Empty;
    private string _componentStoreReport = "点击分析，查看系统报告的组件存储占用与清理建议。";
    private string _destinationRoot = string.Empty;
    private string _scanCoverageDetails = string.Empty;

    public string ScanCoverageDetails
    {
        get => _scanCoverageDetails;
        private set
        {
            if (Set(ref _scanCoverageDetails, value)) OnPropertyChanged(nameof(HasScanCoverageDetails));
        }
    }
    public bool HasScanCoverageDetails => !string.IsNullOrWhiteSpace(ScanCoverageDetails);

    public CSlimViewModel(SysMgrServices services) : this(services, null) { }

    internal CSlimViewModel(SysMgrServices services,
        Func<long, IProgress<ScanProgress>?, CancellationToken, IAsyncEnumerable<LargeFileItem>>? scanLarge,
        Func<IReadOnlyList<WindowsResidualItem>, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>>? cleanResidual = null,
        Func<bool, IProgress<ScanProgress>?, CancellationToken, Task<CDriveAnalysis>>? analyze = null,
        Func<IReadOnlyList<WindowsResidualItem>>? detectResidual = null,
        Func<CancellationToken, Task<IReadOnlyList<SaveLocationSuggestion>>>? loadSaveLocations = null,
        Func<IReadOnlyList<SaveLocationCategory>, string, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>>? applySaveLocations = null,
        Func<IReadOnlyList<LargeFileItem>, string, IProgress<OperationProgress>?, CancellationToken, Task<OperationResult>>? migrateLarge = null)
    {
        _services = services;
        _migrateLarge = migrateLarge ?? ((items, destination, progress, token) => _services.CSlim.EnqueueLargeFileMigrationAsync(items, destination, progress, token));
        _applySaveLocations = applySaveLocations ?? ((categories, drive, progress, token) => _services.CSlim.ApplySaveLocationSuggestionsAsync(categories, drive, progress, token));
        _loadSaveLocations = loadSaveLocations ?? (token => _services.CSlim.GetSaveLocationSuggestionsAsync(token));
        _analyze = analyze ?? ((full, progress, token) => _services.CSlim.AnalyzeCDriveAsync(full, progress, token));
        _detectResidual = detectResidual ?? (() => _services.CSlim.DetectWindowsResiduals());
        _cleanResidual = cleanResidual ?? ((items, progress, token) => _services.CSlim.EnqueueWindowsResidualCleanAsync(items, progress, token));
        _scanLarge = scanLarge ?? ((minimum, progress, token) => _services.CSlim.FindLargeFilesAsync(minimum, progress, token));
        LargeFilesView = System.Windows.Data.CollectionViewSource.GetDefaultView(LargeFiles);
        LargeFilesView.Filter = value => value is SelectableLargeFile file
            && (_largeFileSearchTerm.Length == 0
                || file.Item.Path.Contains(_largeFileSearchTerm, StringComparison.OrdinalIgnoreCase)
                || file.KindText.Contains(_largeFileSearchTerm, StringComparison.OrdinalIgnoreCase)
                || file.KindSearchName.Contains(_largeFileSearchTerm, StringComparison.OrdinalIgnoreCase));
        LargeFilesView.SortDescriptions.Add(new System.ComponentModel.SortDescription("Item.SizeBytes", System.ComponentModel.ListSortDirection.Descending));
        SelectVisibleLargeFilesCommand = new RelayCommand(_ => SetVisibleSelection(true), _ => !IsScanning);
        ClearVisibleLargeFilesCommand = new RelayCommand(_ => SetVisibleSelection(false), _ => !IsScanning);
        LargeFiles.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                foreach (var item in _largeSelectionStates.Keys) item.PropertyChanged -= LargeSelectionChanged;
                _largeSelectionStates.Clear();
                _selectedLargeCount = 0;
                _selectedLargeBytes = 0;
            }
            if (e.OldItems is not null)
                foreach (SelectableLargeFile item in e.OldItems)
                {
                    if (_largeSelectionStates.Remove(item, out var wasSelected) && wasSelected)
                    {
                        _selectedLargeCount--;
                        _selectedLargeBytes -= item.Item.SizeBytes;
                    }
                    item.PropertyChanged -= LargeSelectionChanged;
                }
            var added = e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset
                ? LargeFiles : e.NewItems?.Cast<SelectableLargeFile>() ?? Enumerable.Empty<SelectableLargeFile>();
            foreach (var item in added)
                {
                    _largeSelectionStates.Add(item, item.IsSelected);
                    if (item.IsSelected) { _selectedLargeCount++; _selectedLargeBytes += item.Item.SizeBytes; }
                    item.PropertyChanged += LargeSelectionChanged;
                }
            RefreshLargeSelection();
        }; WindowsResiduals.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
                foreach (SelectableWindowsResidual item in e.NewItems)
                    item.PropertyChanged += (_, _) => CleanWindowsResidualCommand?.RaiseCanExecuteChanged();
            CleanWindowsResidualCommand?.RaiseCanExecuteChanged();
        };
        SaveLocations.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
                foreach (SelectableSaveLocation item in e.NewItems)
                    item.PropertyChanged += (_, _) => ApplySaveLocationCommand?.RaiseCanExecuteChanged();
            ApplySaveLocationCommand?.RaiseCanExecuteChanged();
        };
        AnalyzeComponentStoreCommand = new AsyncRelayCommand(_ => AnalyzeComponentStoreAsync(), _ => !IsScanning);
        AnalyzeFullCommand = new AsyncRelayCommand(_ => AnalyzeAsync(true), _ => !IsScanning);
        AnalyzeCommand = new AsyncRelayCommand(_ => AnalyzeAsync(), _ => !IsScanning);
        ScanLargeFilesCommand = new AsyncRelayCommand(_ => ScanLargeAsync(), _ => !IsScanning);
        MigrateCommand = new AsyncRelayCommand(_ => MigrateAsync(), _ => !IsScanning && _selectedLargeCount > 0 && !string.IsNullOrWhiteSpace(DestinationRoot));
        CleanWindowsResidualCommand = new AsyncRelayCommand(_ => CleanWindowsResidualAsync(), _ => !IsScanning && WindowsResiduals.Any(w => w.IsSelected));
        LoadSaveLocationCommand = new AsyncRelayCommand(_ => LoadSaveLocationsAsync(), _ => !IsScanning);
        ApplySaveLocationCommand = new AsyncRelayCommand(_ => ApplySaveLocationsAsync(), _ => !IsScanning && SaveLocations.Any(s => s.IsSelected && s.Suggestion.CanApply));
        CancelCommand = new RelayCommand(_ => CancelCurrentOperation(),
            _ => IsScanning && _scanCts is { IsCancellationRequested: false });
    }

    private void CancelCurrentOperation()
    {
        if (_isResidualCleaning) StatusText = "正在停止残留清除，等待执行和恢复结束…";
        _scanCts?.Cancel();
        CancelCommand.RaiseCanExecuteChanged();
    }

    public ObservableCollection<CDriveCategorySize> AnalysisCategories { get; } = new();
    public BulkObservableCollection<SelectableLargeFile> LargeFiles { get; } = new();
    public ObservableCollection<SelectableWindowsResidual> WindowsResiduals { get; } = new();
    public ObservableCollection<SelectableSaveLocation> SaveLocations { get; } = new();

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (Set(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(CanEditSelection));
                SelectVisibleLargeFilesCommand.RaiseCanExecuteChanged();
                ClearVisibleLargeFilesCommand.RaiseCanExecuteChanged();
                AnalyzeComponentStoreCommand.RaiseCanExecuteChanged();
                AnalyzeFullCommand.RaiseCanExecuteChanged();
                AnalyzeCommand.RaiseCanExecuteChanged();
                ScanLargeFilesCommand.RaiseCanExecuteChanged();
                MigrateCommand.RaiseCanExecuteChanged();
                CleanWindowsResidualCommand.RaiseCanExecuteChanged();
                LoadSaveLocationCommand.RaiseCanExecuteChanged();
                ApplySaveLocationCommand.RaiseCanExecuteChanged();
                CancelCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanEditSelection => !IsScanning;

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public CDriveAnalysis? Analysis
    {
        get => _analysis;
        private set
        {
            if (Set(ref _analysis, value))
            {
                OnPropertyChanged(nameof(UsedPercent));
                OnPropertyChanged(nameof(FreePercent));
            }
        }
    }

    public long MinSizeMb { get => _minSizeMb; set => Set(ref _minSizeMb, value); }
    public string DestinationRoot
    {
        get => _destinationRoot;
        set
        {
            if (IsScanning) return;
            if (Set(ref _destinationRoot, value)) MigrateCommand.RaiseCanExecuteChanged();
        }
    }

    public System.ComponentModel.ICollectionView LargeFilesView { get; }
    public RelayCommand SelectVisibleLargeFilesCommand { get; }
    public RelayCommand ClearVisibleLargeFilesCommand { get; }
    public string LargeFileSearch
    {
        get => _largeFileSearch;
        set
        {
            if (!Set(ref _largeFileSearch, value)) return;
            _largeFileSearchTerm = value?.Trim() ?? string.Empty;
            LargeFilesView.Refresh();
        }
    }

    private void SetVisibleSelection(bool selected)
    {
        _updatingLargeSelection = true;
        try
        {
            foreach (var file in LargeFilesView.Cast<SelectableLargeFile>()) file.IsSelected = selected;
        }
        finally
        {
            _updatingLargeSelection = false;
            RefreshLargeSelection();
        }
    }
    private void LargeSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SelectableLargeFile.IsSelected) || sender is not SelectableLargeFile item
            || !_largeSelectionStates.TryGetValue(item, out var previous) || previous == item.IsSelected) return;
        _largeSelectionStates[item] = item.IsSelected;
        var delta = item.IsSelected ? 1 : -1;
        _selectedLargeCount += delta;
        _selectedLargeBytes += delta * item.Item.SizeBytes;
        RefreshLargeSelection();
    }
    private void RefreshLargeSelection()
    {
        if (_updatingLargeSelection) return;
        MigrateCommand?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(LargeFileSummary));
    }
    public string LargeFileSummary => $"共 {LargeFiles.Count} 项，已选 {_selectedLargeCount} 项，合计 {Converters.BytesFormatter.Format(_selectedLargeBytes)}";

    public double UsedPercent
        => Analysis is null || Analysis.TotalBytes <= 0 ? 0
            : (Analysis.TotalBytes - Analysis.FreeBytes) * 100.0 / Analysis.TotalBytes;

    public double FreePercent
        => Analysis is null || Analysis.TotalBytes <= 0 ? 0
            : Analysis.FreeBytes * 100.0 / Analysis.TotalBytes;

    public AsyncRelayCommand AnalyzeFullCommand { get; }
    public AsyncRelayCommand AnalyzeCommand { get; }
    public AsyncRelayCommand ScanLargeFilesCommand { get; }
    public AsyncRelayCommand MigrateCommand { get; }
    public AsyncRelayCommand CleanWindowsResidualCommand { get; }
    public AsyncRelayCommand LoadSaveLocationCommand { get; }
    public AsyncRelayCommand ApplySaveLocationCommand { get; }
    public RelayCommand CancelCommand { get; }

    public AsyncRelayCommand AnalyzeComponentStoreCommand { get; }
    public string ComponentStoreReport { get => _componentStoreReport; private set => Set(ref _componentStoreReport, value); }

    private async Task AnalyzeComponentStoreAsync()
    {
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        StatusText = "正在通过 Windows 分析组件存储…";
        try
        {
            ComponentStoreReport = await SysMgr.Infra.ComponentStoreAnalyzer.AnalyzeAsync(_scanCts.Token);
            StatusText = "组件分析完成，请查看系统报告";
        }
        catch (OperationCanceledException) { StatusText = "组件分析已取消"; }
        catch (Exception ex) { ComponentStoreReport = ex.Message; StatusText = "组件分析未完成"; }
        finally { IsScanning = false; _scanCts.Dispose(); _scanCts = null; }
    }
    internal async Task AnalyzeAsync(bool fullScan = false)
    {
        if (IsScanning) return;
        using var cancellation = new CancellationTokenSource();
        _scanCts = cancellation;
        IsScanning = true;
        StatusText = "正在分析 C 盘空间…";
        var acceptingProgress = true;
        var progress = new Progress<ScanProgress>(p =>
        {
            if (acceptingProgress && ReferenceEquals(_scanCts, cancellation) && !cancellation.IsCancellationRequested)
                StatusText = $"分析中… {p.Phase} ({p.ScannedCount})";
        });
        try
        {
            var result = await _analyze(fullScan, progress, cancellation.Token);
            acceptingProgress = false;
            cancellation.Token.ThrowIfCancellationRequested();
            Analysis = result;
            AnalysisCategories.Clear();
            foreach (var cat in result.Categories)
            {
                AnalysisCategories.Add(cat);
            }
            var summary = $"{result.DriveRoot} 总计 {Converters.BytesFormatter.Format(result.TotalBytes)}，可用 {Converters.BytesFormatter.Format(result.FreeBytes)}";
            StatusText = summary + "；正在检测 Windows 残留…";

            // FR-CSLIM-05：进入页面时自动检测 Windows 残留
            try
            {
                var residuals = await Task.Run(_detectResidual, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                WindowsResiduals.Clear();
                foreach (var item in residuals) WindowsResiduals.Add(new SelectableWindowsResidual(item, false));
                StatusText = summary;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                StatusText = summary + "；残留检测已取消，保留上次残留结果";
            }
            catch (Exception ex)
            {
                StatusText = summary + $"；残留检测失败，保留上次残留结果：{ex.Message}";
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = Analysis is null ? "分析已取消" : "分析已取消，保留上次分析结果";
        }
        catch (Exception ex)
        {
            StatusText = $"分析失败：{ex.Message}" + (Analysis is null ? "" : "；保留上次分析结果");
        }
        finally
        {
            acceptingProgress = false;
            _scanCts = null;
            IsScanning = false;
        }
    }

    internal async Task ScanLargeAsync()
    {
        if (IsScanning) return;
        var previous = LargeFiles.ToArray();
        var previousCoverage = ScanCoverageDetails;
        IsScanning = true;
        LargeFiles.Clear();
        ScanCoverageDetails = string.Empty;
        var cancellation = new CancellationTokenSource();
        _scanCts = cancellation;
        CancelCommand.RaiseCanExecuteChanged();
        var progress = new ScanProgressCapture(new Progress<ScanProgress>(p =>
        {
            if (ReferenceEquals(_scanCts, cancellation) && !cancellation.IsCancellationRequested)
                StatusText = DescribeLargeScanProgress(p);
        }));
        try
        {
            var min = Math.Clamp(MinSizeMb, 1, 10240) * 1024 * 1024;
            var displaySlice = System.Diagnostics.Stopwatch.StartNew();
            var displayedSinceYield = 0;
            await foreach (var item in _scanLarge(min, progress, cancellation.Token))
            {
                cancellation.Token.ThrowIfCancellationRequested();
                LargeFiles.Add(new SelectableLargeFile(item, false));
                if (++displayedSinceYield >= 64 || displaySlice.ElapsedMilliseconds >= 16)
                {
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                    cancellation.Token.ThrowIfCancellationRequested();
                    displayedSinceYield = 0;
                    displaySlice.Restart();
                }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            StatusText = DescribeLargeScan(LargeFiles.Count, progress.LastReport);
            ScanCoverageDetails = progress.LastReport is { UnreadableCount: > 0 } coverage
                ? $"{coverage.UnreadableCount} 处未完成检查；以下为记录的路径样本，并非全部遗漏位置。"
                    + Environment.NewLine + string.Join(Environment.NewLine, coverage.UnreadableSamples ?? [])
                : string.Empty;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (previous.Length > 0)
            {
                LargeFiles.ReplaceAll(previous);
                ScanCoverageDetails = previousCoverage;
                StatusText = $"扫描已取消，保留上次 {previous.Length} 项及勾选";
            }
            else StatusText = $"已取消，已加载 {LargeFiles.Count} 项（扫描不完整）";
        }
        catch (Exception ex)
        {
            if (previous.Length > 0)
            {
                LargeFiles.ReplaceAll(previous);
                ScanCoverageDetails = previousCoverage;
                StatusText = $"扫描未完成，保留上次 {previous.Length} 项及勾选，请重新扫描：{ex.Message}";
            }
            else StatusText = $"扫描未完成，已加载 {LargeFiles.Count} 项：{ex.Message}";
        }
        finally
        {
            _scanCts = null;
            cancellation.Dispose();
            IsScanning = false;
        }
    }

    internal static string DescribeLargeScan(int count, ScanProgress? final)
        => final is { UnreadableCount: > 0 }
            ? $"扫描不完整，已发现 {count} 项；{final.UnreadableCount} 处未完成检查。{string.Join("；", final.UnreadableSamples?.Take(3) ?? [])}"
            : $"大文件共 {count} 项";

    internal static string DescribeLargeScanProgress(ScanProgress report)
        => report.ExaminedCount is { } examined
            ? $"扫描大文件中… 已检查 {examined} 个文件，已发现 {report.ScannedCount} 项"
            : $"扫描大文件中… 已发现 {report.ScannedCount} 项";

    private sealed class ScanProgressCapture(IProgress<ScanProgress> observer) : IProgress<ScanProgress>
    {
        public ScanProgress? LastReport { get; private set; }
        public void Report(ScanProgress value) { LastReport = value; observer.Report(value); }
    }

    internal async Task MigrateAsync()
    {
        if (IsScanning) return;
        var selected = LargeFiles.Where(f => f.IsSelected).ToList();
        var items = selected.Select(f => f.Item).ToList();
        if (items.Count == 0 || string.IsNullOrWhiteSpace(DestinationRoot))
        {
            return;
        }

        StatusText = $"正在迁移 {items.Count} 个大文件…";
        var finished = false;
        using var cancellation = new CancellationTokenSource();
        _scanCts = cancellation;
        var progress = new Progress<OperationProgress>(p =>
        { if (!finished && ReferenceEquals(_scanCts, cancellation) && !cancellation.IsCancellationRequested)
                StatusText = $"迁移中：{OperationProgressPresentation.Format(p)}"; });
        IsScanning = true;
        try
        {
            var result = await _migrateLarge(items, DestinationRoot.Trim(), progress, cancellation.Token);
            finished = true;
            StatusText = result.Success ? "迁移完成" + OperationResultPresentation.WarningSuffix(result.Warnings) : OperationResultPresentation.Failure(result, "迁移", cancellation.IsCancellationRequested);
            if (result.Success)
            {
                var completed = selected.ToHashSet();
                LargeFiles.ReplaceAll(LargeFiles.Where(item => !completed.Contains(item)).ToArray());
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = "迁移已取消，请重新扫描确认文件位置，并检查历史恢复记录";
        }
        catch (Exception ex)
        {
            StatusText = $"迁移异常：{ex.Message}；请重新扫描确认文件位置，并检查历史恢复记录";
        }
        finally
        {
            finished = true;
            _scanCts = null;
            IsScanning = false;
        }
    }

    internal async Task CleanWindowsResidualAsync()
    {
        if (IsScanning) return;
        var selected = WindowsResiduals.Where(w => w.IsSelected).ToList();
        var items = selected.Select(w => w.Item).ToList();
        if (items.Count == 0)
        {
            return;
        }

        StatusText = "正在清除 Windows 残留…";
        using var cancellation = new CancellationTokenSource();
        _scanCts = cancellation;
        _isResidualCleaning = true;
        var finished = false;
        var progress = new Progress<OperationProgress>(p =>
        { if (!finished && !cancellation.IsCancellationRequested) StatusText = $"清除中：{OperationProgressPresentation.Format(p)}"; });
        IsScanning = true;
        try
        {
            var result = await _cleanResidual(
                items, progress, cancellation.Token);
            finished = true;
            var warning = OperationResultPresentation.WarningSuffix(result.Warnings);
            StatusText = result.Success ? "清除已执行" + warning : OperationResultPresentation.Failure(result, "清除", cancellation.IsCancellationRequested);
            if (result.Success)
            {
                foreach (var vm in selected)
                {
                    if (warning.Length == 0) WindowsResiduals.Remove(vm);
                    else vm.IsSelected = false;
                }
                if (warning.Length > 0) StatusText += "；结果需重新检测，列表大小为清理前估算";
            }
            else
            {
                foreach (var vm in selected) vm.IsSelected = false;
                StatusText += "；列表大小为清理前估算，请重新检测";
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            foreach (var vm in selected) vm.IsSelected = false;
            StatusText = "清除已停止，已等待执行和恢复结束；列表大小为清理前估算，请重新检测";
        }
        catch (Exception ex)
        {
            foreach (var vm in selected) vm.IsSelected = false;
            StatusText = $"清除异常：{ex.Message}；列表大小为清理前估算，请重新检测";
        }
        finally
        {
            finished = true;
            _scanCts = null;
            _isResidualCleaning = false;
            IsScanning = false;
        }
    }

    internal async Task LoadSaveLocationsAsync()
    {
        if (IsScanning) return;
        using var cancellation = new CancellationTokenSource();
        _scanCts = cancellation;
        IsScanning = true;
        StatusText = "正在读取磁盘和当前保存位置…";
        try
        {
            var list = await _loadSaveLocations(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            SaveLocations.Clear();
            foreach (var s in list)
            {
                SaveLocations.Add(new SelectableSaveLocation(s, s.CanApply));
            }
            StatusText = $"已加载 {SaveLocations.Count} 条保存位置建议";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = "加载已取消，保留上次保存位置建议与选择";
        }
        catch (Exception ex)
        {
            StatusText = $"加载失败：{ex.Message}；保留上次保存位置建议与选择";
        }
        finally
        {
            _scanCts = null;
            IsScanning = false;
        }
    }

    internal async Task ApplySaveLocationsAsync()
    {
        if (IsScanning) return;
        var selected = SaveLocations.Where(s => s.IsSelected && s.Suggestion.CanApply).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var targetDrive = selected[0].Suggestion.SuggestedDrive;
        var cats = selected.Select(s => s.Suggestion.Category).ToList();
        StatusText = "正在应用保存位置…";
        var finished = false;
        var progress = new Progress<OperationProgress>(p =>
        { if (!finished) StatusText = $"应用中：{OperationProgressPresentation.Format(p)}"; });
        IsScanning = true;
        try
        {
            var result = await _applySaveLocations(
                cats, targetDrive, progress, CancellationToken.None);
            finished = true;
            StatusText = result.Success ? "保存路径已更新，已有文件未搬迁" + OperationResultPresentation.WarningSuffix(result.Warnings) : OperationResultPresentation.Failure(result, "更新保存位置");
            if (result.Success)
            {
                foreach (var item in selected) item.IsSelected = false;
                var completedStatus = StatusText;
                try
                {
                    var refreshed = await _loadSaveLocations(CancellationToken.None);
                    SaveLocations.Clear();
                    foreach (var suggestion in refreshed) SaveLocations.Add(new SelectableSaveLocation(suggestion, false));
                    StatusText = completedStatus;
                }
                catch (Exception ex)
                {
                    StatusText = completedStatus + $"；列表刷新失败，请重新获取建议：{ex.Message}";
                }
            }
        }
        catch (Exception ex)
        {
            StatusText = $"应用异常：{ex.Message}";
        }
        finally
        {
            finished = true;
            IsScanning = false;
        }
    }
}

public sealed class SelectableLargeFile : ViewModelBase
{
    private bool _isSelected;
    public SelectableLargeFile(LargeFileItem item, bool isSelected)
    {
        Item = item;
        KindSearchName = item.Kind.ToString();
        _isSelected = isSelected;
    }
    public LargeFileItem Item { get; }
    internal string KindSearchName { get; }
    public string KindText => Item.Kind switch
    {
        LargeFileKind.Video => "视频",
        LargeFileKind.Image => "图片",
        LargeFileKind.Document => "文档",
        LargeFileKind.Installer => "安装包与压缩包",
        LargeFileKind.Database => "数据库与虚拟磁盘",
        _ => "其他"
    };
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class SelectableWindowsResidual : ViewModelBase
{
    public string KindText => Item.Kind switch
    {
        WindowsResidualKind.WindowsOld => "旧版 Windows",
        WindowsResidualKind.UpdateDownload => "更新下载缓存",
        WindowsResidualKind.WinSxSBackup => "组件备份",
        WindowsResidualKind.WinREAgent => "更新恢复临时文件",
        WindowsResidualKind.DeliveryOptimization => "传递优化缓存",
        _ => "其他"
    };
    private bool _isSelected;
    public SelectableWindowsResidual(WindowsResidualItem item, bool isSelected) { Item = item; _isSelected = isSelected; }
    public WindowsResidualItem Item { get; }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class SelectableSaveLocation : ViewModelBase
{
    private bool _isSelected;
    public SelectableSaveLocation(SaveLocationSuggestion suggestion, bool isSelected) { Suggestion = suggestion; _isSelected = isSelected && suggestion.CanApply; }
    public SaveLocationSuggestion Suggestion { get; }
    public string CategoryText => Suggestion.Category switch
    {
        SaveLocationCategory.NewApps => "应用",
        SaveLocationCategory.NewDocuments => "文档",
        SaveLocationCategory.NewMusic => "音乐",
        SaveLocationCategory.NewPhotos => "图片",
        SaveLocationCategory.NewVideos => "视频",
        SaveLocationCategory.NewMovies => "电影和电视",
        SaveLocationCategory.OfflineMaps => "脱机地图",
        _ => "未知类别"
    };
    public bool IsSelected { get => _isSelected; set { if (!value || Suggestion.CanApply) Set(ref _isSelected, value); } }
}
