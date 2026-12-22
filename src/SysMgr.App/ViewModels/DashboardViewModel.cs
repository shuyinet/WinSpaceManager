using System.Collections.ObjectModel;
using System.Windows.Media;
using SysMgr.Modules;
using SysMgr.Modules.Cleanup;

namespace SysMgr.App.ViewModels;

/// <summary>
/// 仪表盘首页 ViewModel。聚合扫描：C 盘分析 + 垃圾统计 + 软件清单 → 健康分与状态卡片。
/// </summary>
public sealed class DashboardViewModel : ViewModelBase
{
    private readonly SysMgrServices _services;
    private bool _isScanning;
    private CancellationTokenSource? _scanCts;
    private int _healthScore;
    private string _statusLine = "尚未体检 · 点击「开始体检」查看系统状态";
    private string _rating = "未体检";
    private int _riskCount;
    private long _recoverableBytes;
    private int _softwareCount;
    private long _cDriveFreeBytes;
    private double _scanPercent;
    private string _scanPhase = string.Empty;
    private bool _hasResult;
    private int? _startupCount;
    public string StartupDisplay => HasResult ? _startupCount is { } count ? $"{count} 项" : "未确认" : "—";
    public string StartupNumber => HasResult ? _startupCount?.ToString() ?? "未确认" : "—";
    public string StartupUnit => HasResult && _startupCount.HasValue ? "项" : string.Empty;
    public string RiskUnit => HasResult ? "项" : string.Empty;
    public string SoftwareUnit => HasResult ? "个" : string.Empty;
    private string _startupHint = "体检后显示检测到的启动项目，包含启用和禁用项目";
    public string StartupHint { get => _startupHint; private set => Set(ref _startupHint, value); }

    public DashboardViewModel(SysMgrServices services)
    {
        _services = services;
        CancelScanCommand = new RelayCommand(_ => _scanCts?.Cancel(), _ => IsScanning);
        QuickScanCommand = new AsyncRelayCommand(_ => ScanAsync(), _ => !IsScanning);
        NavigateCommand = new RelayCommand(p => Navigate((QuickEntry)p!));
    }

    /// <summary>请求导航到目标页面（页面层订阅）。</summary>
    public event Action<Type>? NavigateRequested;

    public ObservableCollection<DashboardDisk> Disks { get; } = new();
    private string _diskStatus = "体检后显示磁盘空间";
    public string DiskStatus { get => _diskStatus; private set => Set(ref _diskStatus, value); }

    private static IReadOnlyList<DashboardDisk> ReadDisks(CancellationToken ct)
    {
        var disks = new List<DashboardDisk>();
        foreach (var drive in System.IO.DriveInfo.GetDrives())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (drive.DriveType != System.IO.DriveType.Fixed || !drive.IsReady) continue;
                var total = drive.TotalSize;
                var free = drive.TotalFreeSpace;
                disks.Add(new(drive.Name, total, free, null));
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
                or System.Security.SecurityException)
            { disks.Add(new(drive.Name, 0, 0, "无法读取容量")); }
        }
        return disks;
    }

    public ObservableCollection<QuickEntry> Entries { get; } = new()
    {
        new("清理系统垃圾", "清理临时文件与缓存\n释放磁盘空间", Wpf.Ui.Controls.SymbolRegular.Broom24, typeof(Views.CleanupPage)),
        new("分析磁盘占用", "查看磁盘空间分布\n定位较大的文件", Wpf.Ui.Controls.SymbolRegular.DataUsage24, typeof(Views.VisualizationPage)),
        new("迁移大文件", "迁移占用较大的文件\n释放系统盘空间", Wpf.Ui.Controls.SymbolRegular.Folder24, typeof(Views.MigrationPage)),
        new("管理已装软件", "查看已安装的软件\n按需卸载不常用应用", Wpf.Ui.Controls.SymbolRegular.AppsList24, typeof(Views.UninstallPage))
    };

    public bool IsScanning { get => _isScanning; private set { if (Set(ref _isScanning, value)) { QuickScanCommand.RaiseCanExecuteChanged(); CancelScanCommand.RaiseCanExecuteChanged(); OnPropertyChanged(nameof(CenterDisplay)); } } }

    public int HealthScore { get => _healthScore; private set { if (Set(ref _healthScore, value)) { OnPropertyChanged(nameof(ScoreBrush)); OnPropertyChanged(nameof(ScoreGlow)); OnPropertyChanged(nameof(CenterDisplay)); } } }

    public string StatusLine
    {
        get => _statusLine;
        private set
        {
            if (Set(ref _statusLine, value)) OnPropertyChanged(nameof(HasStatusDetails));
        }
    }
    public bool HasStatusDetails => StatusLine.Length > 80;
    public string Rating { get => _rating; private set => Set(ref _rating, value); }
    public int RiskCount { get => _riskCount; private set { if (Set(ref _riskCount, value)) OnPropertyChanged(nameof(RiskDisplay)); } }
    public long RecoverableBytes { get => _recoverableBytes; private set { if (Set(ref _recoverableBytes, value)) { OnPropertyChanged(nameof(RecoverableDisplay)); OnPropertyChanged(nameof(RecoverableNumber)); OnPropertyChanged(nameof(RecoverableUnit)); } } }
    public int SoftwareCount { get => _softwareCount; private set { if (Set(ref _softwareCount, value)) OnPropertyChanged(nameof(SoftwareDisplay)); } }
    public long CDriveFreeBytes { get => _cDriveFreeBytes; private set { if (Set(ref _cDriveFreeBytes, value)) OnPropertyChanged(nameof(CDriveFreeDisplay)); } }
    public double ScanPercent { get => _scanPercent; private set { if (Set(ref _scanPercent, value)) OnPropertyChanged(nameof(CenterDisplay)); } }
    public string ScanPhase { get => _scanPhase; private set => Set(ref _scanPhase, value); }
    public bool HasResult
    {
        get => _hasResult;
        private set
        {
            if (Set(ref _hasResult, value))
            {
                OnPropertyChanged(nameof(RiskDisplay));
                OnPropertyChanged(nameof(RecoverableDisplay));
                OnPropertyChanged(nameof(SoftwareDisplay));
                OnPropertyChanged(nameof(CDriveFreeDisplay));
                OnPropertyChanged(nameof(CenterDisplay));
                OnPropertyChanged(nameof(ScoreBrush));
                OnPropertyChanged(nameof(StartupDisplay));
                OnPropertyChanged(nameof(StartupNumber));
                OnPropertyChanged(nameof(StartupUnit));
                OnPropertyChanged(nameof(RiskUnit));
                OnPropertyChanged(nameof(SoftwareUnit));
                OnPropertyChanged(nameof(RecoverableNumber));
                OnPropertyChanged(nameof(RecoverableUnit));
            }
        }
    }

    public RelayCommand CancelScanCommand { get; }
    public AsyncRelayCommand QuickScanCommand { get; }
    public RelayCommand NavigateCommand { get; }

    /// <summary>圆环中心：扫描中显示进度百分比，否则显示健康分。</summary>
    public string CenterDisplay => IsScanning ? $"{Math.Round(ScanPercent)}" : HasResult ? HealthScore.ToString() : "—";

    /// <summary>状态卡数值：未体检显示占位符。</summary>
    public string RiskDisplay => HasResult ? RiskCount.ToString() : "—";
    public string RecoverableDisplay => HasResult ? Converters.BytesFormatter.Format(RecoverableBytes) : "—";
    public string RecoverableNumber => SplitCapacity(RecoverableDisplay).Number;
    public string RecoverableUnit => SplitCapacity(RecoverableDisplay).Unit;
    internal static (string Number, string Unit) SplitCapacity(string display)
    {
        var separator = display.LastIndexOf(' ');
        return separator > 0 ? (display[..separator], display[(separator + 1)..]) : (display, string.Empty);
    }
    public string SoftwareDisplay => HasResult ? SoftwareCount.ToString() : "—";
    public string CDriveFreeDisplay => HasResult ? Converters.BytesFormatter.Format(CDriveFreeBytes) : "—";

    /// <summary>健康分对应画刷（评级配色）。</summary>
    public Brush ScoreBrush => new SolidColorBrush(_healthScore switch
    {
        >= 85 => Color.FromRgb(0x23, 0xE3, 0xA0),
        >= 70 => Color.FromRgb(0x18, 0xC0, 0xFF),
        >= 55 => Color.FromRgb(0xFF, 0xB2, 0x3E),
        _ => Color.FromRgb(0xFF, 0x4D, 0x62)
    });

    public Color ScoreGlow => ((SolidColorBrush)ScoreBrush).Color;

    public void Navigate(QuickEntry entry) => NavigateRequested?.Invoke(entry.TargetPage);

    private async Task ScanAsync()
    {
        using var cts = new CancellationTokenSource();
        _scanCts = cts;
        IsScanning = true;
        Rating = "正在体检";
        ScanPercent = 0;

        ScanPhase = "正在并行分析磁盘、缓存与已安装软件…";
        var diskTask = Task.Run(() => ReadDisks(cts.Token), cts.Token);
        var startupTask = Task.Run(async () =>
        {
            try
            {
                var items = await _services.Startup.ScanAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                return (Count: (int?)items.Count, Hint: "检测到的启动项目总数，包含启用和禁用项目；详情见启动项管理");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { return (Count: (int?)null, Hint: $"启动项目未确认：{error.Message}"); }
        }, cts.Token);
        var analysisProgress = new Progress<ScanProgress>(_ => { if (ReferenceEquals(_scanCts, cts) && !cts.IsCancellationRequested) ScanPercent = Math.Max(ScanPercent, 30); });
        var junkProgress = new Progress<ScanProgress>(_ => { if (ReferenceEquals(_scanCts, cts) && !cts.IsCancellationRequested) ScanPercent = Math.Max(ScanPercent, 55); });
        var softwareProgress = new Progress<ScanProgress>(_ => { if (ReferenceEquals(_scanCts, cts) && !cts.IsCancellationRequested) ScanPercent = Math.Max(ScanPercent, 80); });
        var analysisTask = Task.Run(async () =>
        {


            return await _services.CSlim.AnalyzeCDriveAsync(analysisProgress, cts.Token);
        });

        var junkTask = Task.Run(async () =>
        {


            var count = 0;
            var bytes = 0L;
            await foreach (var item in _services.Cleanup.ScanJunkAsync(
                new JunkScope(null, null), junkProgress, cts.Token))
            {
                count++;
                bytes += item.EstimatedSizeBytes;
            }
            return (Count: count, Bytes: bytes);
        });

        var softwareTask = Task.Run(async () =>
        {


            var count = 0;
            await foreach (var _ in _services.Uninstall.ScanInstalledAsync(softwareProgress, cts.Token, measureMissingSizes: false))
            {
                count++;
            }
            return count;
        });

        try
        {
            await Task.WhenAll(analysisTask, junkTask, softwareTask, diskTask, startupTask);

            cts.Token.ThrowIfCancellationRequested();
            Disks.Clear();
            foreach (var disk in diskTask.Result) Disks.Add(disk);
            DiskStatus = Disks.Count == 0 ? "未发现可读取的固定磁盘" : "固定磁盘 · 已用 / 总容量";

            var analysis = analysisTask.Result;
            var junk = junkTask.Result;
            var software = softwareTask.Result;

            CDriveFreeBytes = analysis.FreeBytes;
            RiskCount = junk.Count;
            RecoverableBytes = junk.Bytes;
            SoftwareCount = software;
            _startupCount = startupTask.Result.Count;
            StartupHint = startupTask.Result.Hint;
            OnPropertyChanged(nameof(StartupDisplay));
            OnPropertyChanged(nameof(StartupNumber));
            OnPropertyChanged(nameof(StartupUnit));

            // 健康分算法（V1 启发式）：垃圾项 + C 盘压力
            var score = 100;
            score -= Math.Min(30, junk.Count * 2);
            var usedRatio = analysis.TotalBytes <= 0 ? 0
                : 1 - (double)analysis.FreeBytes / analysis.TotalBytes;
            if (usedRatio > 0.92) score -= 20;
            else if (usedRatio > 0.85) score -= 10;
            score = Math.Max(35, score);

            HealthScore = score;
            Rating = score switch
            {
                >= 85 => "状态优秀",
                >= 70 => "状态良好",
                >= 55 => "需要注意",
                _ => "风险较高"
            };
            StatusLine = $"{junk.Count} 项待处理 · 可释放 {Converters.BytesFormatter.Format(junk.Bytes)} · C 盘剩余 {Converters.BytesFormatter.Format(analysis.FreeBytes)}";
            ScanPercent = 100;
            HasResult = true;
        }
        catch (OperationCanceledException)
        {
            StatusLine = "体检已取消，保留上次完成的结果";
            Rating = HasResult ? "上次结果" : "未体检";
        }
        catch (Exception ex)
        {
            Rating = "体检未完成";
            StatusLine = $"体检失败：{ex.Message}";
        }
        finally
        {
            _scanCts = null;
            IsScanning = false;
            ScanPhase = string.Empty;
        }
    }
}

/// <summary>仪表盘快捷入口。</summary>
public sealed record DashboardDisk(string Name, long TotalBytes, long FreeBytes, string? Error)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedPercent => Error is null && TotalBytes > 0 ? Math.Clamp(100.0 * UsedBytes / TotalBytes, 0, 100) : 0;
    public string CapacityText => Error ?? $"{Converters.BytesFormatter.Format(UsedBytes)} / {Converters.BytesFormatter.Format(TotalBytes)}";
    public string FreeText => Error is null ? $"可用 {Converters.BytesFormatter.Format(FreeBytes)}" : "容量未知";
    public string PercentText => Error is null ? $"{UsedPercent:0}%" : "—";
}

/// <summary>仪表盘快捷入口。</summary>
public sealed record QuickEntry(
    string Title,
    string Subtitle,
    Wpf.Ui.Controls.SymbolRegular Icon,
    Type TargetPage);
