using System.Collections.ObjectModel;
using SysMgr.Core.Logging;

namespace SysMgr.App.ViewModels;

/// <summary>
/// 操作直播面板 ViewModel（FR-TRUST-01）。
/// 订阅 IOperationLogger.LiveStream，实时追加条目到集合。
/// 暂停仅停止渲染（停止 UI 追加），不中断落盘与广播。
/// </summary>
public sealed class LiveStreamViewModel : ViewModelBase, IDisposable
{
    private IDisposable? _subscription;
    private readonly IOperationLogger _logger;
    private bool _isPaused;
    private readonly object _pendingGate = new();
    private readonly Queue<OperationLogEntry> _pending = new();
    private bool _flushScheduled;

    public LiveStreamViewModel(SysMgrServices services)
    {
        ClearCommand = new RelayCommand(_ => Entries.Clear());
        TogglePauseCommand = new RelayCommand(_ => IsPaused = !IsPaused);
        _logger = services.Logger;
        Attach();
    }

    public void Attach()
    {
        if (_subscription is not null) return;
        _subscription = _logger.LiveStream.Subscribe(new LiveObserver(entry =>
        {
            var dispatcher = App.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            lock (_pendingGate)
            {
                if (_pending.Count >= 1000) _pending.Dequeue();
                _pending.Enqueue(entry);
                if (_flushScheduled) return;
                _flushScheduled = true;
            }
            dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(FlushPending));
        }));
    }

    private void FlushPending()
    {
        OperationLogEntry[] batch;
        lock (_pendingGate)
        {
            batch = _pending.ToArray();
            _pending.Clear();
            _flushScheduled = false;
        }
        if (IsPaused || _subscription is null) return;
        foreach (var entry in batch) Entries.Insert(0, entry);
        while (Entries.Count > 1000) Entries.RemoveAt(Entries.Count - 1);
    }
    public ObservableCollection<OperationLogEntry> Entries { get; } = new();

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (Set(ref _isPaused, value))
            {
                OnPropertyChanged(nameof(PauseButtonText));
            }
        }
    }

    public string PauseButtonText => IsPaused ? "继续滚动" : "暂停滚动";

    public RelayCommand ClearCommand { get; }
    public RelayCommand TogglePauseCommand { get; }

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
        lock (_pendingGate) _pending.Clear();
    }

    /// <summary>IObserver 包装（Core 零依赖无 System.Reactive 扩展）。</summary>
    private sealed class LiveObserver(Action<OperationLogEntry> onNext) : IObserver<OperationLogEntry>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(OperationLogEntry value) => onNext(value);
    }
}
