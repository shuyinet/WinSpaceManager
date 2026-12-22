using System.Collections.ObjectModel;
using SysMgr.Core.Rollback;
using SysMgr.Core.Queue;

namespace SysMgr.App.ViewModels;

/// <summary>
/// 历史与回滚页 ViewModel。枚举 IRollbackEngine 历史，提供一键回滚。
/// </summary>
public sealed class HistoryViewModel : ViewModelBase
{
    private readonly IRollbackEngine _rollback;
    private readonly Func<Guid, IProgress<OperationProgress>?, CancellationToken, Task<RollbackResult>> _restore;
    private readonly HistoryEntries _entries = new();
    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _restoreCts;
    private int _restoreStarted;
    private string _searchText = string.Empty;
    private bool _isBusy;
    private string _statusText = string.Empty;
    private RollbackEntry? _selected;
    private string? _failureReportPath;

    public HistoryViewModel(SysMgrServices services) : this(services.Rollback, services.OpQueue.RestoreAsync) { }

    internal HistoryViewModel(IRollbackEngine rollback,
        Func<Guid, IProgress<OperationProgress>?, CancellationToken, Task<RollbackResult>>? restore = null)
    {
        _rollback = rollback;
        _restore = restore ?? ((id, progress, token) => rollback.RollbackAsync(id, progress, token));
        EntriesView = new System.Windows.Data.ListCollectionView(Entries)
        {
            CustomSort = Comparer<RollbackEntry>.Create((left, right) => right.CreatedAt.CompareTo(left.CreatedAt))
        };
        EntriesView.Filter = value => value is RollbackEntry entry && Matches(entry);
        RefreshCommand = new AsyncRelayCommand(_ => RefreshAsync(), _ => !IsBusy);
        CancelRefreshCommand = new RelayCommand(_ => CancelRefresh(),
            _ => _refreshCts is { IsCancellationRequested: false });
        CancelRestoreWaitCommand = new RelayCommand(_ => CancelRestoreWait(),
            _ => _restoreCts is { IsCancellationRequested: false } && Volatile.Read(ref _restoreStarted) == 0);
        RollbackCommand = new AsyncRelayCommand(_ => RollbackAsync(), _ => !IsBusy && CanRestore(Selected));
    }

    public ObservableCollection<RollbackEntry> Entries => _entries;
    public bool IsRefreshing => _refreshCts is not null;
    public bool IsRestoring => _restoreCts is not null;
    public System.ComponentModel.ICollectionView EntriesView { get; }
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!Set(ref _searchText, value)) return;
            EntriesView.Refresh();
            if (Selected is not null && !Matches(Selected)) Selected = null;
        }
    }

    private bool Matches(RollbackEntry entry)
    {
        var query = SearchText.Trim();
        return query.Length == 0 || entry.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
            || entry.ModuleId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || entry.OpId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
            || Converters.RollbackStatusConverter.Format(entry.Status).Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                RollbackCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string? FailureReportPath { get => _failureReportPath; private set => Set(ref _failureReportPath, value); }
    public ObservableCollection<string> Conflicts { get; } = new();

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public RollbackEntry? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
            {
                RollbackCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand CancelRefreshCommand { get; }
    public RelayCommand CancelRestoreWaitCommand { get; }
    public AsyncRelayCommand RollbackCommand { get; }

    internal async Task RefreshAsync()
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _refreshCts = cancellation;
        OnPropertyChanged(nameof(IsRefreshing));
        CancelRefreshCommand.RaiseCanExecuteChanged();
        IsBusy = true;
        try
        {
            StatusText = "正在读取操作记录…";
            await LoadEntriesAsync(cancellation.Token);
            StatusText = $"共 {Entries.Count} 条历史记录";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = $"刷新已取消，保留原有 {Entries.Count} 条记录";
        }
        catch (Exception ex)
        {
            StatusText = $"加载失败：{ex.Message}";
        }
        finally
        {
            _refreshCts = null;
            OnPropertyChanged(nameof(IsRefreshing));
            CancelRefreshCommand.RaiseCanExecuteChanged();
            IsBusy = false;
        }
    }

    private void CancelRefresh()
    {
        StatusText = "正在取消刷新…";
        _refreshCts?.Cancel();
        CancelRefreshCommand.RaiseCanExecuteChanged();
    }

    internal async Task RollbackAsync()
    {
        var selected = Selected;
        if (IsBusy || selected is null)
        {
            return;
        }
        if (!CanRestore(selected))
        {
            StatusText = "所选记录已结束恢复或没有支持的内容备份，请刷新后核对记录";
            return;
        }

        var opId = selected.OpId;
        using var cancellation = new CancellationTokenSource();
        _restoreCts = cancellation;
        Volatile.Write(ref _restoreStarted, 0);
        OnPropertyChanged(nameof(IsRestoring));
        CancelRestoreWaitCommand.RaiseCanExecuteChanged();
        IsBusy = true;
        Conflicts.Clear();
        FailureReportPath = null;
        var finished = false;
        var uiProgress = new Progress<OperationProgress>(value =>
        {
            if (finished || !ReferenceEquals(_restoreCts, cancellation) || cancellation.IsCancellationRequested) return;
            var description = OperationProgressPresentation.Format(value);
            StatusText = value.BytesTransferred is { } bytes
                ? description + $"（已处理 {Converters.BytesFormatter.Format(bytes)}"
                    + (value.TotalBytes is { } total ? $" / {Converters.BytesFormatter.Format(total)}）" : "）")
                : description;
            CancelRestoreWaitCommand.RaiseCanExecuteChanged();
        });
        var progress = new InlineRestoreProgress(value =>
        {
            if (!ReferenceEquals(_restoreCts, cancellation)) return;
            if (value.Stage == OperationStage.RollingBack) Interlocked.Exchange(ref _restoreStarted, 1);
            ((IProgress<OperationProgress>)uiProgress).Report(value);
        });
        try
        {
            StatusText = "正在等待当前操作结束并恢复…";
            var result = await Task.Run(() => _restore(opId, progress, cancellation.Token));
            finished = true;
            FailureReportPath = result.FailureReportPath;
            foreach (var conflict in result.Conflicts) Conflicts.Add(conflict);
            Selected = null;
            StatusText = result.Success ? "恢复流程已结束，正在刷新记录…" : "恢复未完成，正在刷新记录…";
            try { await LoadEntriesAsync(); }
            catch (Exception ex)
            {
                StatusText = (result.Success ? "恢复流程已结束" : $"恢复未完成：{result.Conflicts.Count} 项冲突")
                    + $"；历史列表刷新失败：{ex.Message}，请重新刷新记录";
                return;
            }
            StatusText = result.Success
                ? Entries.FirstOrDefault(entry => entry.OpId == opId)?.Status switch
                {
                    SnapshotStatus.RolledBackWithLimitations => "恢复流程已结束；此操作含无备份步骤，已删除的数据不能自动还原",
                    SnapshotStatus.RolledBack => "恢复完成",
                    _ => "恢复服务已返回成功，但历史状态尚未确认；请刷新记录并核对文件"
                }
                : $"恢复未完成：{result.Conflicts.Count} 项冲突，请查看下方详情";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && Volatile.Read(ref _restoreStarted) == 0)
        {
            StatusText = "已取消等待，尚未开始恢复";
        }
        catch (Exception ex)
        {
            StatusText = $"回滚异常：{ex.Message}";
        }
        finally
        {
            finished = true;
            _restoreCts = null;
            OnPropertyChanged(nameof(IsRestoring));
            CancelRestoreWaitCommand.RaiseCanExecuteChanged();
            IsBusy = false;
        }
    }

    private static bool CanRestore(RollbackEntry? entry)
        => entry is { Status: SnapshotStatus.Active or SnapshotStatus.Committed or SnapshotStatus.FailedNeedsManual,
            Strategy: RollbackStrategy.Copy or RollbackStrategy.VssShadow };

    private void CancelRestoreWait()
    {
        StatusText = "正在取消等待恢复…";
        _restoreCts?.Cancel();
        CancelRestoreWaitCommand.RaiseCanExecuteChanged();
    }

    private sealed class InlineRestoreProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }

    private async Task LoadEntriesAsync(CancellationToken ct = default)
    {
        var loaded = await Task.Run(async () =>
        {
            var entries = new List<RollbackEntry>();
            await foreach (var entry in _rollback.EnumerateHistoryAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                entries.Add(entry);
            }
            return entries;
        }, ct);
        ct.ThrowIfCancellationRequested();
        var selectedId = Selected?.OpId;
        _entries.ReplaceAll(loaded);
        Selected = selectedId is null ? null : loaded.FirstOrDefault(entry => entry.OpId == selectedId && Matches(entry));
    }

    private sealed class HistoryEntries : ObservableCollection<RollbackEntry>
    {
        public void ReplaceAll(IReadOnlyList<RollbackEntry> entries)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var entry in entries) Items.Add(entry);
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }
}
