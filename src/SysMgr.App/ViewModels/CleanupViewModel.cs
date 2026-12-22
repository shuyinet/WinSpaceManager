using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using SysMgr.App.Converters;
using SysMgr.Core.Queue;
using SysMgr.Modules;
using SysMgr.Modules.Cleanup;
using SysMgr.Modules.Cleanup.Errors;
using Wpf.Ui.Controls;

namespace SysMgr.App.ViewModels;

/// <summary>
/// 垃圾清理页 ViewModel（FR-CLEAN-01/02/06）。
/// 选择范围 → 扫描 → 按「系统垃圾 / 各浏览器」分组展示，组内按垃圾类型聚合为一张卡片（同一类型的多个文件合并计数与小计），
/// 组头给出共/已选小计与全选；勾选项入队清除（TRUST-02 预演）。
/// </summary>
public sealed class CleanupViewModel : ViewModelBase
{
    private const string SystemGroupKey = "system";
    private const string AppCacheGroupKey = "appcache";

    private readonly ICleanupService _cleanup;
    private readonly Dictionary<string, CleanupGroupViewModel> _groupMap = new();
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _cleanCts;
    private CancellationTokenSource? _verificationCts;
    private bool _isScanning;
    private bool _isCleaning;
    private bool _hasScanned;
    private string _emptyHintText = "尚未扫描，点击「扫描垃圾」查看分类结果";
    private string _statusText = "点击「扫描垃圾」开始按分类汇总";
    private string _scanCurrentPath = string.Empty;
    private bool _scanSystemJunk = true;
    private bool _scanBrowserCache = true;
    private bool _scanBrowserHistory = false;
    private bool _scanBrowserCookies = false;
    private bool _scanBrowserOfflineData;
    private bool _killRunningBrowsers;
    private bool _scanIncludeAlternateStreams;

    public CleanupViewModel(SysMgrServices services) : this(services.Cleanup) { }

    internal CleanupViewModel(ICleanupService cleanup)
    {
        _cleanup = cleanup;
        ScanCommand = new AsyncRelayCommand(_ => ScanAsync(), _ => !IsBusy && HasAnyScope);
        CancelCommand = new RelayCommand(_ => _scanCts?.Cancel(), _ => IsScanning);
        CancelCleanCommand = new RelayCommand(_ => CancelCleaning(),
            _ => IsCleaning && (_verificationCts ?? _cleanCts) is { IsCancellationRequested: false });
        CleanCommand = new AsyncRelayCommand(_ => CleanSelectedAsync(), _ => !IsBusy && SelectedCount > 0);
        OneClickCleanCommand = new AsyncRelayCommand(_ => OneClickCleanAsync(), _ => !IsBusy && DefaultSelectedCount > 0);
    }

    /// <summary>分类分组（系统垃圾在前，浏览器按 Edge/Chrome/Firefox/Brave/Opera 顺序）。</summary>
    public ObservableCollection<CleanupGroupViewModel> Groups { get; } = new();

    private IEnumerable<CleanupTileViewModel> AllTiles => Groups.SelectMany(g => g.Tiles);

    private void CancelCleaning()
    {
        if (_verificationCts is { } verification)
        {
            StatusText = "正在停止剩余量复核，未检查的位置将标为待复核…";
            verification.Cancel();
        }
        else
        {
            StatusText = "正在停止清理，等待执行和恢复结束…";
            _cleanCts?.Cancel();
        }
        CancelCleanCommand.RaiseCanExecuteChanged();
    }

    public string CancelCleanButtonText => _verificationCts is null ? "停止清理" : "停止复核";

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (Set(ref _isScanning, value))
            {
                RaiseBusyCommands();
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    /// <summary>清理执行中（含等待预演/统计剩余空间）。</summary>
    public bool IsCleaning
    {
        get => _isCleaning;
        private set
        {
            if (Set(ref _isCleaning, value))
            {
                RaiseBusyCommands();
            }
        }
    }

    public bool IsBusy => IsScanning || IsCleaning;
    public bool CanEditSelection => !IsBusy;

    private void RaiseBusyCommands()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanEditSelection));
        ScanCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        CancelCleanCommand.RaiseCanExecuteChanged();
        CleanCommand.RaiseCanExecuteChanged();
        OneClickCleanCommand.RaiseCanExecuteChanged();
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string ScanCurrentPath { get => _scanCurrentPath; private set => Set(ref _scanCurrentPath, value); }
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

    /// <summary>扫描按钮文案：首次为「扫描垃圾」，扫描过后变「重新扫描」。</summary>
    public string ScanButtonText => _hasScanned ? "重新扫描" : "扫描垃圾";

    /// <summary>无分类可展示时显示占位卡片。</summary>
    public bool IsEmpty => !IsScanning && Groups.Count == 0;

    public string EmptyHintText { get => _emptyHintText; private set => Set(ref _emptyHintText, value); }
    public int IncompleteLocationCount => AllTiles.Sum(tile => tile.Items.Count(item => !item.MeasurementComplete));
    public string TotalLabel => IncompleteLocationCount > 0 && TotalBytes == 0 ? "容量待复核"
        : TotalSummary.HasUnresolvedOverlap ? "计量下限（重叠范围待复核）" : IncompleteLocationCount > 0 ? "已计量至少" : "预计可清理";

    // ---- 顶部汇总 ----
    public string TotalText => IncompleteLocationCount > 0 && TotalBytes == 0 ? "待复核" : BytesFormatter.Format(TotalBytes);
    private readonly CleanupSummaryCache _totalSummaryCache = new();
    private readonly CleanupSummaryCache _selectedSummaryCache = new();
    private CleanupBatchScope.SizeSummary TotalSummary => _totalSummaryCache.Get(AllTiles.SelectMany(tile => tile.Items));
    private CleanupBatchScope.SizeSummary SelectedSummary => _selectedSummaryCache.Get(AllTiles.Where(tile => tile.IsSelected).SelectMany(tile => tile.Items));
    public string SelectedText => FormatMeasuredSize(SelectedBytes, AllTiles.Where(tile => tile.IsSelected)
        .SelectMany(tile => tile.Items).Any(item => item.CanClean && !item.MeasurementComplete), SelectedSummary.HasUnresolvedOverlap)
        + (SelectedSummary.HasUnresolvedOverlap ? "（重叠范围待复核）" : "");

    internal static string FormatMeasuredSize(long bytes, bool incomplete, bool overlapping)
        => incomplete && bytes == 0 ? "待复核" : (incomplete || overlapping ? "至少 " : "") + BytesFormatter.Format(bytes);
    public long TotalBytes => TotalSummary.Bytes;
    public long SelectedBytes => SelectedSummary.Bytes;
    public int SelectedCount => AllTiles.Where(t => t.IsSelected).SelectMany(t => t.Items).Where(i => i.CanClean && i.EstimatedSizeBytes > 0).Select(CleanupBatchScope.TargetKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public int DefaultSelectedCount => AllTiles.Where(t => t.DefaultSelected).SelectMany(t => t.Items).Where(i => i.CanClean && i.EstimatedSizeBytes > 0).Select(CleanupBatchScope.TargetKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public string CleanButtonText => SelectedCount > 0 ? $"立即清理（{SelectedCount} 项）" : "立即清理";

    public bool ScanSystemJunk { get => _scanSystemJunk; set { if (Set(ref _scanSystemJunk, value)) ScanCommand.RaiseCanExecuteChanged(); } }
    public bool ScanBrowserCache { get => _scanBrowserCache; set { if (Set(ref _scanBrowserCache, value)) ScanCommand.RaiseCanExecuteChanged(); } }
    public bool ScanBrowserHistory { get => _scanBrowserHistory; set { if (Set(ref _scanBrowserHistory, value)) ScanCommand.RaiseCanExecuteChanged(); } }
    public bool ScanBrowserCookies { get => _scanBrowserCookies; set { if (Set(ref _scanBrowserCookies, value)) ScanCommand.RaiseCanExecuteChanged(); } }
    public bool ScanBrowserOfflineData { get => _scanBrowserOfflineData; set { if (Set(ref _scanBrowserOfflineData, value)) ScanCommand.RaiseCanExecuteChanged(); } }
    public bool KillRunningBrowsers { get => _killRunningBrowsers; set => Set(ref _killRunningBrowsers, value); }
    public bool ScanIncludeAlternateStreams { get => _scanIncludeAlternateStreams; set => Set(ref _scanIncludeAlternateStreams, value); }

    private bool HasAnyScope => ScanSystemJunk || ScanBrowserCache || ScanBrowserHistory || ScanBrowserCookies || ScanBrowserOfflineData;

    public AsyncRelayCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand CancelCleanCommand { get; }
    public AsyncRelayCommand CleanCommand { get; }
    public AsyncRelayCommand OneClickCleanCommand { get; }

    internal async Task ScanAsync()
    {
        if (IsBusy) return;
        var previousGroups = Groups.ToArray();
        var previousMap = _groupMap.ToArray();
        var previousCoverage = ScanCoverageDetails;
        void RestorePreviousResults()
        {
            Groups.Clear();
            _groupMap.Clear();
            foreach (var group in previousGroups) Groups.Add(group);
            foreach (var pair in previousMap) _groupMap.Add(pair.Key, pair.Value);
            ScanCoverageDetails = previousCoverage;
        }
        using var cancellation = new CancellationTokenSource();
        _scanCts = cancellation;
        ScanCurrentPath = string.Empty;
        ScanCoverageDetails = string.Empty;
        IsScanning = true;
        Groups.Clear();
        _groupMap.Clear();
        // 扫描结束后就不再接受进度回调，避免异步回调覆盖最终状态文案
        var progress = new CleanupScanProgressCapture(new Progress<ScanProgress>(p =>
        {
            if (ReferenceEquals(_scanCts, cancellation) && !cancellation.IsCancellationRequested)
            {
                ScanCurrentPath = p.Phase == ScanPhase.Sizing ? p.CurrentPath ?? string.Empty : string.Empty;
                StatusText = p.Phase == ScanPhase.Sizing && p.ExaminedCount is { } files
                    ? $"正在统计大小… 当前目标已检查 {files:N0} 个文件，已发现 {p.ScannedCount:N0} 个清理目标"
                    : $"扫描中… 已发现 {p.ScannedCount:N0} 个清理目标";
            }
        }));
        var pending = new List<JunkItem>(64);
        void FlushPending()
        {
            if (pending.Count == 0) return;
            foreach (var batch in pending.GroupBy(GetOrCreateGroup)) batch.Key.AddItems(batch);
            pending.Clear();
        }
        try
        {
            var dataKinds = new List<JunkKind>();
            if (ScanBrowserCache) dataKinds.Add(JunkKind.BrowserCache);
            if (ScanBrowserHistory) dataKinds.Add(JunkKind.BrowserHistory);
            if (ScanBrowserCookies) dataKinds.Add(JunkKind.BrowserCookies);
            if (ScanBrowserOfflineData) dataKinds.Add(JunkKind.BrowserOfflineData);

            // 未勾选任何浏览器数据类型 → 空目标列表（不扫浏览器）；否则按已选类型扫全部浏览器
            var browserTargets = dataKinds.Count == 0
                ? new List<JunkBrowserTarget>()
                : Enum.GetValues<JunkBrowser>()
                    .Select(b => new JunkBrowserTarget(b, dataKinds))
                    .ToList();

            var scope = new JunkScope(
                ScanSystemJunk ? null : new List<JunkKind>(),
                browserTargets, ScanIncludeAlternateStreams);

            var scanned = 0;
            var displaySlice = System.Diagnostics.Stopwatch.StartNew();
            var displayedSinceYield = 0;
            await foreach (var item in _cleanup.ScanJunkAsync(scope, progress, cancellation.Token))
            {
                cancellation.Token.ThrowIfCancellationRequested();
                pending.Add(item);
                scanned++;
                if (++displayedSinceYield >= 64 || displaySlice.ElapsedMilliseconds >= 16)
                {
                    FlushPending();
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                    cancellation.Token.ThrowIfCancellationRequested();
                    displayedSinceYield = 0;
                    displaySlice.Restart();
                }
            }

            FlushPending();
            cancellation.Token.ThrowIfCancellationRequested();

            _hasScanned = true;
            ScanCoverageDetails = DescribeScanCoverage(progress.LastReport);
            EmptyHintText = "本次所选范围未发现可清理项目";
            OnPropertyChanged(nameof(ScanButtonText));
            OnPropertyChanged(nameof(EmptyHintText));
            OnPropertyChanged(nameof(IsEmpty));
            StatusText = Groups.Count == 0
                ? "未发现可清理的垃圾"
                : $"已检查 {scanned} 个位置，共 {Groups.Count} 个分组，预计可清理 {TotalText}"
                    + (IncompleteLocationCount > 0 ? $"；{IncompleteLocationCount} 个位置计量不完整，请查看对应卡片" : string.Empty);
            if (progress.LastReport is { UnreadableCount: > 0 } coverage)
            {
                var warning = DescribeIncompleteScan(coverage);
                StatusText = $"{warning}；已返回 {scanned} 个位置，已计量 {TotalText}";
                EmptyHintText = warning;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            FlushPending();
            if (previousGroups.Length > 0)
            {
                RestorePreviousResults();
                StatusText = "扫描已取消，保留上次结果及勾选；如需更新请重新扫描";
            }
            else
            {
                ScanCoverageDetails = "扫描已取消，范围未检查完整，请重新扫描。"
                    + Environment.NewLine + DescribeScanCoverage(progress.LastReport);
                EmptyHintText = "扫描已取消，范围未检查完整；请重新扫描";
                StatusText = $"扫描已取消，当前仅显示已返回的 {AllTiles.Sum(t => t.Items.Count)} 个位置，结果不完整";
            }
        }
        catch (Exception ex)
        {
            FlushPending();
            if (previousGroups.Length > 0)
            {
                RestorePreviousResults();
                StatusText = $"扫描未完成，保留上次结果及勾选，请重新扫描：{ex.Message}";
            }
            else
            {
                ScanCoverageDetails = $"扫描未完成：{ex.Message}" + Environment.NewLine
                    + DescribeScanCoverage(progress.LastReport);
                EmptyHintText = "扫描未完成，请查看错误信息后重试";
                StatusText = $"扫描未完成，保留已返回的结果：{ex.Message}";
            }
        }
        finally
        {
            _scanCts = null;
            ScanCurrentPath = string.Empty;
            IsScanning = false;
            RefreshAggregates();
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    internal static string DescribeIncompleteScan(ScanProgress report)
        => $"扫描不完整，{report.UnreadableCount} 次未完成检查；{string.Join("；", report.UnreadableSamples?.Take(3) ?? [])}，请查看扫描范围详情后重扫";

    private static string DescribeScanCoverage(ScanProgress? report)
        => report is { UnreadableCount: > 0 }
            ? $"{report.UnreadableCount} 次未完成检查；以下为记录的路径样本，并非全部遗漏位置。"
                + Environment.NewLine + string.Join(Environment.NewLine, report.UnreadableSamples ?? [])
            : string.Empty;

    private sealed class CleanupScanProgressCapture(IProgress<ScanProgress> observer) : IProgress<ScanProgress>
    {
        public ScanProgress? LastReport { get; private set; }
        public void Report(ScanProgress value) { LastReport = value; observer.Report(value); }
    }

    private async Task CleanSelectedAsync()
    {
        var items = AllTiles.Where(t => t.IsSelected)
            .SelectMany(t => t.Items)
            .Where(i => i.CanClean && i.EstimatedSizeBytes > 0)
            .ToList();
        if (items.Count == 0)
        {
            return;
        }

        await RunCleanAsync(items, "正在清理");
    }

    /// <summary>FR-CLEAN-06 一键清理：取默认勾选（High 系统项 + 浏览器缓存），仍经 TRUST-02 预演。</summary>
    private async Task OneClickCleanAsync()
    {
        var items = AllTiles.Where(t => t.DefaultSelected)
            .SelectMany(t => t.Items)
            .Where(i => i.CanClean && i.EstimatedSizeBytes > 0)
            .ToList();
        if (items.Count == 0)
        {
            return;
        }

        await RunCleanAsync(items, "一键清理");
    }

    private CleanupTileViewModel? _cleaningTile;

    internal async Task RunCleanAsync(IReadOnlyList<JunkItem> items, string actionLabel)
    {
        if (IsBusy || items.Count == 0)
        {
            return;
        }

        items = items.ToArray();
        var targetGroups = items.GroupBy(CleanupBatchScope.TargetKey, StringComparer.OrdinalIgnoreCase).ToArray();
        using var cleanCts = new CancellationTokenSource();
        _cleanCts = cleanCts;
        ExecutionDetails = string.Empty;
        IsCleaning = true;
        var tileByItem = BuildTileMap();
        var killBrowsers = KillRunningBrowsers;
        try
        {
            OperationResult? result = null;
            while (result is null)
            {
                // 与服务按规范目标分组；关闭浏览器动作排在去重后的清理动作之前。
                var killCount = killBrowsers
                    ? items.Where(i => i.Browser is not null)
                        .Select(i => i.Browser!.Value).Distinct().Count()
                    : 0;
                var finished = false;
                var activeTile = (CleanupTileViewModel?)null;
                SetCleaningTile(tileByItem.GetValueOrDefault(items[0].ItemId));
                StatusText = $"{actionLabel}中…";

                var progress = new Progress<OperationProgress>(p =>
                {
                    if (finished || cleanCts.IsCancellationRequested)
                    {
                        return;
                    }

                    switch (p.Stage)
                    {
                        case OperationStage.Snapshot:
                            StatusText = $"{actionLabel}：正在生成回滚快照…";
                            break;
                        case OperationStage.Executing:
                            var index = p.CurrentActionIndex - killCount;
                            if (p.CurrentActionIndex >= 0 && index < 0)
                            {
                                activeTile = null;
                                SetCleaningTile(null);
                                StatusText = $"{actionLabel}：正在关闭浏览器（{p.CurrentActionIndex + 1}/{killCount}）";
                                break;
                            }
                            if (index < 0 || index >= targetGroups.Length)
                            {
                                activeTile = null;
                                SetCleaningTile(null);
                                StatusText = $"{actionLabel}：{OperationProgressPresentation.Format(p)}";
                                break;
                            }

                            var tile = targetGroups[index].Select(item => tileByItem.GetValueOrDefault(item.ItemId)).FirstOrDefault(candidate => candidate is not null);
                            if (!ReferenceEquals(tile, activeTile))
                            {
                                activeTile = tile;
                                SetCleaningTile(tile);
                            }
                            StatusText = $"{actionLabel}中：{tile?.Name ?? "文件"}（{index + 1}/{targetGroups.Length}）";
                            break;
                        case OperationStage.RollingBack:
                            StatusText = "清理失败，正在回滚…";
                            break;
                        case OperationStage.Committing:
                        case OperationStage.Done:
                            SetCleaningTile(null);
                            break;
                    }
                });

                try
                {
                    result = await _cleanup.EnqueueCleanAsync(
                        items, new CleanOptions(killBrowsers), progress, cleanCts.Token);
                    finished = true;
                }
                catch (ApplicationRunningException ex)
                {
                    StatusText = $"尚未开始清理，请先关闭相关应用：{string.Join("、", ex.RunningApplications)}";
                    return;
                }
                catch (BrowserRunningException ex)
                {
                    finished = true;
                    SetCleaningTile(null);
                    var running = string.Join("、", ex.RunningBrowsers);
                    var answer = System.Windows.MessageBox.Show(
                        $"{running} 正在运行，清理浏览器缓存前需要先结束浏览器进程。\n\n是否结束浏览器并继续清理？",
                        "需要关闭浏览器",
                        System.Windows.MessageBoxButton.YesNo,
                        System.Windows.MessageBoxImage.Question);
                    if (answer != System.Windows.MessageBoxResult.Yes)
                    {
                        StatusText = "已取消：浏览器正在运行";
                        return;
                    }

                    // 用户同意后强制结束进程，并同步界面勾选
                    killBrowsers = true;
                    KillRunningBrowsers = true;
                    StatusText = $"{actionLabel}：正在结束浏览器进程…";
                }
                finally { finished = true; }
            }

            ExecutionDetails = OperationResultPresentation.Details(result);
            SetCleaningTile(null);
            if (result.Success)
            {
                StatusText = $"{actionLabel}完成，正在统计剩余空间…";
                var (freed, unverified) = await ApplyRemainingAsync(items, tileByItem);
                StatusText = $"{actionLabel}已执行，" + (freed is { } measured
                    ? $"已复核位置的计量减少 {BytesFormatter.Format(measured)}" : "已按本次清理范围复核剩余量")
                    + (unverified > 0 ? $"；{unverified} 个位置无法复核，请重新扫描" : string.Empty)
                    + OperationResultPresentation.WarningSuffix(result.Warnings);
            }
            else
            {
                var (_, unverified) = await ApplyRemainingAsync(items, tileByItem);
                StatusText = $"{DescribeFailure(result, cleanCts.IsCancellationRequested)}；已重新统计剩余量"
                    + (unverified > 0 ? $"；{unverified} 个位置无法复核，请重新扫描" : string.Empty);
            }
        }
        catch (OperationCanceledException) when (cleanCts.IsCancellationRequested)
        {
            SetCleaningTile(null);
            var (_, unverified) = await ApplyRemainingAsync(items, tileByItem);
            StatusText = "清理已取消，已重新统计剩余量"
                + (unverified > 0 ? $"；{unverified} 个位置无法复核，请重新扫描" : string.Empty);
        }
        catch (Exception ex)
        {
            SetCleaningTile(null);
            ExecutionDetails += (string.IsNullOrWhiteSpace(ExecutionDetails) ? string.Empty : Environment.NewLine + Environment.NewLine)
                + $"清理异常：{ex.Message}";
            var (_, unverified) = await ApplyRemainingAsync(items, tileByItem);
            StatusText = $"清理异常：{ex.Message}；已重新统计剩余量"
                + (unverified > 0 ? $"；{unverified} 个位置无法复核，请重新扫描" : string.Empty);
        }
        finally
        {
            SetCleaningTile(null);
            _cleanCts = null;
            IsCleaning = false;
            RefreshAggregates();
        }
    }

    private Dictionary<Guid, CleanupTileViewModel> BuildTileMap()
    {
        var map = new Dictionary<Guid, CleanupTileViewModel>();
        foreach (var tile in AllTiles)
        {
            foreach (var item in tile.Items)
            {
                map[item.ItemId] = tile;
            }
        }
        return map;
    }

    internal static string DescribeFailure(OperationResult result, bool cancellationRequested)
    {
        return OperationResultPresentation.Failure(result, "清理", cancellationRequested);
    }

    /// <summary>清理完成后重新测量每个垃圾项的剩余体积，卡片继续显示「剩余多少」。</summary>
    private async Task<(long? Freed, int Unverified)> ApplyRemainingAsync(
        IReadOnlyList<JunkItem> items,
        IReadOnlyDictionary<Guid, CleanupTileViewModel> tileByItem)
    {
        var freed = 0L;
        var remaining = new Dictionary<Guid, long>(items.Count);
        var verifiedScopes = new Dictionary<Guid, IReadOnlyList<string>?>(items.Count);
        var unverified = new HashSet<Guid>();
        var failures = new List<string>();
        var quickMeasurements = new Dictionary<string, (long? Bytes, IReadOnlyList<string>? Exclusions, string? Identity, bool FileOnly)>(StringComparer.OrdinalIgnoreCase);
        var deepMeasurements = new Dictionary<string, (long? Bytes, IReadOnlyList<string>? Exclusions, string? Identity, bool FileOnly)>(StringComparer.OrdinalIgnoreCase);
        using var verification = new CancellationTokenSource();
        _verificationCts = verification;
        OnPropertyChanged(nameof(CancelCleanButtonText));
        CancelCleanCommand.RaiseCanExecuteChanged();
        var verificationSlice = System.Diagnostics.Stopwatch.StartNew();
        var verifiedSinceYield = 0;
        var visited = 0;
        try
        {
            CleanupBatchScope.VerificationScope? scopes = null;
            try
            {
                scopes = await Task.Run(() => CleanupBatchScope.PrepareVerification(items, verification.Token), verification.Token);
            }
            catch (OperationCanceledException) when (verification.IsCancellationRequested) { }
            foreach (var item in items)
            {
                if (!verification.IsCancellationRequested
                    && (verifiedSinceYield >= 64 || verificationSlice.ElapsedMilliseconds >= 16))
                {
                    StatusText = $"正在复核剩余量（{visited}/{items.Count}）…";
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                    verifiedSinceYield = 0;
                    verificationSlice.Restart();
                }
                visited++;
                verifiedSinceYield++;
                if (verification.IsCancellationRequested)
                {
                    unverified.Add(item.ItemId);
                    continue;
                }
                var measurements = item.IncludesAlternateStreams ? deepMeasurements : quickMeasurements;
                var key = CleanupBatchScope.TargetKey(item);
                if (measurements.TryGetValue(key, out var previous)
                    && previous.Identity == item.ExpectedFileIdentity && previous.FileOnly == item.RequireFileTarget)
                {
                    if (previous.Bytes is { } known)
                    {
                        remaining[item.ItemId] = known;
                        verifiedScopes[item.ItemId] = previous.Exclusions;
                    }
                    else unverified.Add(item.ItemId);
                    continue;
                }
                try
                {
                    var scopedItem = scopes!.ForItem(item);
                    var left = await _cleanup.GetRemainingSizeAsync(scopedItem, verification.Token);
                    verification.Token.ThrowIfCancellationRequested();
                    if (left < 0) throw new IOException("剩余容量计量返回负数");
                    remaining[item.ItemId] = left;
                    verifiedScopes[item.ItemId] = scopedItem.ScanExcludedPaths;
                    measurements[key] = (left, verifiedScopes[item.ItemId], item.ExpectedFileIdentity, item.RequireFileTarget);
                    freed += Math.Max(0, item.EstimatedSizeBytes - left);
                }
                catch (OperationCanceledException) when (verification.IsCancellationRequested)
                {
                    unverified.Add(item.ItemId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or System.Security.SecurityException or OperationCanceledException)
                {
                    unverified.Add(item.ItemId);
                    measurements[key] = (null, null, item.ExpectedFileIdentity, item.RequireFileTarget);
                    if (failures.Count < 10) failures.Add($"{item.Target}：{ex.Message}");
                }
            }
        }
        finally
        {
            _verificationCts = null;
            OnPropertyChanged(nameof(CancelCleanButtonText));
            CancelCleanCommand.RaiseCanExecuteChanged();
        }

        foreach (var tile in tileByItem.Values.Distinct())
        {
            tile.ApplyRemaining(remaining, unverified, verifiedScopes);
        }

        foreach (var group in Groups)
        {
            group.RefreshSizes();
        }

        RefreshAggregates();
        OnPropertyChanged(nameof(IsEmpty));
        if (failures.Count > 0)
            ExecutionDetails += Environment.NewLine + Environment.NewLine + "剩余量复核失败（最多显示10项）："
                + Environment.NewLine + string.Join(Environment.NewLine, failures);
        return (CleanupBatchScope.CanCompareScanEstimates(items) ? freed : null, unverified.Count);
    }

    private void SetCleaningTile(CleanupTileViewModel? tile)
    {
        if (ReferenceEquals(_cleaningTile, tile))
        {
            return;
        }

        if (_cleaningTile is not null)
        {
            _cleaningTile.IsCleaning = false;
        }

        _cleaningTile = tile;
        if (tile is not null)
        {
            tile.IsCleaning = true;
        }
    }

    /// <summary>卡片勾选变化 → 刷新分组小计、全选态与顶部汇总。</summary>
    private void NotifySelectionChanged()
        => RefreshAggregates();

    private void RefreshAggregates()
    {
        OnPropertyChanged(nameof(TotalText));
        OnPropertyChanged(nameof(SelectedText));
        OnPropertyChanged(nameof(TotalBytes));
        OnPropertyChanged(nameof(SelectedBytes));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(DefaultSelectedCount));
        OnPropertyChanged(nameof(CleanButtonText));
        OnPropertyChanged(nameof(IncompleteLocationCount));
        OnPropertyChanged(nameof(TotalLabel));
        CleanCommand.RaiseCanExecuteChanged();
        OneClickCleanCommand.RaiseCanExecuteChanged();
    }

    private CleanupGroupViewModel GetOrCreateGroup(JunkItem item)
    {
        var isAppCache = item.Browser is null && IsAppCacheKind(item.Kind);
        var key = item.Browser?.ToString()
            ?? (isAppCache ? AppCacheGroupKey : SystemGroupKey);
        if (_groupMap.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var meta = item.Browser is null
            ? (isAppCache ? AppCacheMeta : SystemMeta)
            : BrowserMeta(item.Browser.Value);

        var group = new CleanupGroupViewModel(key, meta.Title, meta.Icon, meta.Accent, NotifySelectionChanged);
        _groupMap[key] = group;
        Groups.Add(group);
        OnPropertyChanged(nameof(IsEmpty));
        return group;
    }

    private static readonly GroupMeta SystemMeta =
        new("系统垃圾", SymbolRegular.Broom24, Color.FromRgb(0x18, 0xC0, 0xFF));

    private static readonly GroupMeta AppCacheMeta =
        new("应用与缓存", SymbolRegular.Storage24, Color.FromRgb(0xF5, 0x9E, 0x0B));

    /// <summary>应用/系统缓存类（对标同类工具「应用程序 / 缓存文件」分组）。</summary>
    private static bool IsAppCacheKind(JunkKind kind) => kind switch
    {
        JunkKind.PackageCache or JunkKind.AppCache or JunkKind.AppLogs or JunkKind.OfficeCache
            or JunkKind.WpsBackup or JunkKind.NuGetCache or JunkKind.WindowsUpdateCache
            or JunkKind.DeliveryOptimization or JunkKind.FontCache or JunkKind.IECache
            or JunkKind.TerminalServicesCache => true,
        _ => false
    };

    private static GroupMeta BrowserMeta(JunkBrowser browser) => browser switch
    {
        JunkBrowser.Edge => new("Edge 浏览器", SymbolRegular.Globe24, Color.FromRgb(0x38, 0xBD, 0xF8)),
        JunkBrowser.Chrome => new("Chrome 浏览器", SymbolRegular.Globe24, Color.FromRgb(0xFB, 0xBF, 0x24)),
        JunkBrowser.Firefox => new("Firefox 浏览器", SymbolRegular.Globe24, Color.FromRgb(0xFB, 0x92, 0x3C)),
        JunkBrowser.Brave => new("Brave 浏览器", SymbolRegular.Globe24, Color.FromRgb(0xFB, 0x71, 0x85)),
        JunkBrowser.Opera => new("Opera 浏览器", SymbolRegular.Globe24, Color.FromRgb(0xF8, 0x71, 0x71)),
        JunkBrowser.Vivaldi => new("Vivaldi 浏览器", SymbolRegular.Globe24, Color.FromRgb(0xEF, 0x44, 0x44)),
        _ => new("浏览器数据", SymbolRegular.Globe24, Color.FromRgb(0x5D, 0xD9, 0xFF))
    };

    /// <summary>垃圾类型 → 卡片名称（同一类型的多份文件聚合成一张卡片）。</summary>
    internal static string TitleFor(JunkKind kind) => kind switch
    {
        JunkKind.Temp => "用户临时文件",
        JunkKind.WindowsTemp => "Windows 临时文件",
        JunkKind.Prefetch => "预读取文件",
        JunkKind.ThumbnailCache => "缩略图与图标缓存",
        JunkKind.WindowsErrorReporting => "Windows 错误报告",
        JunkKind.MemoryDump => "内存转储文件",
        JunkKind.RecycleBin => "回收站",
        JunkKind.PackageCache => "安装包缓存",
        JunkKind.AppCache => "应用缓存",
        JunkKind.AppLogs => "应用日志",
        JunkKind.OfficeCache => "Office 缓存",
        JunkKind.WpsBackup => "WPS 备份与缓存",
        JunkKind.NuGetCache => "NuGet 包缓存",
        JunkKind.WindowsUpdateCache => "Windows 更新缓存",
        JunkKind.DeliveryOptimization => "传递优化缓存",
        JunkKind.FontCache => "字体缓存",
        JunkKind.IECache => "IE / 系统网络缓存",
        JunkKind.TerminalServicesCache => "远程桌面缓存",
        JunkKind.BrowserCache => "缓存",
        JunkKind.BrowserHistory => "历史记录",
        JunkKind.BrowserDownloads => "下载记录",
        JunkKind.BrowserCookies => "Cookie",
        JunkKind.BrowserFormData => "表单数据",
        JunkKind.BrowserPasswords => "已保存密码",
        JunkKind.BrowserOfflineData => "离线网页数据",
        _ => kind.ToString()
    };

    /// <summary>垃圾类型 → 卡片图标，便于分类墙快速识别。</summary>
    internal static SymbolRegular IconFor(JunkKind kind) => kind switch
    {
        JunkKind.Temp => SymbolRegular.Folder24,
        JunkKind.WindowsTemp => SymbolRegular.FolderOpen24,
        JunkKind.Prefetch => SymbolRegular.Rocket24,
        JunkKind.ThumbnailCache => SymbolRegular.Image24,
        JunkKind.WindowsErrorReporting => SymbolRegular.Warning24,
        JunkKind.MemoryDump => SymbolRegular.Document24,
        JunkKind.RecycleBin => SymbolRegular.Delete24,
        JunkKind.PackageCache => SymbolRegular.Folder24,
        JunkKind.AppCache => SymbolRegular.Storage24,
        JunkKind.AppLogs => SymbolRegular.Document24,
        JunkKind.OfficeCache => SymbolRegular.Document24,
        JunkKind.WpsBackup => SymbolRegular.Folder24,
        JunkKind.NuGetCache => SymbolRegular.Storage24,
        JunkKind.WindowsUpdateCache => SymbolRegular.Storage24,
        JunkKind.DeliveryOptimization => SymbolRegular.Storage24,
        JunkKind.FontCache => SymbolRegular.Document24,
        JunkKind.IECache => SymbolRegular.Globe24,
        JunkKind.TerminalServicesCache => SymbolRegular.Globe24,
        JunkKind.BrowserCache => SymbolRegular.Storage24,
        JunkKind.BrowserHistory => SymbolRegular.History24,
        JunkKind.BrowserDownloads => SymbolRegular.ArrowDownload24,
        JunkKind.BrowserCookies => SymbolRegular.LockClosed24,
        JunkKind.BrowserFormData => SymbolRegular.Document24,
        JunkKind.BrowserPasswords => SymbolRegular.LockClosed24,
        JunkKind.BrowserOfflineData => SymbolRegular.Globe24,
        _ => SymbolRegular.Folder24
    };

    private sealed record GroupMeta(string Title, SymbolRegular Icon, Color Accent);
}

/// <summary>垃圾分类分组：标题 + 小计（共/已选）+ 全选 + 折叠 + 卡片墙。</summary>
public sealed class CleanupGroupViewModel : ViewModelBase
{
    private readonly Action _onSelectionChanged;
    private readonly Dictionary<string, CleanupTileViewModel> _tilesByKind = new();
    private bool _isExpanded = true;
    private bool _addingItems;

    internal CleanupGroupViewModel(string key, string title, SymbolRegular icon, Color accent, Action onSelectionChanged)
    {
        Key = key;
        Title = title;
        Icon = icon;
        _onSelectionChanged = onSelectionChanged;
        AccentBrush = Freeze(new SolidColorBrush(accent));
        AccentSoftBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x3A, accent.R, accent.G, accent.B)));
    }

    public string Key { get; }
    public string Title { get; }
    public SymbolRegular Icon { get; }
    public Brush AccentBrush { get; }
    public Brush AccentSoftBrush { get; }

    public ObservableCollection<CleanupTileViewModel> Tiles { get; } = new();

    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }

    private readonly CleanupSummaryCache _totalSummaryCache = new();
    private readonly CleanupSummaryCache _selectedSummaryCache = new();
    private CleanupBatchScope.SizeSummary TotalSummary => _totalSummaryCache.Get(Tiles.SelectMany(tile => tile.Items));
    private CleanupBatchScope.SizeSummary SelectedSummary => _selectedSummaryCache.Get(Tiles.Where(tile => tile.IsSelected).SelectMany(tile => tile.Items));
    public long TotalBytes => TotalSummary.Bytes;
    public long SelectedBytes => SelectedSummary.Bytes;
    public int SelectedCount => Tiles.Where(tile => tile.IsSelected).SelectMany(tile => tile.Items)
        .Where(item => item.CanClean && item.EstimatedSizeBytes > 0).Select(CleanupBatchScope.TargetKey)
        .Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>分组小计文案：共 7.41 GB，已选 7.41 GB。</summary>
    public string SummaryText => $"共 {CleanupViewModel.FormatMeasuredSize(TotalBytes, Tiles.SelectMany(tile => tile.Items).Any(item => item.CanClean && !item.MeasurementComplete), TotalSummary.HasUnresolvedOverlap)}，已选 {CleanupViewModel.FormatMeasuredSize(SelectedBytes, Tiles.Where(tile => tile.IsSelected).SelectMany(tile => tile.Items).Any(item => item.CanClean && !item.MeasurementComplete), SelectedSummary.HasUnresolvedOverlap)}"
        + (TotalSummary.HasUnresolvedOverlap ? "（重叠范围待复核）" : "");

    /// <summary>分组内聚合后的文件总数（组头「N 项」）。</summary>
    public string ItemCountText => $"{Tiles.Sum(t => t.Items.Count)} 项"
        + (Tiles.SelectMany(tile => tile.Items).Count(item => !item.CanClean) is > 0 and var retained ? $"（{retained} 项保留）" : "");

    /// <summary>分组全选（部分勾选显示半选态）。</summary>
    public bool? IsAllSelected
    {
        get
        {
            var selectable = Tiles.Where(tile => tile.CanSelect).ToArray();
            return selectable.Length == 0 || selectable.All(tile => !tile.IsSelected) ? false
                : selectable.All(tile => tile.IsSelected) ? true : null;
        }
        set
        {
            if (value is null)
            {
                return;
            }

            foreach (var tile in Tiles)
            {
                tile.IsSelected = value.Value;
            }
        }
    }

    /// <summary>同一垃圾类型的多个文件聚合成一张卡片；新卡片按默认勾选提示初始化。</summary>
    internal void AddItem(JunkItem item)
        => AddItems([item]);

    internal void AddItems(IEnumerable<JunkItem> items)
    {
        _addingItems = true;
        try
        {
            foreach (var batch in items.GroupBy(item => item.Kind))
            {
                var kindKey = batch.Key.ToString();
                if (_tilesByKind.TryGetValue(kindKey, out var existing))
                {
                    existing.AddItems(batch);
                    continue;
                }
                var tile = new CleanupTileViewModel(
                    batch.Key,
                    CleanupViewModel.TitleFor(batch.Key),
                    AccentBrush,
                    AccentSoftBrush,
                    CleanupViewModel.IconFor(batch.Key),
                    OnTileChanged);
                tile.AddItems(batch);
                _tilesByKind[kindKey] = tile;
                Tiles.Add(tile);
                tile.IsSelected = tile.DefaultSelected;
            }
        }
        finally
        {
            _addingItems = false;
            OnTileChanged();
        }
    }

    /// <summary>清理完成后卡片剩余体积变化 → 刷新分组小计与顶部汇总。</summary>
    internal void RefreshSizes() => OnTileChanged();

    private void OnTileChanged()
    {
        if (_addingItems) return;
        OnPropertyChanged(nameof(ItemCountText));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedBytes));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(IsAllSelected));
        _onSelectionChanged();
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>垃圾卡片：图标 + 类型名 + 合计大小徽标 + 勾选态（同一类型的多个文件合并为一张卡片）。</summary>
public sealed class CleanupTileViewModel : ViewModelBase
{
    private readonly List<JunkItem> _items = new();
    private readonly Action _onSelectionChanged;
    private bool _isSelected;
    private bool _isCleaning;
    private bool _cleaned;

    internal CleanupTileViewModel(
        JunkKind kind,
        string name,
        Brush accentBrush,
        Brush accentSoftBrush,
        SymbolRegular icon,
        Action onSelectionChanged)
    {
        Kind = kind;
        Name = name;
        AccentBrush = accentBrush;
        AccentSoftBrush = accentSoftBrush;
        Icon = icon;
        _onSelectionChanged = onSelectionChanged;
    }

    public JunkKind Kind { get; }
    public string Name { get; }
    public SymbolRegular Icon { get; }
    public Brush AccentBrush { get; }
    public Brush AccentSoftBrush { get; }

    /// <summary>卡片聚合的全部垃圾项（清理时按项提交）。</summary>
    public IReadOnlyList<JunkItem> Items => _items;

    private readonly CleanupSummaryCache _sizeSummaryCache = new();
    private CleanupBatchScope.SizeSummary SizeSummary => _sizeSummaryCache.Get(_items);
    public long TotalBytes => SizeSummary.Bytes;
    public bool CanSelect => _items.Any(item => item.CanClean && item.EstimatedSizeBytes > 0);
    public string SizeText => _items.All(item => !item.CanClean) ? Kind == JunkKind.WpsBackup ? "备份保留" : "浏览器内清理"
        : _items.Any(item => !item.MeasurementComplete) && TotalBytes == 0 ? "待复核" : SizeSummary.HasUnresolvedOverlap
        ? $"至少 {BytesFormatter.Format(TotalBytes)}（重叠范围待复核）" : _items.Any(item => !item.MeasurementComplete)
        ? TotalBytes == 0 ? "待复核" : $"至少 {BytesFormatter.Format(TotalBytes)}"
        : _cleaned && TotalBytes > 0 ? $"剩余 {BytesFormatter.Format(TotalBytes)}" : BytesFormatter.Format(TotalBytes);

    /// <summary>清理中显示转圈提示；清理完成后全为空时显示「已清理」。</summary>
    public string MetaText => IsCleaning
        ? "清理中…"
        : _items.All(item => !item.CanClean) ? Kind == JunkKind.WpsBackup ? "可能用于文档恢复" : "与书签共用数据库"
        : _items.Any(item => !item.MeasurementComplete) ? $"计量不完整 · {_items.Count} 个位置"
        : _cleaned && TotalBytes == 0
            ? _items.Any(item => !item.CanClean) ? "可清理项目已处理 · 保留项未删除" : "已清理"
            : (_cleaned ? $"仍有剩余 · {_items.Count} 个位置" : $"{_items.Count} 个位置")
                + (_items.Count(item => !item.CanClean) is > 0 and var retained ? $" · {retained} 个保留位置" : "");

    /// <summary>该卡片当前正在被清理（图标位显示 ProgressRing）。</summary>
    public bool IsCleaning
    {
        get => _isCleaning;
        internal set
        {
            if (Set(ref _isCleaning, value))
            {
                OnPropertyChanged(nameof(IsNotCleaning));
                OnPropertyChanged(nameof(MetaText));
            }
        }
    }

    public bool IsNotCleaning => !_isCleaning;

    /// <summary>默认勾选（FR-CLEAN-06 一键清理的取数口径）。</summary>
    public bool DefaultSelected => _items.Count > 0 && _items.All(i => i.DefaultSelected && i.CanClean && i.MeasurementComplete);

    public string TooltipText
    {
        get
        {
            var levels = string.Join("/", _items.Select(i => i.Verdict.Level).Distinct());
            var paths = string.Join("\n", _items.Take(3).Select(i => $"{i.Description}\n{i.Target}"));
            var more = _items.Count > 3 ? $"\n… 共 {_items.Count} 个位置" : string.Empty;
            var incomplete = _items.Count(item => !item.MeasurementComplete);
            var sizeBasis = _items.All(item => item.IncludesAlternateStreams) ? "文件逻辑大小（含备用数据流）"
                : _items.All(item => !item.IncludesAlternateStreams) ? "文件主数据大小（不含备用数据流）"
                : "混合快速与深入计量，建议统一模式重新扫描";
            return $"{Name}（{_items.Count} 个位置）\n{paths}{more}\n安全等级：{levels}\n计量口径：{sizeBasis}"
                + (incomplete > 0 ? $"\n{incomplete} 个位置计量不完整，显示的大小仅为已读部分，请重新扫描确认。" : string.Empty);
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value && !CanSelect) return;
            if (Set(ref _isSelected, value))
            {
                _onSelectionChanged();
            }
        }
    }

    internal void AddItem(JunkItem item)
        => AddItems([item]);

    internal void AddItems(IEnumerable<JunkItem> items)
    {
        var deselect = false;
        foreach (var item in items)
        {
            _items.Add(item);
            deselect |= !item.MeasurementComplete || !item.DefaultSelected || !item.CanClean;
        }
        if (deselect) IsSelected = false;
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(TotalBytes));
        OnPropertyChanged(nameof(DefaultSelected));
        OnPropertyChanged(nameof(TooltipText));
        OnPropertyChanged(nameof(MetaText));
    }

    /// <summary>清理完成后用实测剩余体积替换各项大小，卡片继续显示剩余多少。</summary>
    internal void ApplyRemaining(IReadOnlyDictionary<Guid, long> remaining, IReadOnlySet<Guid> unverified,
        IReadOnlyDictionary<Guid, IReadOnlyList<string>?>? verifiedScopes = null)
    {
        if (!_items.Any(item => remaining.ContainsKey(item.ItemId) || unverified.Contains(item.ItemId))) return;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (unverified.Contains(item.ItemId))
            {
                _items[i] = item with { EstimatedSizeBytes = 0, MeasurementComplete = false, DefaultSelected = false };
            }
            else if (remaining.TryGetValue(item.ItemId, out var left))
            {
                _items[i] = item with { EstimatedSizeBytes = left, MeasurementComplete = true,
                    ScanExcludedPaths = verifiedScopes is not null && verifiedScopes.TryGetValue(item.ItemId, out var scope) ? scope : item.ScanExcludedPaths };
            }
        }

        _cleaned = true;
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(TotalBytes));
        OnPropertyChanged(nameof(DefaultSelected));
        OnPropertyChanged(nameof(TooltipText));
        OnPropertyChanged(nameof(MetaText));

        // 已无剩余的文件不再参与「已选」，避免重复提交空项
        if ((TotalBytes == 0 || _items.Any(item => unverified.Contains(item.ItemId))) && IsSelected)
        {
            IsSelected = false;
        }
    }
}
