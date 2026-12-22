using System.Collections.ObjectModel;
using System.Linq;
using SysMgr.Core.Queue;
using SysMgr.Core.Safety;
using SysMgr.Modules;
using SysMgr.Modules.Residual;

namespace SysMgr.App.ViewModels;

/// <summary>
/// 残留清除页 ViewModel（FR-RESIDUAL-01/02）。
/// 用户输入软件关键词 → 五维度残留扫描 → 按安全等级默认勾选 → 勾选项入队清除（TRUST-02 预演）。
/// </summary>
public sealed class ResidualViewModel : ViewModelBase
{
    private readonly IResidualService _residual;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _cleanCts;
    private bool _isScanning;
    private bool _isCleaning;
    private readonly Dictionary<SelectableResidualItem, bool> _observed = new();
    private int _selectedCount;
    private bool _batchSelection;
    private string _filterText = string.Empty;
    private string _filterQuery = string.Empty;
    private string _statusText = "输入软件名称后点「扫描残留」";
    private string _softwareName = string.Empty;

    public ResidualViewModel(SysMgrServices services) : this(services.Residual) { }

    internal ResidualViewModel(IResidualService residual)
    {
        _residual = residual;
        ItemsView = System.Windows.Data.CollectionViewSource.GetDefaultView(Items);
        ItemsView.Filter = value => value is SelectableResidualItem item && (_filterQuery.Length == 0
            || item.Item.Description.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase)
            || item.Item.Target.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase)
            || item.Item.MatchedBy.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase)
            || item.CategoryText.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase)
            || item.SafetyText.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase)
            || item.Item.Verdict.Reason.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase));
        ScanCommand = new AsyncRelayCommand(_ => ScanAsync(), _ => !IsBusy && !string.IsNullOrWhiteSpace(SoftwareName));
        CancelCommand = new RelayCommand(_ => CancelCurrent(), _ => IsBusy && (_cleanCts ?? _scanCts) is { IsCancellationRequested: false });
        CleanCommand = new AsyncRelayCommand(_ => CleanAsync(), _ => !IsBusy && _selectedCount > 0);
        SelectRecommendedCommand = new RelayCommand(_ => ChangeSelection(true), _ => !IsBusy && !ItemsView.IsEmpty);
        ClearSelectionCommand = new RelayCommand(_ => ChangeSelection(false), _ => !IsBusy && _selectedCount > 0);
        Items.CollectionChanged += (_, change) =>
        {
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                foreach (var item in _observed.Keys) item.PropertyChanged -= SelectionChanged;
                _observed.Clear();
                _selectedCount = 0;
            }
            if (change.OldItems is not null)
                foreach (SelectableResidualItem item in change.OldItems)
                { item.PropertyChanged -= SelectionChanged; if (_observed.Remove(item, out var selected) && selected) _selectedCount--; }
            if (change.NewItems is not null)
                foreach (SelectableResidualItem item in change.NewItems)
                    if (_observed.TryAdd(item, item.IsSelected)) { item.PropertyChanged += SelectionChanged; if (item.IsSelected) _selectedCount++; }
            RefreshSelection();
        };
    }

    private void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(SelectableResidualItem.IsSelected) || sender is not SelectableResidualItem item
            || !_observed.TryGetValue(item, out var previous) || previous == item.IsSelected) return;
        _observed[item] = item.IsSelected;
        _selectedCount += item.IsSelected ? 1 : -1;
        if (!_batchSelection) RefreshSelection();
    }

    public System.ComponentModel.ICollectionView ItemsView { get; }
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (!Set(ref _filterText, value ?? string.Empty)) return;
            _filterQuery = _filterText.Trim();
            ItemsView.Refresh();
            SelectRecommendedCommand.RaiseCanExecuteChanged();
        }
    }
    public string SelectionSummary => $"共 {Items.Count} 项，已勾选 {_selectedCount} 项";
    public RelayCommand SelectRecommendedCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    private void RefreshSelection()
    {
        OnPropertyChanged(nameof(SelectionSummary));
        CleanCommand.RaiseCanExecuteChanged();
        SelectRecommendedCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
    }
    private void ChangeSelection(bool recommended)
    {
        _batchSelection = true;
        try
        {
            var candidates = recommended ? ItemsView.Cast<SelectableResidualItem>().ToArray() : Items.ToArray();
            foreach (var item in candidates) item.IsSelected = recommended && item.IsRecommended;
        }
        finally { _batchSelection = false; RefreshSelection(); }
    }

    private void CancelCurrent()
    {
        StatusText = _cleanCts is null ? "正在停止扫描…" : "正在停止清除，等待执行和恢复结束…";
        (_cleanCts ?? _scanCts)?.Cancel();
        CancelCommand.RaiseCanExecuteChanged();
    }

    public bool IsBusy => IsScanning || _isCleaning;
    public bool CanEditSelection => !IsBusy;

    private void RefreshBusy()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanEditSelection));
        ScanCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        CleanCommand.RaiseCanExecuteChanged();
        SelectRecommendedCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
    }

    public ObservableCollection<SelectableResidualItem> Items { get; } = new();

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (Set(ref _isScanning, value))
            {
                RefreshBusy();
            }
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public string SoftwareName
    {
        get => _softwareName;
        set
        {
            if (Set(ref _softwareName, value))
            {
                ScanCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AsyncRelayCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncRelayCommand CleanCommand { get; }

    /// <summary>供卸载页联动：直接带目标触发扫描。</summary>
    public async Task ScanForAsync(ResidualScanTarget target)
    {
        if (IsBusy) return;
        SoftwareName = target.DisplayName;
        await ScanCoreAsync(target);
    }

    private Task ScanAsync()
        => ScanCoreAsync(new ResidualScanTarget(Guid.NewGuid(), SoftwareName.Trim(), null, null));

    private async Task ScanCoreAsync(ResidualScanTarget target)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _scanCts = cancellation;
        IsScanning = true;
        Items.Clear();
        StatusText = "正在扫描软件残留…";
        var progress = new ScanCapture(new Progress<ScanProgress>(p =>
        { if (ReferenceEquals(_scanCts, cancellation) && !cancellation.IsCancellationRequested)
            StatusText = $"扫描中… 已发现 {p.ScannedCount} 项 {p.CurrentPath ?? string.Empty}"; }));
        try
        {
            var options = new ResidualScanOptions(null, null);
            await foreach (var item in _residual.ScanResidualAsync(target, options, progress, cancellation.Token))
            {
                cancellation.Token.ThrowIfCancellationRequested();
                Items.Add(new SelectableResidualItem(item, item.Verdict.Level == SafetyLevel.High
                    && (item.Category != ResidualCategory.File || item.EstimatedSizeBytes is not null)));
            }
            cancellation.Token.ThrowIfCancellationRequested();
            var totalBytes = Items.Sum(i => i.Item.EstimatedSizeBytes ?? 0);
            StatusText = progress.Last is { UnreadableCount: > 0 } report
                ? $"扫描不完整，已发现 {Items.Count} 项；{report.UnreadableCount} 个位置未完成检查：{string.Join("；", report.UnreadableSamples ?? [])}"
                : $"共 {Items.Count} 项，文件已计量 {Converters.BytesFormatter.Format(totalBytes)}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = $"已取消，已加载 {Items.Count} 项";
        }
        catch (Exception ex) { StatusText = $"扫描未完成，已加载 {Items.Count} 项：{ex.Message}"; }
        finally
        {
            _scanCts = null;
            IsScanning = false;
        }
    }

    internal async Task CleanAsync()
    {
        if (IsBusy) return;
        var submitted = Items.Where(i => i.IsSelected).ToList();
        var selected = submitted.Select(i => i.Item).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        StatusText = $"正在清除 {selected.Count} 项残留…";
        using var cancellation = new CancellationTokenSource();
        _cleanCts = cancellation;
        _isCleaning = true;
        RefreshBusy();
        var finished = false;
        var progress = new Progress<OperationProgress>(p =>
        { if (!finished && !cancellation.IsCancellationRequested) StatusText = $"清除中：{OperationProgressPresentation.Format(p)}"; });
        try
        {
            var result = await _residual.EnqueueCleanupAsync(
                selected, new ResidualCleanupOptions(false), progress, cancellation.Token);
            finished = true;
            var warning = OperationResultPresentation.WarningSuffix(result.Warnings);
            StatusText = result.Success ? $"清除已执行：{selected.Count} 项" + warning
                : OperationResultPresentation.Failure(result, "清除", cancellation.IsCancellationRequested);
            if (result.Success && warning.Length == 0)
            {
                foreach (var vm in submitted)
                {
                    Items.Remove(vm);
                }
            }
            else StatusText += "；保留项目供复查，请重新扫描确认";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { StatusText = "清除已停止，已等待执行和恢复结束；请重新扫描确认"; }
        catch (Exception ex)
        {
            StatusText = $"清除异常：{ex.Message}";
        }
        finally
        {
            finished = true;
            foreach (var item in submitted) item.IsSelected = false;
            _cleanCts = null;
            _isCleaning = false;
            RefreshBusy();
        }
    }

    private sealed class ScanCapture(IProgress<ScanProgress> observer) : IProgress<ScanProgress>
    {
        public ScanProgress? Last { get; private set; }
        public void Report(ScanProgress value) { Last = value; observer.Report(value); }
    }
}

/// <summary>带勾选状态的残留项包装（UI 绑定用）。</summary>
public sealed class SelectableResidualItem : ViewModelBase
{
    private bool _isSelected;

    public SelectableResidualItem(ResidualItem item, bool isSelected)
    {
        Item = item;
        _isSelected = isSelected;
    }

    public ResidualItem Item { get; }

    public bool IsRecommended => Item.Verdict.Level == SafetyLevel.High
        && (Item.Category != ResidualCategory.File || Item.EstimatedSizeBytes is not null);
    public string CategoryText => Item.Category switch
    {
        ResidualCategory.File => "文件与目录", ResidualCategory.Registry => "注册表",
        ResidualCategory.Service => "服务", ResidualCategory.ScheduledTask => "计划任务",
        ResidualCategory.Startup => "启动项与快捷方式", _ => "其他"
    };
    public string SafetyText => Item.Verdict.Level switch
    { SafetyLevel.High => "建议清理", SafetyLevel.Medium => "需确认", SafetyLevel.Low => "谨慎处理", _ => "未评级" };
    public string SizeText => Item.EstimatedSizeBytes is { } bytes ? Converters.BytesFormatter.Format(bytes)
        : Item.Category == ResidualCategory.File ? "待计量" : "—";
    public string EvidenceText => $"{Item.Verdict.Reason}\n命中关键词：{Item.MatchedBy}\n{string.Join("\n", Item.Verdict.Evidence.Take(5))}";

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}
