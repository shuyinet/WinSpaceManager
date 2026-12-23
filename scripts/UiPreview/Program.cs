using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SysMgr.App.Views;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--compare")
        {
            CompareReference(args[1], args[2], args[3]);
            return;
        }
        double Option(string name, double fallback) => double.Parse(args.FirstOrDefault(arg => arg.StartsWith(name + "="))
            ?.Split('=')[1] ?? fallback.ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
        var width = Option("--width", 1168);
        var height = Option("--height", 960);
        var scale = Option("--scale", 1);
        if (width < 400 || height < 400 || scale < 1 || scale > 3) throw new ArgumentOutOfRangeException(nameof(args));
        // Only measure and render a detached Page: no Window, navigation or application startup.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var name in new[] { "Colors", "Brushes" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"pack://application:,,,/sysmgr;component/Themes/{name}.xaml") });
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Dark });
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/sysmgr;component/Themes/Controls.xaml") });
        var cleanup = args.Contains("--cleanup");
        Page page = cleanup ? new CleanupPage(new SysMgr.App.SysMgrServices(
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!))
            : args.Contains("--visualization") ? new VisualizationPage(null!)
            : args.Contains("--migration") ? new MigrationPage(null!)
            : args.Contains("--software-move") ? new SoftwareMovePage(null!)
            : args.Contains("--uninstall") ? new UninstallPage(null!)
            : args.Contains("--startup") ? new StartupPage(null!)
            : args.Contains("--cslim") ? new CSlimPage(null!)
            : args.Contains("--live") ? new LiveStreamPage((SysMgr.App.ViewModels.LiveStreamViewModel)null!)
            : args.Contains("--residual") ? new ResidualPage(new SysMgr.App.SysMgrServices(
                null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!))
            : args.Contains("--history") ? new HistoryPage(new SysMgr.App.ViewModels.HistoryViewModel((SysMgr.Core.Rollback.IRollbackEngine)null!))
            : args.Contains("--screenshot") ? new ScreenshotPage(null!)
            : args.Contains("--shred") ? new ShredPage(null!)
            : args.Contains("--settings") ? new SettingsPage(new SysMgr.App.SysMgrServices(
                null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!)) : new DashboardPage(null!);
        var content = (FrameworkElement)page.Content;
        page.Content = null;
        content.Resources.MergedDictionaries.Add(page.Resources);
        content.DataContext = page.DataContext;
        if (page is LiveStreamPage)
            content.DataContext = new
            {
                IsPaused = false, PauseButtonText = "暂停显示",
                Entries = new[] { new SysMgr.Core.Logging.OperationLogEntry(Guid.NewGuid(), DateTimeOffset.Now, "migration", "preview", "MoveFile", @"C:\preview-only\项目资料\年度归档.zip", null, @"D:\preview-only\归档", "Success", 1234, null) }
            };
        if (page is ScreenshotPage)
            content.DataContext = new ScreenshotPreviewData();
        if (page is VisualizationPage visualization && args.Contains("--result"))
        {
            var children = new[] { ("视频素材", 48, SysMgr.Modules.Visualization.VisFileKind.Video),
                ("项目文档", 24, SysMgr.Modules.Visualization.VisFileKind.Document),
                ("安装包", 16, SysMgr.Modules.Visualization.VisFileKind.Installer),
                ("图片", 12, SysMgr.Modules.Visualization.VisFileKind.Image) }
                .Select(item => new SysMgr.Modules.Visualization.TreemapNode(item.Item1, @"C:\preview-only\" + item.Item1,
                    true, (long)item.Item2 << 30, item.Item3, [], (long)item.Item2 << 30, 10, false, DateTimeOffset.Now, false)).ToArray();
            visualization.ViewModel.DrillInto(new("预览样例", @"C:\preview-only", true, 100L << 30,
                SysMgr.Modules.Visualization.VisFileKind.Other, children, 0, 0, false, DateTimeOffset.Now, false));
            visualization.ViewModel.SelectedNode = children[0];
        }
        if (cleanup && args.Contains("--result"))
        {
            var model = ((CleanupPage)page).ViewModel;
            var group = new SysMgr.App.ViewModels.CleanupGroupViewModel("preview-system", "系统垃圾（预览样例）",
                Wpf.Ui.Controls.SymbolRegular.Broom24, Color.FromRgb(70, 198, 173), () => { });
            SysMgr.Modules.Cleanup.JunkItem Item(SysMgr.Modules.Cleanup.JunkKind kind, long size, bool selected = true)
                => new(Guid.NewGuid(), kind, null, @"C:\preview-only\" + kind,
                    new(SysMgr.Core.Safety.SafetyLevel.High, "仅用于静态预览", []), size, selected, "静态样例，不执行清理");
            group.AddItems([
                Item(SysMgr.Modules.Cleanup.JunkKind.Temp, 2400L << 20),
                Item(SysMgr.Modules.Cleanup.JunkKind.WindowsTemp, 1200L << 20),
                Item(SysMgr.Modules.Cleanup.JunkKind.ThumbnailCache, 180L << 20, false),
                Item(SysMgr.Modules.Cleanup.JunkKind.MemoryDump, 95L << 20, false) with { MeasurementComplete = false }
            ]);
            model.Groups.Add(group);
            var retained = new SysMgr.App.ViewModels.CleanupGroupViewModel("preview-retained", "应用与缓存（预览样例）",
                Wpf.Ui.Controls.SymbolRegular.Storage24, Color.FromRgb(70, 198, 173), () => { });
            retained.AddItem(Item(SysMgr.Modules.Cleanup.JunkKind.WpsBackup, 300L << 20, false) with { CanClean = false });
            model.Groups.Add(retained);
        }
        if (page is CSlimPage slim && args.Contains("--result"))
        {
            slim.ViewModel.AnalysisCategories.Add(new(default, 48L << 30, "静态预览样例，不代表本机计量"));
            slim.ViewModel.LargeFiles.Add(new(new(@"C:\preview-only\年度项目资料\需要迁移的大型归档.zip", 12L << 30, DateTimeOffset.Now, SysMgr.Modules.CSlim.LargeFileKind.Installer), false));
            slim.ViewModel.WindowsResiduals.Add(new(new(SysMgr.Modules.CSlim.WindowsResidualKind.WindowsOld, @"C:\preview-only\Windows.old", 18L << 30, "预览样例：清除后无法回退上一 Windows 版本，请先确认。"), false));
        }
        if (page is ResidualPage residual && args.Contains("--result"))
        {
            residual.ViewModel.Items.Add(new(new(Guid.NewGuid(), Guid.NewGuid(), SysMgr.Modules.Residual.ResidualCategory.File,
                @"C:\preview-only\示例软件\缓存\旧版本安装资料", null,
                new(SysMgr.Core.Safety.SafetyLevel.High, "静态预览：已识别缓存目录", []), 320L << 20, "示例软件", "示例软件缓存目录（预览样例）"), false));
            residual.ViewModel.Items.Add(new(new(Guid.NewGuid(), Guid.NewGuid(), SysMgr.Modules.Residual.ResidualCategory.File,
                @"C:\preview-only\共享目录\需要人工核对的项目", null,
                new(SysMgr.Core.Safety.SafetyLevel.Low, "静态预览：可能关联其他软件，需要核对", []), null, "示例软件", "共享项目，需要核对（预览样例）"), false));
            ((DataGrid)residual.FindName("ResidualEntries")).SelectedItem = residual.ViewModel.Items[1];
        }
        if (page is HistoryPage history && args.Contains("--result"))
        {
            history.ViewModel.Entries.Add(new(Guid.NewGuid(), DateTimeOffset.Now, "migration", null,
                @"预览样例：将 C:\preview-only\项目归档\年度交付资料.zip 迁移至 D:\preview-only\归档", default, 12L << 30, SysMgr.Core.Rollback.SnapshotStatus.Committed));
            history.ViewModel.Selected = history.ViewModel.Entries[0];
        }
        if (page is UninstallPage uninstall && args.Contains("--result"))
        {
            uninstall.ViewModel.Items.Add(new(Guid.NewGuid(), "示例设计工具 - 项目协作与扩展组件", "示例发布者", "2026.1", DateTimeOffset.Now, 3200L << 20, @"C:\preview-only\DesignTool", null, default, false, false, null, false));
            uninstall.ViewModel.Items.Add(new(Guid.NewGuid(), "示例文档阅读器", "示例发布者", "1.0", null, null, @"C:\preview-only\Reader", null, default, false, true, null, false));
            uninstall.ViewModel.Selected = uninstall.ViewModel.Items[0];
        }
        if (page is StartupPage startup && args.Contains("--result"))
        {
            startup.ViewModel.Items.Add(new(new("preview-1", "示例同步工具", @"C:\preview-only\SyncTool\sync.exe --background", SysMgr.Modules.Startup.StartupItemKind.RegistryRun, "preview-only", "sample", true, SysMgr.Modules.Startup.StartupImpact.Low, false, false)));
            startup.ViewModel.Items.Add(new(new("preview-2", "项目自动备份与归档任务", @"C:\preview-only\BackupTools\backup.exe --profile project", SysMgr.Modules.Startup.StartupItemKind.ScheduledTaskLogon, "preview-only", null, false, SysMgr.Modules.Startup.StartupImpact.Unknown, false, false)));
            startup.ViewModel.SelectedItem = startup.ViewModel.Items[0];
        }
        if (page is MigrationPage migration && args.Contains("--result"))
        {
            migration.ViewModel.Groups.Add(new SysMgr.App.ViewModels.LargeFileGroupViewModel("视频与归档（预览样例）", [
                new(@"C:\preview-only\视频素材\年度项目交付最终审核版本.mp4", "年度项目交付最终审核版本.mp4", 12L << 30, SysMgr.Modules.Migration.LargeFileCategory.Other),
                new(@"C:\preview-only\项目备份\历史归档.zip", "历史归档.zip", 3200L << 20, SysMgr.Modules.Migration.LargeFileCategory.Other)
            ]));
        }
        if (page is SoftwareMovePage software && args.Contains("--result"))
        {
            software.ViewModel.Items.Add(new(new("示例设计工具（静态预览）", "示例发布者", "2026.1", @"C:\preview-only\DesignTool", 8L << 30, null)));
            software.ViewModel.Items.Add(new(new("项目开发环境与扩展组件", "示例发布者", "1.0", @"C:\preview-only\DeveloperTools", 1200L << 20, null, false)));
        }
        if (page is DashboardPage && args.Contains("--result"))
        {
            var model = (SysMgr.App.ViewModels.DashboardViewModel)page.DataContext;
            var scanning = args.Contains("--scanning");
            var failure = args.Contains("--error");
            content.DataContext = new
            {
                CenterDisplay = scanning ? "42" : "86", HealthScore = 86.0, Rating = scanning ? "正在体检" : failure ? "体检未完成" : "状态良好", IsScanning = scanning,
                ScanPhase = "正在并行分析磁盘、缓存与已安装软件…", ScanPercent = 42.0,
                HasStatusDetails = failure,
                ScoreBrush = app.Resources["AccentBrush"], StatusLine = failure
                    ? "体检失败：无法读取部分目录。上次完成的数据仍保留，请检查访问权限后重新体检。路径：C:\\Users\\示例用户\\Documents\\项目资料\\较长目录名称\\需要复核的文件夹。此消息为预览样例，不代表本机实际错误。"
                    : scanning ? "正在检查系统状态，请等待当前步骤完成；你可以随时取消本次体检。" : "发现 2 项可优化内容",
                RiskDisplay = "2", RiskUnit = "项", RecoverableDisplay = "12.8 GB", RecoverableNumber = "12.8", RecoverableUnit = "GB", SoftwareDisplay = "64", SoftwareUnit = "个",
                CDriveFreeDisplay = "60 GB", StartupDisplay = args.Contains("--partial") ? "未确认" : "8 项", StartupNumber = args.Contains("--partial") ? "未确认" : "8", StartupUnit = args.Contains("--partial") ? "" : "项", StartupHint = "预览样例", DiskStatus = "固定磁盘 · 已用 / 总容量",
                Disks = new[] { new SysMgr.App.ViewModels.DashboardDisk("C:\\", 256L << 30, 60L << 30, null),
                    new SysMgr.App.ViewModels.DashboardDisk("D:\\", 1024L << 30, 604L << 30, null),
                    new SysMgr.App.ViewModels.DashboardDisk("E:\\", 512L << 30, 332L << 30, args.Contains("--partial") ? "无法读取容量" : null) },
                model.Entries, QuickScanCommand = new SysMgr.App.ViewModels.RelayCommand(_ => { }, _ => !scanning),
                CancelScanCommand = new SysMgr.App.ViewModels.RelayCommand(_ => { }, _ => scanning), model.NavigateCommand
            };
        }
        content.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, new FontFamily("Microsoft YaHei UI"));
        content.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, 14.0);
        var host = new Border
        {
            Background = (Brush)app.Resources["WindowBrush"], Child = content,
            Width = width, Height = height, UseLayoutRounding = true
        };
        page.FontFamily = new FontFamily("Microsoft YaHei UI");
        page.FontSize = 14;
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();
        if (args.Contains("--expanded")) ExpandDetails(host);
        if (args.Contains("--bottom"))
        {
            FindScrollViewer(host)?.ScrollToEnd();
            host.UpdateLayout();
        }
        // Allow finite ring transitions to finish before capturing the detached content.
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(600) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        host.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(host);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var output = Path.GetFullPath(args.Length > 0 ? args[0] : "docs/ui/dashboard-render-empty.png");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using (var stream = File.Create(output)) encoder.Save(stream);
        var bounds = new Dictionary<string, object>();
        foreach (var name in new[] { "MainGrid", "HealthCard", "DiskSection", "QuickEntries", "MetricRisk", "MetricCapacity", "MetricSoftware", "MetricStartup" })
        {
            if (page.FindName(name) is not FrameworkElement element) continue;
            var point = element.TransformToAncestor(host).Transform(new Point());
            bounds[name] = new { x = point.X, y = point.Y, width = element.ActualWidth, height = element.ActualHeight };
        }
        File.WriteAllText(Path.ChangeExtension(output, ".layout.json"), System.Text.Json.JsonSerializer.Serialize(
            new { width, height, scale, mode = args.Contains("--scanning") ? "scanning" : args.Contains("--error") ? "error" : args.Contains("--result") ? "result" : "empty", bounds },
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(output);
        app.Shutdown();
    }

    private static void ExpandDetails(DependencyObject root)
    {
        if (root is Expander expander) expander.IsExpanded = true;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            ExpandDetails(VisualTreeHelper.GetChild(root, i));
    }

    private sealed class ScreenshotPreviewData
    {
        public string HotkeyText => "Ctrl + Alt + X";
        public bool HotkeyEnabled { get; set; }
        public int DelaySeconds { get; set; }
        public SysMgr.App.ViewModels.DelayOption[] DelayOptions => [new(0, "无延迟")];
        public string SaveDirectory => @"C:\preview-only\Screenshots";
        public string RecentSummary => "暂无截图";
        public string StatusText => "静态预览样例";
        public object[] Recent => [];
        public bool HasRecent => false;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer && viewer.ScrollableHeight > 0) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private static void CompareReference(string referencePath, string actualPath, string outputPath)
    {
        BitmapSource Read(string path)
        {
            using var input = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        }
        var reference = Read(referencePath);
        var actual = Read(actualPath);
        const int cropLeft = 272, cropTop = 50;
        if (reference.PixelWidth <= cropLeft || reference.PixelHeight <= cropTop) throw new ArgumentException("Reference crop outside image");
        var source = new byte[reference.PixelWidth * reference.PixelHeight * 4];
        var target = new byte[actual.PixelWidth * actual.PixelHeight * 4];
        reference.CopyPixels(source, reference.PixelWidth * 4, 0);
        actual.CopyPixels(target, actual.PixelWidth * 4, 0);
        long difference = 0, closePixels = 0;
        for (var y = 0; y < actual.PixelHeight; y++)
        for (var x = 0; x < actual.PixelWidth; x++)
        {
            var sx = cropLeft + (int)((x + 0.5) * (reference.PixelWidth - cropLeft) / actual.PixelWidth);
            var sy = cropTop + (int)((y + 0.5) * (reference.PixelHeight - cropTop) / actual.PixelHeight);
            var si = (sy * reference.PixelWidth + sx) * 4;
            var ti = (y * actual.PixelWidth + x) * 4;
            var maximum = 0;
            for (var channel = 0; channel < 3; channel++)
            {
                var delta = Math.Abs(source[si + channel] - target[ti + channel]);
                difference += delta;
                maximum = Math.Max(maximum, delta);
            }
            if (maximum <= 8) closePixels++;
        }
        var pixels = (long)actual.PixelWidth * actual.PixelHeight;
        var regions = new List<object>();
        using var layout = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(actualPath, ".layout.json")));
        foreach (var spec in new[] { ("MetricRisk", 742, 175, 346, 151), ("MetricCapacity", 1106, 175, 354, 151),
            ("MetricSoftware", 742, 348, 346, 182), ("MetricStartup", 1106, 348, 354, 182) })
        {
            var rectangle = layout.RootElement.GetProperty("bounds").GetProperty(spec.Item1);
            var scale = layout.RootElement.GetProperty("scale").GetDouble();
            var left = (int)Math.Round(rectangle.GetProperty("x").GetDouble() * scale);
            var top = (int)Math.Round(rectangle.GetProperty("y").GetDouble() * scale);
            var w = (int)Math.Round(rectangle.GetProperty("width").GetDouble() * scale);
            var h = (int)Math.Round(rectangle.GetProperty("height").GetDouble() * scale);
            long regionDifference = 0;
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var sx = spec.Item2 + (int)((x + 0.5) * spec.Item4 / w);
                var sy = spec.Item3 + (int)((y + 0.5) * spec.Item5 / h);
                var si = (sy * reference.PixelWidth + sx) * 4;
                var ti = ((top + y) * actual.PixelWidth + left + x) * 4;
                for (var channel = 0; channel < 3; channel++) regionDifference += Math.Abs(source[si + channel] - target[ti + channel]);
            }
            var sourceSample = ((spec.Item3 + 12) * reference.PixelWidth + spec.Item2 + 12) * 4;
            var actualSample = ((top + 12) * actual.PixelWidth + left + 12) * 4;
            regions.Add(new { name = spec.Item1, meanAbsoluteRgbDifference = regionDifference / (w * h * 3.0),
                referenceInteriorRgb = new int[] { source[sourceSample + 2], source[sourceSample + 1], source[sourceSample] },
                actualInteriorRgb = new int[] { target[actualSample + 2], target[actualSample + 1], target[actualSample] },
                referenceRectangle = new[] { spec.Item2, spec.Item3, spec.Item4, spec.Item5 }, actualRectangle = new[] { left, top, w, h } });
        }
        var report = new
        {
            regions,
            referencePath, actualPath, cropLeft, cropTop,
            referenceWidth = reference.PixelWidth, referenceHeight = reference.PixelHeight,
            actualWidth = actual.PixelWidth, actualHeight = actual.PixelHeight,
            meanAbsoluteRgbDifference = difference / (pixels * 3.0),
            fractionWithinEightPerChannel = closePixels / (double)pixels,
            note = "Reference content crop aligned by nearest-neighbor sampling, no image altered. Ignores title bar/sidebar. Different aspect ratios, typography rasterization, sample data, gradients and geometry all affect this number. Not a quality score or proof of pixel equality."
        };
        File.WriteAllText(outputPath, System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(File.ReadAllText(outputPath));
    }
}
