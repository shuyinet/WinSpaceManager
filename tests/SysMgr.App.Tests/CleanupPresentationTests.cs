using System.IO;
using System.Windows.Media;
using SysMgr.App.ViewModels;
using SysMgr.Core.Safety;
using SysMgr.Modules;
using SysMgr.Modules.Cleanup;
using SysMgr.Modules.Residual;
using Wpf.Ui.Controls;
using Xunit;

namespace SysMgr.App.Tests;

public sealed class CleanupPresentationTests
{
    [Fact]
    public Task MigrationDoesNotSubmitAfterCanceledDestinationValidationReturnsLate() => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submissions = 0;
        var notices = 0;
        var model = new MigrationViewModel(null!, null,
            migrate: (_, _, _) => { submissions++; return Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)); },
            showMessage: (_, _, _) => notices++,
            validateDestination: (_, _, _) => { entered.TrySetResult(); return validated.Task; }) { DestinationPath = @"D:\target" };
        var group = new LargeFileGroupViewModel("测试", [new(@"C:\sample\source.zip", "source.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive)]);
        model.Groups.Add(group);
        var item = Assert.Single(group.Items);
        item.IsSelected = true;
        var migration = model.MigrateItemsAsync([item]);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(model.CancelCommand.CanExecute(null));
        model.CancelCommand.Execute(null);
        validated.SetResult(@"D:\validated-target");
        await migration.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, submissions);
        Assert.Equal(0, notices);
        Assert.Same(item, Assert.Single(group.Items));
        Assert.True(item.IsSelected);
        Assert.Empty(model.Records);
        Assert.Contains("已取消", model.StatusText);
        Assert.False(model.IsBusy);
    });

    [Theory]
    [InlineData("identity", false)]
    [InlineData("identity", true)]
    [InlineData("identity-null", false)]
    [InlineData("identity-null", true)]
    [InlineData("file-only", false)]
    [InlineData("file-only", true)]
    public Task RemainingCacheDoesNotShareAcrossIdentityOrTypeRequirements(string mismatch, bool reverse)
        => RunOnDispatcherAsync(async () =>
    {
        var good = Item(JunkKind.AppLogs, 100) with
            { Target = @"C:\sample\same.log", ExpectedFileIdentity = mismatch == "identity" ? "current-id" : null };
        var bad = good with { ItemId = Guid.NewGuid(), Target = @"c:\SAMPLE\same.log",
            ExpectedFileIdentity = mismatch == "file-only" ? null : "stale-id", RequireFileTarget = mismatch == "file-only" };
        var calls = 0;
        var model = new CleanupViewModel(new FailedCleanup(false, false, remaining: (item, _) =>
        {
            calls++;
            return item.ItemId == bad.ItemId ? Task.FromException<long>(new IOException("identity/type mismatch")) : Task.FromResult(25L);
        }));
        var items = reverse ? new[] { bad, good } : new[] { good, bad };
        var group = Group();
        group.AddItems(items);
        model.Groups.Add(group);
        await model.RunCleanAsync(items, "测试清理");
        Assert.Equal(2, calls);
        var tile = Assert.Single(group.Tiles);
        var verified = tile.Items.Single(item => item.ItemId == good.ItemId);
        var unverified = tile.Items.Single(item => item.ItemId == bad.ItemId);
        Assert.True(verified.MeasurementComplete);
        Assert.Equal(25L, verified.EstimatedSizeBytes);
        Assert.False(unverified.MeasurementComplete);
        Assert.Contains("1 个位置无法复核", model.StatusText);
        Assert.Contains("identity/type mismatch", model.ExecutionDetails);
        Assert.False(tile.IsSelected);
    });

    [Fact]
    public Task CleanupCancellationBeforeScopePreparationMarksEveryItemUnverified() => RunOnDispatcherAsync(async () =>
    {
        var measurements = 0;
        var items = Enumerable.Range(0, 1000).Select(i => Item(JunkKind.AppLogs, 10) with
            { Target = @"C:\sample\logs\" + i + ".log" }).ToArray();
        var model = new CleanupViewModel(new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            remaining: (_, _) => { measurements++; return Task.FromResult(0L); }));
        var group = Group();
        group.AddItems(items);
        model.Groups.Add(group);
        model.PropertyChanged += (_, p) =>
        {
            if (p.PropertyName == nameof(model.CancelCleanButtonText) && model.CancelCleanButtonText == "停止复核")
                model.CancelCleanCommand.Execute(null);
        };
        await model.RunCleanAsync(items, "测试清理");
        Assert.Equal(0, measurements);
        Assert.False(model.IsCleaning);
        Assert.Contains("1000 个位置无法复核", model.StatusText);
        Assert.All(Assert.Single(group.Tiles).Items, item => Assert.False(item.MeasurementComplete));
        Assert.DoesNotContain("已清理", Assert.Single(group.Tiles).MetaText);
    });

    [Fact]
    public Task CleanupMeasurementAndPresentationSharePreparedScope() => RunOnDispatcherAsync(async () =>
    {
        var parent = Item(JunkKind.AppCache, 100) with { Target = @"C:\sample\cache", ScanExcludedPaths = [@"C:\sample\cache\keep"] };
        var child = Item(JunkKind.AppCache, 40) with { Target = parent.Target + "\\child", ScanExcludedPaths = [parent.Target + "\\child\\keep"] };
        var measured = new Dictionary<Guid, JunkItem>();
        var model = new CleanupViewModel(new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            remaining: (item, _) => { measured[item.ItemId] = item; return Task.FromResult(5L); }));
        var group = Group();
        group.AddItems([parent, child]);
        model.Groups.Add(group);
        await model.RunCleanAsync([parent, child], "测试清理");
        Assert.Contains(child.Target, measured[parent.ItemId].ScanExcludedPaths!);
        Assert.Contains(child.ScanExcludedPaths![0], measured[parent.ItemId].ScanExcludedPaths!);
        Assert.DoesNotContain(parent.Target, measured[child.ItemId].ScanExcludedPaths!);
        foreach (var item in Assert.Single(group.Tiles).Items)
        {
            Assert.Same(measured[item.ItemId].ScanExcludedPaths, item.ScanExcludedPaths);
            Assert.Equal(5, item.EstimatedSizeBytes);
        }
        Assert.False(model.IsBusy);
    });

    [Fact]
    public void CleanupBulkItemsCoalesceBindingsAndPreserveTotalsAndMixedSelection()
    {
        var callbacks = 0;
        var group = new CleanupGroupViewModel("test", "test", SymbolRegular.Folder24, Colors.Blue, () => callbacks++);
        var items = Enumerable.Range(0, 1024).Select(i => Item(JunkKind.AppLogs, 10) with
        {
            Target = @"C:\sample\logs\" + i + ".log",
            DefaultSelected = true
        }).ToArray();
        var summaries = 0;
        group.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(group.SummaryText)) { summaries++; _ = group.SummaryText; } };
        group.AddItems(items);
        Assert.Equal(1, callbacks);
        Assert.Equal(1, summaries);
        Assert.Equal(10240, group.TotalBytes);
        Assert.Equal(1024, group.SelectedCount);
        var tile = Assert.Single(group.Tiles);
        Assert.True(tile.IsSelected);
        var sizes = 0;
        tile.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(tile.SizeText)) { sizes++; _ = tile.SizeText; } };
        group.AddItems([
            items[0] with { ItemId = Guid.NewGuid(), Target = @"C:\sample\readonly", CanClean = false },
            items[0] with { ItemId = Guid.NewGuid(), Target = @"C:\sample\unknown", MeasurementComplete = false }
        ]);
        Assert.Equal(2, callbacks);
        Assert.Equal(2, summaries);
        Assert.Equal(1, sizes);
        Assert.False(tile.IsSelected);
        Assert.False(tile.DefaultSelected);
        Assert.Equal(1026, tile.Items.Count);
        Assert.Contains("计量不完整", tile.MetaText);
        Assert.Contains("1 项保留", group.ItemCountText);
        Assert.Equal(10250, group.TotalBytes);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    public Task CleanupScanFlushesTailBatchOnEveryExit(string outcome) => RunOnDispatcherAsync(async () =>
    {
        CleanupViewModel model = null!;
        var summaries = 0;
        async IAsyncEnumerable<JunkItem> Scan([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            for (var i = 0; i < 1000; i++)
                yield return Item(JunkKind.AppLogs, 10) with { Target = @"C:\sample\logs\" + i + ".log", DefaultSelected = true };
            if (outcome == "failure") throw new IOException("tail failure");
            if (outcome == "cancel")
            {
                model.CancelCommand.Execute(null);
                token.ThrowIfCancellationRequested();
            }
        }
        model = new CleanupViewModel(new FailedCleanup(false, false, scan: (_, _, t) => Scan(t)));
        model.Groups.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is null) return;
            foreach (CleanupGroupViewModel group in e.NewItems)
                group.PropertyChanged += (_, p) =>
                {
                    if (p.PropertyName != nameof(group.SummaryText)) return;
                    summaries++;
                    _ = group.SummaryText;
                    _ = model.TotalText;
                };
        };
        await model.ScanAsync();
        var tile = Assert.Single(Assert.Single(model.Groups).Tiles);
        Assert.Equal(1000, tile.Items.Count);
        Assert.Equal(10000, model.TotalBytes);
        Assert.Equal(1000, model.SelectedCount);
        Assert.False(model.IsBusy);
        Assert.InRange(summaries, 1, 1000);
        if (outcome == "failure") Assert.Contains("tail failure", model.ScanCoverageDetails);
        if (outcome == "cancel") Assert.Contains("已取消", model.ScanCoverageDetails);
    });

    [Fact]
    public Task CleanupScanProcessesQueuedCancelBeforeAnotherDisplayBatch() => RunOnDispatcherAsync(async () =>
    {
        var produced = 0;
        async IAsyncEnumerable<JunkItem> Scan()
        {
            await Task.CompletedTask;
            for (var i = 0; i < 5000; i++)
            {
                produced++;
                yield return Item(JunkKind.AppLogs, 10) with { Target = @"C:\sample\logs\" + i + ".log" };
            }
        }
        var model = new CleanupViewModel(new FailedCleanup(false, false, scan: (_, _, _) => Scan()));
        var cancelQueued = false;
        model.Groups.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is null || cancelQueued) return;
            cancelQueued = true;
            _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Input, new Action(() => model.CancelCommand.Execute(null)));
        };
        await model.ScanAsync();
        Assert.True(cancelQueued);
        Assert.InRange(produced, 1, 64);
        Assert.Equal(produced, Assert.Single(Assert.Single(model.Groups).Tiles).Items.Count);
        Assert.Equal(produced * 10L, model.TotalBytes);
        Assert.Contains("已取消", model.StatusText);
        Assert.False(model.IsBusy);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CleanupCoverageSurvivesCleaningAndFailedRescanThenClearsOnCompleteScan(bool cancel)
        => RunOnDispatcherAsync(async () =>
    {
        var attempt = 0;
        var samples = Enumerable.Range(0, 10).Select(i => @"C:\sample\unreadable-" + i + "：未扫描链接目标").ToArray();
        CleanupViewModel model = null!;
        model = new CleanupViewModel(new FailedCleanup(false, false,
            scan: (_, progress, token) => Scan(progress, token)));
        async IAsyncEnumerable<JunkItem> Scan(IProgress<ScanProgress>? progress, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            var current = ++attempt;
            await Task.CompletedTask;
            yield return Item(JunkKind.Temp);
            if (current == 1) progress?.Report(new(ScanPhase.Done, 1, null, null, null, 15, samples));
            if (current == 2)
            {
                progress?.Report(new(ScanPhase.Enumerating, 1, null, null, null, 1, ["new scan only"]));
                if (cancel)
                {
                    model.CancelCommand.Execute(null);
                    token.ThrowIfCancellationRequested();
                }
                throw new IOException("rescan failed");
            }
        }
        await model.ScanAsync();
        Assert.True(model.HasScanCoverageDetails);
        Assert.Contains("15 次未完成检查", model.ScanCoverageDetails);
        Assert.Contains("并非全部遗漏位置", model.ScanCoverageDetails);
        Assert.All(samples, sample => Assert.Contains(sample, model.ScanCoverageDetails));
        Assert.DoesNotContain(samples[9], model.StatusText);
        var coverage = model.ScanCoverageDetails;
        var previous = Assert.Single(model.Groups);
        await model.RunCleanAsync([Assert.Single(Assert.Single(previous.Tiles).Items)], "测试清理");
        Assert.Equal(coverage, model.ScanCoverageDetails);
        await model.ScanAsync();
        Assert.Same(previous, Assert.Single(model.Groups));
        Assert.Equal(coverage, model.ScanCoverageDetails);
        Assert.DoesNotContain("new scan only", model.ScanCoverageDetails);
        Assert.Contains("保留上次", model.StatusText);
        await model.ScanAsync();
        Assert.False(model.HasScanCoverageDetails);
        Assert.Empty(model.ScanCoverageDetails);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CleanupFirstInterruptedScanKeepsCoverageAndFullFailure(bool cancel) => RunOnDispatcherAsync(async () =>
    {
        var error = new string('错', 1200) + " error end";
        CleanupViewModel? model = null;
        async IAsyncEnumerable<JunkItem> Scan(IProgress<ScanProgress>? progress, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            progress?.Report(new(ScanPhase.Enumerating, 0, null, null, null, 1, ["unreadable path"]));
            if (cancel)
            {
                model!.CancelCommand.Execute(null);
                token.ThrowIfCancellationRequested();
            }
            if (!cancel) throw new IOException(error);
            yield break;
        }
        model = new CleanupViewModel(new FailedCleanup(false, false, scan: (_, p, t) => Scan(p, t)));
        await model.ScanAsync();
        Assert.True(model.HasScanCoverageDetails);
        Assert.Contains("unreadable path", model.ScanCoverageDetails);
        Assert.Contains(cancel ? "扫描已取消" : error, model.ScanCoverageDetails);
        Assert.False(model.IsBusy);
        Assert.Empty(model.Groups);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CleanupThrownErrorIsKeptWithVerificationDetailsAndResetsForNextRun(bool verificationFails)
        => RunOnDispatcherAsync(async () =>
    {
        var attempt = 0;
        var fullError = new string('错', 1200) + " execution error end";
        var service = new FailedCleanup(false, false,
            enqueue: _ => ++attempt == 1
                ? Task.FromException<SysMgr.Core.Queue.OperationResult>(new IOException(fullError))
                : Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            remaining: (_, _) => attempt == 1 && verificationFails
                ? Task.FromException<long>(new IOException("verification blocked")) : Task.FromResult(attempt == 1 ? 25L : 0L));
        var model = new CleanupViewModel(service);
        var item = Item(JunkKind.BrowserCache);
        var group = Group();
        group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync([item], "测试清理");
        Assert.True(model.HasExecutionDetails);
        Assert.Contains(fullError, model.ExecutionDetails);
        if (verificationFails)
        {
            Assert.Contains("verification blocked", model.ExecutionDetails);
            Assert.Contains("1 个位置无法复核", model.StatusText);
        }
        Assert.DoesNotContain("已清理", Assert.Single(group.Tiles).MetaText);
        Assert.False(model.IsCleaning);
        await model.RunCleanAsync([item], "再次清理");
        Assert.False(model.HasExecutionDetails);
        Assert.Empty(model.ExecutionDetails);
        Assert.False(model.IsCleaning);
    });

    [Theory]
    [InlineData(null, "历史状态尚未确认")]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.Committed, "历史状态尚未确认")]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.FailedNeedsManual, "历史状态尚未确认")]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.RolledBack, "恢复完成")]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.RolledBackWithLimitations, "含无备份步骤")]
    public Task HistorySuccessfulRestoreUsesRefreshedStatusInsteadOfAssumingComplete(SysMgr.Core.Rollback.SnapshotStatus? refreshed,
        string expected) => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "migration", null,
            "restore sample", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var source = new HistorySource([entry]);
        var model = new HistoryViewModel(source, (_, _, _) =>
        {
            source.CurrentEntries = refreshed is { } status ? [entry with { Status = status }] : [];
            return Task.FromResult(new SysMgr.Core.Rollback.RollbackResult(true, null, []));
        });
        model.Selected = entry;
        await model.RollbackAsync();
        Assert.Contains(expected, model.StatusText);
        if (refreshed is null or SysMgr.Core.Rollback.SnapshotStatus.Committed or SysMgr.Core.Rollback.SnapshotStatus.FailedNeedsManual)
        {
            Assert.DoesNotContain("恢复完成", model.StatusText);
            Assert.Contains("请刷新记录并核对文件", model.StatusText);
        }
        Assert.Null(model.Selected);
        Assert.False(model.IsBusy);
    });

    [Theory]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.RolledBack, SysMgr.Core.Rollback.RollbackStrategy.Copy)]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.RolledBackWithLimitations, SysMgr.Core.Rollback.RollbackStrategy.VssShadow)]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.Committed, SysMgr.Core.Rollback.RollbackStrategy.PathRecordOnly)]
    [InlineData((SysMgr.Core.Rollback.SnapshotStatus)999, SysMgr.Core.Rollback.RollbackStrategy.Copy)]
    [InlineData(SysMgr.Core.Rollback.SnapshotStatus.Committed, (SysMgr.Core.Rollback.RollbackStrategy)999)]
    public Task HistoryRejectsUnsupportedRestoreEvenWhenMethodCalledDirectly(SysMgr.Core.Rollback.SnapshotStatus status,
        SysMgr.Core.Rollback.RollbackStrategy strategy) => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "cleanup", null,
            "retained history", strategy, 100, status);
        var calls = 0;
        var model = new HistoryViewModel(new HistorySource([entry]), (_, _, _) =>
        {
            calls++;
            throw new InvalidOperationException("must not reach recovery service");
        });
        model.Selected = entry;
        Assert.False(model.RollbackCommand.CanExecute(null));
        await model.RollbackAsync();
        Assert.Equal(0, calls);
        Assert.Same(entry, model.Selected);
        Assert.Contains("请刷新后核对记录", model.StatusText);
        Assert.False(model.IsBusy);
        Assert.False(model.IsRestoring);
    });

    [Theory]
    [InlineData(SysMgr.Modules.CSlim.LargeFileKind.Video, "视频")]
    [InlineData(SysMgr.Modules.CSlim.LargeFileKind.Image, "图片")]
    [InlineData(SysMgr.Modules.CSlim.LargeFileKind.Document, "文档")]
    [InlineData(SysMgr.Modules.CSlim.LargeFileKind.Installer, "安装包与压缩包")]
    [InlineData(SysMgr.Modules.CSlim.LargeFileKind.Database, "数据库与虚拟磁盘")]
    [InlineData(SysMgr.Modules.CSlim.LargeFileKind.Other, "其他")]
    public Task CSlimChineseAndEnglishTypeFiltersKeepHiddenSelections(SysMgr.Modules.CSlim.LargeFileKind kind, string label)
        => RunOnDispatcherAsync(async () =>
    {
        var model = new CSlimViewModel(null!, null);
        var row = new SelectableLargeFile(new(@"C:\sample\chosen.bin", 10, DateTimeOffset.UtcNow, kind), false);
        var otherKind = kind == SysMgr.Modules.CSlim.LargeFileKind.Other ? SysMgr.Modules.CSlim.LargeFileKind.Video : SysMgr.Modules.CSlim.LargeFileKind.Other;
        var hidden = new SelectableLargeFile(new(@"C:\sample\hidden.bin", 20, DateTimeOffset.UtcNow, otherKind), true);
        model.LargeFiles.ReplaceAll([row, hidden]);
        Assert.Equal(label, row.KindText);
        model.LargeFileSearch = "  " + label + "  ";
        Assert.Same(row, Assert.Single(model.LargeFilesView.Cast<SelectableLargeFile>()));
        model.SelectVisibleLargeFilesCommand.Execute(null);
        Assert.True(row.IsSelected);
        Assert.True(hidden.IsSelected);
        Assert.Contains("已选 2 项", model.LargeFileSummary);
        model.ClearVisibleLargeFilesCommand.Execute(null);
        Assert.False(row.IsSelected);
        Assert.True(hidden.IsSelected);
        Assert.Contains("已选 1 项", model.LargeFileSummary);
        model.LargeFileSearch = kind.ToString().ToLowerInvariant();
        Assert.Same(row, Assert.Single(model.LargeFilesView.Cast<SelectableLargeFile>()));
        model.LargeFileSearch = "HIDDEN.BIN";
        Assert.Same(hidden, Assert.Single(model.LargeFilesView.Cast<SelectableLargeFile>()));
        model.LargeFileSearch = " ";
        Assert.Equal(2, model.LargeFilesView.Cast<SelectableLargeFile>().Count());
        await Task.CompletedTask;
    });

    [Fact]
    public void CompletedCacheInMixedTileStillReportsRetainedBackup()
    {
        var group = Group();
        var backup = Item(JunkKind.WpsBackup, 100) with { CanClean = false, Target = @"C:\backups" };
        var cache = Item(JunkKind.WpsBackup, 50) with { Target = @"C:\cache" };
        group.AddItem(backup);
        group.AddItem(cache);
        var tile = Assert.Single(group.Tiles);
        tile.IsSelected = true;
        tile.ApplyRemaining(new Dictionary<Guid, long> { [cache.ItemId] = 0 }, new HashSet<Guid>());
        Assert.Contains("保留项未删除", tile.MetaText);
        Assert.Equal(100, tile.Items.Single(item => item.ItemId == backup.ItemId).EstimatedSizeBytes);
        Assert.False(tile.IsSelected);
        Assert.False(tile.CanSelect);
        Assert.False(group.IsAllSelected);
        Assert.Equal(0, group.SelectedCount);
        Assert.Contains("1 项保留", group.ItemCountText);
    }

    [Fact]
    public void MixedCleanupGroupCountsOnlyActionableTargetsAndCanSelectAll()
    {
        var group = Group();
        group.AddItem(Item(JunkKind.WpsBackup) with { CanClean = false });
        group.AddItem(Item(JunkKind.WpsBackup, 50) with { Target = @"C:\cache", DefaultSelected = false });
        group.AddItem(Item(JunkKind.BrowserHistory) with { Browser = JunkBrowser.Firefox, CanClean = false });
        group.IsAllSelected = true;
        Assert.True(group.IsAllSelected);
        Assert.Equal(1, group.SelectedCount);
        Assert.Equal(50, group.SelectedBytes);
        Assert.Equal("3 项（2 项保留）", group.ItemCountText);
        Assert.Contains("1 个保留位置", group.Tiles.Single(tile => tile.Kind == JunkKind.WpsBackup).MetaText);
        group.AddItem(Item(JunkKind.AppCache, 20) with { Target = @"C:\other-cache", DefaultSelected = false });
        Assert.Null(group.IsAllSelected);
        group.IsAllSelected = true;
        Assert.Equal(2, group.SelectedCount);
        Assert.True(group.IsAllSelected);
        group.IsAllSelected = false;
        Assert.Equal(0, group.SelectedCount);
        Assert.False(group.IsAllSelected);
    }

    [Fact]
    public void WpsDocumentBackupsAreNotCountedAsReclaimableOrOfferedAsBrowserCleanup()
    {
        var group = Group();
        group.AddItem(Item(JunkKind.WpsBackup) with { CanClean = false });
        var tile = Assert.Single(group.Tiles);
        tile.IsSelected = true;
        Assert.False(tile.IsSelected);
        Assert.False(tile.DefaultSelected);
        Assert.False(tile.CanSelect);
        Assert.Equal(0, tile.TotalBytes);
        Assert.Equal("备份保留", tile.SizeText);
        Assert.Contains("文档恢复", tile.MetaText);
    }

    [Fact]
    public Task RecommendationReadFailureLeavesManualChoiceAvailableAndPageLoaded() => RunOnDispatcherAsync(async () =>
    {
        async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> EmptyInventory()
        {
            await Task.CompletedTask;
            yield break;
        }
        Task<string> Failed() => Task.FromException<string>(new IOException("drive disconnected"));
        var migration = new MigrationViewModel(null!, (_, _) => Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry>()),
            loadDefaultDestination: Failed);
        var software = new SoftwareMoveViewModel(null!, null, null, (_, _) => EmptyInventory(), loadDefaultDestination: Failed);
        await migration.EnsureLoadedAsync();
        await software.EnsureLoadedAsync();
        Assert.True(migration.HasScanned);
        Assert.True(software.HasScanned);
        Assert.False(migration.HasDestination);
        Assert.False(software.HasDestination);
        Assert.True(migration.CanEditSelection);
        Assert.True(software.CanEditSelection);
        migration.DestinationPath = @"E:\manual";
        software.DestinationPath = @"E:\manual";
        Assert.True(migration.HasDestination);
        Assert.True(software.HasDestination);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task DestinationRecommendationIsDeferredAndCannotOverwriteManualChoice(bool software, bool manual) => RunOnDispatcherAsync(async () =>
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resultsLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<string> Recommend() { calls++; return release.Task; }
        async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> EmptyInventory()
        {
            await Task.CompletedTask;
            yield break;
        }
        Func<Task> load;
        Func<string> read;
        Action<string> write;
        if (software)
        {
            var model = new SoftwareMoveViewModel(null!, null, null, (_, _) => EmptyInventory(), loadDefaultDestination: Recommend);
            model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.HasScanned) && model.HasScanned) resultsLoaded.TrySetResult(); };
            load = model.EnsureLoadedAsync;
            read = () => model.DestinationPath;
            write = value => model.DestinationPath = value;
        }
        else
        {
            var model = new MigrationViewModel(null!, (_, _) => Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry>()),
                loadDefaultDestination: Recommend);
            model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.HasScanned) && model.HasScanned) resultsLoaded.TrySetResult(); };
            load = model.EnsureLoadedAsync;
            read = () => model.DestinationPath;
            write = value => model.DestinationPath = value;
        }
        Assert.Equal(0, calls);
        var first = load();
        var second = load();
        Assert.Equal(1, calls);
        await resultsLoaded.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(first.IsCompleted);
        if (manual) write(@"E:\manual");
        release.SetResult(@"D:\recommended");
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(manual ? @"E:\manual" : @"D:\recommended", read());
    });

    [Fact]
    public Task SoftwareInventoryProgressDoesNotMoveBackward() => RunOnDispatcherAsync(async () =>
    {
        IProgress<SysMgr.Modules.ScanProgress>? feedback = null;
        async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> Inventory()
        {
            feedback!.Report(new(SysMgr.Modules.ScanPhase.Enumerating, 10, null, null, null));
            feedback.Report(new(SysMgr.Modules.ScanPhase.Enumerating, 3, null, null, null));
            await Task.Yield();
            yield break;
        }
        var model = new SoftwareMoveViewModel(null!, null, null, (progress, _) => { feedback = progress; return Inventory(); });
        var statuses = new List<string>();
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.StatusText)) statuses.Add(model.StatusText); };
        await model.ScanAsync();
        Assert.Contains(statuses, status => status.Contains("已发现 10 项"));
        Assert.DoesNotContain(statuses, status => status.Contains("已发现 3 项"));
    });

    [Fact]
    public Task SoftwareCancellationDuringBackgroundChecksKeepsPreviousResults() => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<SysMgr.Modules.ScanProgress>? inventoryProgress = null;
        using var release = new ManualResetEventSlim(false);
        async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> Inventory()
        {
            await Task.Yield();
            yield return new SysMgr.Modules.Uninstall.UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null,
                @"C:\sample", null, SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, false, false, null, false);
        }
        var model = new SoftwareMoveViewModel(null!, null, null, (progress, _) => { inventoryProgress = progress; return Inventory(); }, isMovable: _ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new IOException("Test check did not release");
            return false;
        });
        model.ApplyEntries([new SoftwareMoveEntry("Previous", null, null, @"C:\previous", 100, null)]);
        var previous = Assert.Single(model.Items);
        previous.IsSelected = true;
        var scan = model.ScanAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            inventoryProgress!.Report(new(SysMgr.Modules.ScanPhase.Enumerating, 999, null, null, null));
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Assert.Contains("正在复核", model.StatusText);
            Assert.DoesNotContain("999", model.StatusText);
            model.CancelScanCommand.Execute(null);
        }
        finally { release.Set(); }
        await scan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(previous, Assert.Single(model.Items));
        Assert.True(previous.IsSelected);
        Assert.Contains("已取消", model.StatusText);
        Assert.False(model.IsBusy);
    });

    [Fact]
    public Task SoftwareInstallationChecksRunOutsideDispatcher() => RunOnDispatcherAsync(async () =>
    {
        var dispatcherThread = System.Environment.CurrentManagedThreadId;
        var checkedThreads = new List<int>();
        async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> Inventory()
        {
            await Task.Yield();
            for (var i = 0; i < 3; i++)
                yield return new SysMgr.Modules.Uninstall.UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null,
                    @"C:\sample-" + i, null, SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, false, false, null, false);
        }
        var model = new SoftwareMoveViewModel(null!, null, null, (_, _) => Inventory(), isMovable: _ =>
        {
            checkedThreads.Add(System.Environment.CurrentManagedThreadId);
            return false;
        });
        await model.ScanAsync();
        Assert.Equal(3, checkedThreads.Count);
        Assert.All(checkedThreads, thread => Assert.NotEqual(dispatcherThread, thread));
        Assert.True(model.HasScanned);
        Assert.Empty(model.Items);
        Assert.False(model.IsBusy);
    });

    [Fact]
    public Task SoftwareUnexpectedScanCancellationIsFailureAndPreservesSelection() => RunOnDispatcherAsync(async () =>
    {
        async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> Interrupted()
        {
            await Task.Yield();
            await Task.FromException(new OperationCanceledException("inventory interrupted"));
            yield break;
        }
        var model = new SoftwareMoveViewModel(null!, null, null, (_, _) => Interrupted());
        model.ApplyEntries([new SoftwareMoveEntry("Previous", null, null, @"C:\previous", 100, null)]);
        var previous = Assert.Single(model.Items);
        previous.IsSelected = true;
        await model.ScanAsync();
        Assert.Same(previous, Assert.Single(model.Items));
        Assert.True(previous.IsSelected);
        Assert.Contains("扫描失败", model.StatusText);
        Assert.Contains("inventory interrupted", model.StatusText);
        Assert.Contains("保留上次", model.StatusText);
        Assert.DoesNotContain("已取消", model.StatusText);
        Assert.False(model.IsBusy);
    });

    [Fact]
    public Task SoftwareUnexpectedMoveCancellationReportsAbnormalStop() => RunOnDispatcherAsync(async () =>
    {
        var model = new SoftwareMoveViewModel(null!, (_, _, _) => throw new OperationCanceledException("executor interrupted"),
            (_, _) => Task.FromResult(false)) { DestinationPath = @"D:\target" };
        model.ApplyEntries([new SoftwareMoveEntry("Previous", null, null, @"C:\previous", 100, null)]);
        var previous = Assert.Single(model.Items);
        previous.IsSelected = true;
        await model.MoveAsync([previous]);
        Assert.Same(previous, Assert.Single(model.Items));
        Assert.True(previous.IsSelected);
        Assert.Contains("异常中止", model.StatusText);
        Assert.DoesNotContain("已取消", model.StatusText);
        Assert.Contains("executor interrupted", model.ExecutionDetails);
        Assert.Contains("历史与回滚", model.ExecutionDetails);
        Assert.Empty(model.Records);
        Assert.False(model.IsBusy);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoftwareTargetNamingHonorsCancellationAfterOccupiedOrFreeProbe(bool occupied)
    {
        using var cancellation = new CancellationTokenSource();
        var probes = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => SoftwareMoveViewModel.ChooseFolderName(@"D:\target", "App", 0,
            _ => { probes++; cancellation.Cancel(); return occupied; }, cancellation.Token));
        Assert.Equal(1, probes);
        probes = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => SoftwareMoveViewModel.ChooseFolderName(@"D:\target", "App", 0,
            _ => { probes++; return false; }, cancellation.Token));
        Assert.Equal(0, probes);
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM¹.log", "_COM¹.log")]
    [InlineData("LPT9", "_LPT9")]
    [InlineData("App. ", "App")]
    [InlineData("..", "软件 1")]
    [InlineData("a/b:c", "a_b_c")]
    [InlineData("Console", "Console")]
    public void SoftwareTargetNameHandlesReservedNamesAndInvalidCharacters(string input, string expected)
        => Assert.Equal(expected, SoftwareMoveViewModel.ChooseFolderName(@"D:\target", input, 0, _ => false));

    [Fact]
    public void SoftwareTargetNameAvoidsExistingFileAndDirectoryWithoutChangingThem()
    {
        var root = Directory.CreateTempSubdirectory("WinSpaceTargetName-");
        var file = Path.Combine(root.FullName, "App");
        var directory = Path.Combine(root.FullName, "App (1)");
        try
        {
            File.WriteAllText(file, "retained");
            Directory.CreateDirectory(directory);
            Assert.Equal("App (2)", SoftwareMoveViewModel.ChooseFolderName(root.FullName, "App", 0));
            Assert.Equal("retained", File.ReadAllText(file));
            Assert.True(Directory.Exists(directory));
            var longName = SoftwareMoveViewModel.ChooseFolderName(root.FullName, new string('a', 119) + "😀" + new string('b', 100), 0);
            Assert.Equal(new string('a', 119), longName);
        }
        finally
        {
            File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false);
            root.Delete(recursive: false);
        }
    }

    [Fact]
    public Task SoftwareNestedDirectorySizesDoNotInflateSelectionAndRefreshCachedSummary() => RunOnDispatcherAsync(() =>
    {
        var model = new SoftwareMoveViewModel(null!);
        model.ApplyEntries([new SoftwareMoveEntry("Parent", null, null, @"C:\apps", 100, null),
            new SoftwareMoveEntry("Child", null, null, @"C:\apps\child", 40, null),
            new SoftwareMoveEntry("Neighbor", null, null, @"C:\apps-other", 25, null)]);
        Assert.Equal(125, model.TotalBytes);
        Assert.Contains("去重", model.HeaderText);
        model.Items[0].IsSelected = true;
        model.Items[1].IsSelected = true;
        Assert.Equal(100, model.SelectedBytes);
        Assert.Contains("重叠", model.SelectedText);
        model.Items[0].IsSelected = false;
        Assert.Equal(40, model.SelectedBytes);
        Assert.DoesNotContain("重叠", model.SelectedText);
        model.ApplyEntries([new SoftwareMoveEntry("New", null, null, @"C:\new", 12, null, MeasurementComplete: false)]);
        Assert.Equal(12, model.TotalBytes);
        Assert.StartsWith("发现可搬家软件共 1 款 · 至少", model.HeaderText);
        Assert.Equal(0, model.SelectedBytes);
        return Task.CompletedTask;
    });

    [Fact]
    public Task SoftwareBusyStateBlocksDestinationEditingAndRestoresAfterCancel() => RunOnDispatcherAsync(async () =>
    {
        var loading = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new SoftwareMoveViewModel(null!, (_, _, _) => throw new InvalidOperationException("Must cancel before submission"),
            (_, _) => Task.FromResult(false), loadExclusions: token => loading.Task.WaitAsync(token))
            { DestinationPath = @"D:\original" };
        model.ApplyEntries([new SoftwareMoveEntry("Sample", null, null, @"C:\sample", 100, null)]);
        var changes = new List<bool>();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.CanEditSelection)) changes.Add(model.CanEditSelection);
        };
        var move = model.MoveAsync(model.Items.ToArray());
        Assert.True(model.IsBusy);
        Assert.False(model.CanEditSelection);
        model.DestinationPath = @"E:\changed";
        Assert.Equal(@"D:\original", model.DestinationPath);
        model.CancelMoveCommand.Execute(null);
        await move.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(model.CanEditSelection);
        Assert.Equal(new[] { false, true }, changes);
        model.DestinationPath = @"E:\after-cancel";
        Assert.Equal(@"E:\after-cancel", model.DestinationPath);
        Assert.Single(model.Items);
    });

    [Fact]
    public Task SoftwareResultsReplaceThousandsOfRowsOnceAndDetachPreviousSelection() => RunOnDispatcherAsync(() =>
    {
        var model = new SoftwareMoveViewModel(null!);
        model.ApplyEntries([new SoftwareMoveEntry("Old", null, null, @"C:\old", 100, null)]);
        var old = Assert.Single(model.Items);
        var resets = 0;
        var viewResets = 0;
        model.ItemsView.CollectionChanged += (_, args) =>
        {
            Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, args.Action);
            viewResets++;
        };
        model.Items.CollectionChanged += (_, args) =>
        {
            Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, args.Action);
            resets++;
        };
        model.ApplyEntries(Enumerable.Range(0, 5000).Select(index => new SoftwareMoveEntry("App " + index,
            null, null, @"C:\sample-" + index, 100, null)).ToArray());
        Assert.Equal(1, resets);
        Assert.Equal(1, viewResets);
        Assert.Equal(5000, model.Items.Count);
        Assert.Equal(5000, model.ItemsView.Cast<SoftwareMoveItemViewModel>().Count());
        var selectionNotifications = 0;
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.SelectedCount)) selectionNotifications++; };
        old.IsSelected = true;
        Assert.Equal(0, selectionNotifications);
        model.Items[0].IsSelected = true;
        Assert.True(selectionNotifications > 0);
        Assert.Equal(1, model.SelectedCount);
        return Task.CompletedTask;
    });

    [Fact]
    public Task SoftwarePartialBatchKeepsDetailsForSuccessfulAndFailedItems() => RunOnDispatcherAsync(async () =>
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var calls = 0;
        var model = new SoftwareMoveViewModel(null!, (_, _, _) => Task.FromResult(++calls == 1
            ? new SysMgr.Core.Queue.OperationResult(firstId, true, TimeSpan.Zero, null, null, Warnings: ["first item warning"])
            : new SysMgr.Core.Queue.OperationResult(secondId, false, TimeSpan.Zero, "second item conflict", Guid.NewGuid(), RequiresManualRecovery: true)),
            (_, _) => Task.FromResult(false)) { DestinationPath = @"D:\software-details" };
        model.ApplyEntries([new SoftwareMoveEntry("First", null, null, @"C:\first-app", 100, null),
            new SoftwareMoveEntry("Second", null, null, @"C:\second-app", 200, null)]);
        var retained = model.Items[1];
        retained.IsSelected = true;
        var resets = 0;
        model.Items.CollectionChanged += (_, args) =>
        {
            Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, args.Action);
            resets++;
        };
        await model.MoveAsync(model.Items.ToArray());
        Assert.Equal(2, calls);
        Assert.Single(model.Records);
        Assert.Equal("Second", Assert.Single(model.Items).Name);
        Assert.Same(retained, Assert.Single(model.Items));
        Assert.True(retained.IsSelected);
        Assert.Equal(1, resets);
        Assert.Contains(firstId.ToString(), model.ExecutionDetails);
        Assert.Contains(secondId.ToString(), model.ExecutionDetails);
        Assert.Contains("first item warning", model.ExecutionDetails);
        Assert.Contains("second item conflict", model.ExecutionDetails);
        Assert.Contains("已完成 1/2", model.StatusText);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SoftwareBatchExclusionsAreCheckedBeforeAnyItemStarts(bool readFailure) => RunOnDispatcherAsync(async () =>
    {
        var checks = 0;
        var enqueues = 0;
        var model = new SoftwareMoveViewModel(null!, (_, _, _) =>
        {
            enqueues++;
            throw new InvalidOperationException("Excluded batch must not enqueue");
        }, (_, _) => { checks++; return Task.FromResult(false); },
            loadExclusions: _ => readFailure ? Task.FromException<string[]>(new IOException("settings unreadable"))
                : Task.FromResult(new[] { @"C:\second\retained" })) { DestinationPath = @"D:\target" };
        model.ApplyEntries([new SoftwareMoveEntry("First", null, null, @"C:\first", 100, null),
            new SoftwareMoveEntry("Second", null, null, @"C:\second", 100, null)]);
        var selected = model.Items.ToArray();
        foreach (var item in selected) item.IsSelected = true;
        await model.MoveAsync(selected);
        Assert.Equal(0, checks);
        Assert.Equal(0, enqueues);
        Assert.Equal(2, model.Items.Count);
        Assert.All(model.Items, item => Assert.True(item.IsSelected));
        Assert.Empty(model.Records);
        Assert.False(model.IsBusy);
        Assert.Contains(readFailure ? "settings unreadable" : "Second", model.StatusText);
        Assert.Contains("未提交搬家", model.StatusText);
    });

    [Theory]
    [InlineData(@"C:\apps\sample", true)]
    [InlineData(@"c:\APPS\", true)]
    [InlineData(@"C:\apps\sample\retained", true)]
    [InlineData(@"C:\apps\sample-other", false)]
    [InlineData(@"C:\", true)]
    public void SoftwareExcludedScopeIncludesRetainedDescendants(string excluded, bool expected)
        => Assert.Equal(expected, SoftwareMoveViewModel.IsExcludedInstallDirectory(@"C:\apps\sample", [excluded]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SoftwareScopeChangeInvalidatesCacheAndReadFailureStopsInventory(bool fail) => RunOnDispatcherAsync(async () =>
    {
        var calls = 0;
        async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> Inventory()
        {
            calls++;
            await Task.Yield();
            yield break;
        }
        string[] scope = [@"C:\scope-one"];
        var model = new SoftwareMoveViewModel(null!, null, null, (_, _) => Inventory(),
            _ => fail ? Task.FromException<string[]>(new IOException("exclusions unavailable")) : Task.FromResult(scope));
        await model.ScanAsync();
        if (fail)
        {
            Assert.Equal(0, calls);
            Assert.False(model.HasScanned);
            Assert.False(model.IsBusy);
            Assert.Contains("exclusions unavailable", model.StatusText);
            return;
        }
        Assert.Equal(1, calls);
        scope = [@"C:\scope-two"];
        await model.EnsureLoadedAsync();
        Assert.Equal(2, calls);
        var reopened = new SoftwareMoveViewModel(null!, null, null, (_, _) => Inventory(), _ => Task.FromResult(scope));
        await reopened.EnsureLoadedAsync();
        Assert.Equal(2, calls);
        Assert.Contains("上次扫描", reopened.StatusText);
        var changed = new SoftwareMoveViewModel(null!, null, null, (_, _) => Inventory(),
            _ => Task.FromResult(new[] { @"C:\scope-three" }));
        await changed.EnsureLoadedAsync();
        Assert.Equal(3, calls);
    });

    [Fact]
    public Task SoftwareMoveCommandsRequireDestination() => RunOnDispatcherAsync(() =>
    {
        var model = new SoftwareMoveViewModel(null!);
        model.ApplyEntries([new SoftwareMoveEntry("Synthetic", null, null, @"C:\sample", 100, null)]);
        var item = Assert.Single(model.Items);
        item.IsSelected = true;
        model.DestinationPath = string.Empty;
        Assert.False(model.HasDestination);
        Assert.False(model.MoveCommand.CanExecute(null));
        Assert.False(model.MoveSingleCommand.CanExecute(item));
        Assert.Contains("选择", model.DestinationDisplayText);
        var changes = 0;
        model.MoveCommand.CanExecuteChanged += (_, _) => changes++;
        model.MoveSingleCommand.CanExecuteChanged += (_, _) => changes++;
        model.DestinationPath = @"D:\software";
        Assert.True(model.HasDestination);
        Assert.True(model.MoveCommand.CanExecute(null));
        Assert.True(model.MoveSingleCommand.CanExecute(item));
        Assert.Equal(2, changes);
        Assert.Equal(@"D:\software", model.DestinationDisplayText);
        Assert.Equal(@"F:\软件搬家", MigrationDestinationDefaults.Choose(@"D:\", [(@"C:\", 100L), (@"F:\", 50L)],
            path => path == @"F:\" ? "data" : "system", "软件搬家"));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("same", true)]
    [InlineData("different", false)]
    [InlineData("unknown-source", false)]
    [InlineData("unknown-install", false)]
    [InlineData("query-failure", false)]
    [InlineData("component", false)]
    public void SoftwareCandidatesUseConfirmedActualSystemVolume(string mode, bool expected)
    {
        var directory = Directory.CreateTempSubdirectory("WinSpaceSoftwareVolume-");
        try
        {
            var item = new SysMgr.Modules.Uninstall.UninstallItem(Guid.NewGuid(), "Synthetic app", null, null, null, 100,
                directory.FullName, null, SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, mode == "component", false, null, false);
            var result = SoftwareMoveViewModel.IsMovableOnSystemVolume(item, @"D:\", path =>
            {
                if (mode == "query-failure") throw new IOException("volume unavailable");
                if (path == @"D:\") return mode == "unknown-source" ? null : "system-volume";
                return mode switch { "unknown-install" => null, "different" => "other-volume", _ => "SYSTEM-VOLUME" };
            });
            Assert.Equal(expected, result);
            Assert.True(Directory.Exists(directory.FullName));
        }
        finally { directory.Delete(recursive: false); }
    }

    [Fact]
    public Task MigrationCommandsRequireDestinationAndNotifyWhenItChanges() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\file.zip", "file.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var model = new MigrationViewModel(null!, (_, _) => Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry> { entry }));
        await model.ScanAsync();
        var item = Assert.Single(Assert.Single(model.Groups).Items);
        item.IsSelected = true;
        model.DestinationPath = string.Empty;
        Assert.False(model.HasDestination);
        Assert.False(model.MigrateCommand.CanExecute(null));
        Assert.False(model.MigrateSingleCommand.CanExecute(item));
        Assert.Contains("选择", model.DestinationDisplayText);
        var changes = new List<string?>();
        var commandChanges = 0;
        model.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        model.MigrateCommand.CanExecuteChanged += (_, _) => commandChanges++;
        model.MigrateSingleCommand.CanExecuteChanged += (_, _) => commandChanges++;
        model.DestinationPath = @"D:\target";
        Assert.True(model.HasDestination);
        Assert.True(model.MigrateCommand.CanExecute(null));
        Assert.True(model.MigrateSingleCommand.CanExecute(item));
        Assert.Equal(@"D:\target", model.DestinationDisplayText);
        Assert.Contains(nameof(model.HasDestination), changes);
        Assert.Contains(nameof(model.DestinationDisplayText), changes);
        Assert.Equal(2, commandChanges);
        model.DestinationPath = "  ";
        Assert.False(model.MigrateCommand.CanExecute(null));
        Assert.False(model.MigrateSingleCommand.CanExecute(item));
    });

    [Theory]
    [InlineData("normal")]
    [InlineData("unknown-source")]
    [InlineData("no-target")]
    public void MigrationDestinationRecommendationUsesActualVolumeInsteadOfDriveLetter(string mode)
    {
        var result = MigrationViewModel.ChooseDefaultDestination(@"D:\",
            new[] { (@"C:\", 10000L), (@"E:\", 9000L), (@"F:\", 8000L), (@"G:\", 0L), (@"H:\", 7000L) },
            path => path switch
            {
                @"D:\" => mode == "unknown-source" ? null : "system-volume",
                @"C:\" => "SYSTEM-VOLUME", // Another drive letter can expose the same volume.
                @"E:\" => null,
                @"F:\" => mode == "no-target" ? "system-volume" : "data-volume",
                @"H:\" => throw new IOException("unavailable drive"),
                _ => "other-volume"
            });
        Assert.Equal(mode == "normal" ? @"F:\大文件搬家" : string.Empty, result);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("parent")]
    [InlineData("neighbor")]
    public Task MigrationRechecksNewExclusionsBeforeDestinationPreparation(string mode) => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\private.zip", "private.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        string[] scope = [];
        var validations = 0;
        var migrations = 0;
        var model = new MigrationViewModel(null!, (_, _) => Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry> { entry }),
            migrate: (_, _, _) =>
            {
                migrations++;
                return Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
            }, showMessage: (_, _, _) => { }, validateDestination: (_, destination, _) =>
            {
                validations++;
                return Task.FromResult(destination);
            }, loadExclusions: _ => Task.FromResult(scope)) { DestinationPath = @"D:\target" };
        await model.ScanAsync();
        var item = Assert.Single(Assert.Single(model.Groups).Items);
        item.IsSelected = true;
        scope = [mode switch { "file" => @"c:\SAMPLE\private.zip", "parent" => @"C:\sample\", _ => @"C:\sample-other" }];
        await model.MigrateItemsAsync([item]);
        var expected = mode == "neighbor" ? 1 : 0;
        Assert.Equal(expected, validations);
        Assert.Equal(expected, migrations);
        Assert.False(model.IsBusy);
        if (expected == 0)
        {
            Assert.Same(item, Assert.Single(Assert.Single(model.Groups).Items));
            Assert.True(item.IsSelected);
            Assert.Contains("排除范围", model.StatusText);
            Assert.Contains(entry.Path, model.ExecutionDetails);
            Assert.Empty(model.Records);
        }
    });

    [Fact]
    public Task MigrationExclusionChangeInvalidatesCurrentAndSessionResults() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\private.zip", "private.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var scope = new[] { @"C:\scope-one" };
        var calls = 0;
        var model = new MigrationViewModel(null!, (_, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1 ? new List<SysMgr.Modules.Migration.LargeFileEntry> { entry } : []);
        }, loadExclusions: _ => Task.FromResult(scope));
        await model.ScanAsync();
        Assert.Single(model.Groups);
        scope = [@"C:\scope-two"];
        await model.EnsureLoadedAsync();
        Assert.Equal(2, calls);
        Assert.Empty(model.Groups);
        var reopenedCalls = 0;
        var reopened = new MigrationViewModel(null!, (_, _) =>
        {
            reopenedCalls++;
            return Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry> { entry });
        }, loadExclusions: _ => Task.FromResult(new[] { @"C:\scope-three" }));
        await reopened.EnsureLoadedAsync();
        Assert.Equal(1, reopenedCalls);
        Assert.Single(reopened.Groups);
    });

    [Fact]
    public Task MigrationExclusionReadFailureDoesNotStartScan() => RunOnDispatcherAsync(async () =>
    {
        var calls = 0;
        var model = new MigrationViewModel(null!, (_, _) =>
        {
            calls++;
            return Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry>());
        }, loadExclusions: _ => Task.FromException<string[]>(new IOException("settings unavailable")));
        await model.ScanAsync();
        Assert.Equal(0, calls);
        Assert.False(model.HasScanned);
        Assert.Contains("settings unavailable", model.StatusText);
        Assert.False(model.IsBusy);
    });

    [Theory]
    [InlineData(3)]
    [InlineData(10000)]
    public Task PartialMigrationRefreshesRemainingGroupSummary(int count) => RunOnDispatcherAsync(async () =>
    {
        var first = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\first.zip", "first.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var entries = Enumerable.Range(0, count).Select(index => first with
            { Path = @"C:\sample\file-" + index + ".zip", Name = "file-" + index + ".zip", SizeBytes = index == count - 1 ? 200 : 100 }).ToList();
        var model = new MigrationViewModel(null!, (_, _) => Task.FromResult(entries),
            migrate: (request, _, _) =>
            {
                Assert.Equal(count - 1, request.Sources.Count);
                Assert.Equal(count - 1, request.Sources.Distinct(StringComparer.OrdinalIgnoreCase).Count());
                return Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
            },
            showMessage: (_, _, _) => { }, validateDestination: (_, destination, _) => Task.FromResult(destination)) { DestinationPath = @"D:\target" };
        await model.ScanAsync();
        var group = Assert.Single(model.Groups);
        var notifications = new List<string?>();
        var resets = 0;
        group.Items.CollectionChanged += (_, args) =>
        {
            Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, args.Action);
            resets++;
        };
        var retained = group.Items.Single(item => item.SizeBytes == 200);
        retained.IsSelected = true;
        Assert.Null(group.SelectionState);
        group.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
        await model.MigrateItemsAsync(group.Items.Where(item => item.SizeBytes == 100).ToArray());
        Assert.Equal(1, resets);
        Assert.Same(retained, Assert.Single(group.Items));
        Assert.True(retained.IsSelected);
        Assert.Equal(true, group.SelectionState);
        Assert.Same(group, Assert.Single(model.Groups));
        Assert.Equal(200, group.TotalBytes);
        Assert.Equal("1 项", group.CountText);
        Assert.Contains(nameof(group.TotalText), notifications);
        Assert.Contains(nameof(group.CountText), notifications);
    });

    [Fact]
    public Task SuccessfulMigrationRemovesMovedEntryFromSessionCache() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\moved.zip", "moved.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var model = new MigrationViewModel(null!, (_, _) => Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry> { entry }),
            migrate: (_, _, _) => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            showMessage: (_, _, _) => { }, validateDestination: (_, destination, _) => Task.FromResult(destination)) { DestinationPath = @"D:\target" };
        await model.ScanAsync();
        await model.MigrateItemsAsync([Assert.Single(Assert.Single(model.Groups).Items)]);
        Assert.Single(model.Records);
        Assert.Empty(model.Groups);
        var reopened = new MigrationViewModel(null!, (_, _) => throw new InvalidOperationException("Should reuse the updated cache"));
        await reopened.EnsureLoadedAsync();
        Assert.True(reopened.HasScanned);
        Assert.Empty(reopened.Groups);
        Assert.Contains("上次扫描未发现", reopened.StatusText);
    });

    [Fact]
    public Task MigrationSessionCacheCopiesResultsAndLabelsThemAsPreviousScan() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\cached.zip", "cached.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var returned = new List<SysMgr.Modules.Migration.LargeFileEntry> { entry };
        var model = new MigrationViewModel(null!, (_, _) => Task.FromResult(returned));
        await model.ScanAsync();
        returned.Clear();
        var scans = 0;
        var reopened = new MigrationViewModel(null!, (_, _) =>
        {
            scans++;
            return Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry>());
        });
        await reopened.EnsureLoadedAsync();
        Assert.Equal(0, scans);
        Assert.Equal(entry.Path, Assert.Single(Assert.Single(reopened.Groups).Items).Path);
        Assert.Contains("上次扫描", reopened.StatusText);
        Assert.Contains("逻辑大小", reopened.StatusText);
        Assert.DoesNotContain("可释放", reopened.StatusText);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MigrationFailedRescanPreservesSelectionAndReportsFailure(bool unexpectedCancellation) => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\previous.zip", "previous.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var calls = 0;
        var model = new MigrationViewModel(null!, (_, _) => ++calls == 1
            ? Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry> { entry })
            : Task.FromException<List<SysMgr.Modules.Migration.LargeFileEntry>>(unexpectedCancellation
                ? new OperationCanceledException("service interrupted") : new IOException("scan failed")));
        await model.ScanAsync();
        var selected = Assert.Single(Assert.Single(model.Groups).Items);
        selected.IsSelected = true;
        await model.ScanAsync();
        Assert.Same(selected, Assert.Single(Assert.Single(model.Groups).Items));
        Assert.True(selected.IsSelected);
        Assert.Contains("扫描失败", model.StatusText);
        Assert.Contains("保留上一次扫描结果及选择", model.StatusText);
        Assert.False(model.IsBusy);
    });

    [Fact]
    public Task MigrationCanceledNoncooperativeScanPreservesRowsSelectionAndCache() => RunOnDispatcherAsync(async () =>
    {
        var previous = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\previous.zip", "previous.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var late = previous with { Path = @"C:\sample\late.zip", Name = "late.zip" };
        var release = new TaskCompletionSource<List<SysMgr.Modules.Migration.LargeFileEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var model = new MigrationViewModel(null!, (_, _) => ++calls == 1 ? Task.FromResult(new List<SysMgr.Modules.Migration.LargeFileEntry> { previous }) : release.Task);
        await model.ScanAsync();
        var selected = Assert.Single(Assert.Single(model.Groups).Items);
        selected.IsSelected = true;
        var scanning = model.ScanAsync();
        model.CancelCommand.Execute(null);
        release.SetResult([late]);
        await scanning;
        Assert.Same(selected, Assert.Single(Assert.Single(model.Groups).Items));
        Assert.True(selected.IsSelected);
        Assert.Contains("已取消", model.StatusText);
        Assert.False(model.IsBusy);
        var reopened = new MigrationViewModel(null!, (_, _) => throw new InvalidOperationException("Cache should be retained"));
        await reopened.EnsureLoadedAsync();
        Assert.Equal(previous.Path, Assert.Single(Assert.Single(reopened.Groups).Items).Path);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MigrationExecutionDetailsKeepFullResultAndClearBeforeNextAttempt(bool success) => RunOnDispatcherAsync(async () =>
    {
        var warning = "完整保留路径：" + new string('长', 600) + @"\data";
        var recoveryId = Guid.NewGuid();
        var calls = 0;
        MigrationViewModel model = null!;
        model = new MigrationViewModel(null!, null, migrate: (_, _, _) =>
        {
            Assert.False(model.HasExecutionDetails);
            return Task.FromResult(++calls == 1
                ? new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), success, TimeSpan.Zero,
                    success ? null : "执行中断", success ? null : recoveryId, [warning, "末尾提示"])
                : new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
        }, showMessage: (_, _, _) => { }, validateDestination: (_, destination, _) => Task.FromResult(destination))
        { DestinationPath = @"D:\target" };
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\source.zip", "source.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var group = new LargeFileGroupViewModel("归档", [entry]);
        var item = Assert.Single(group.Items);
        model.Groups.Add(group);
        await model.MigrateItemsAsync([item]);
        Assert.True(model.HasExecutionDetails);
        Assert.Contains(warning, model.ExecutionDetails);
        Assert.Contains("末尾提示", model.ExecutionDetails);
        if (!success) Assert.Contains(recoveryId.ToString(), model.ExecutionDetails);
        await model.MigrateItemsAsync([item]);
        Assert.False(model.HasExecutionDetails);
        Assert.Equal(string.Empty, model.ExecutionDetails);
    });

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("exception")]
    [InlineData("unexpected-cancel")]
    public Task MigrationFinalStatusSurvivesQueuedProgressDuringResultNotification(string outcome) => RunOnDispatcherAsync(async () =>
    {
        MigrationViewModel? model = null;
        IProgress<SysMgr.Core.Queue.OperationProgress>? progress = null;
        var notices = 0;
        string? notifiedStatus = null;
        model = new MigrationViewModel(null!, null, migrate: (_, report, _) =>
        {
            progress = report;
            if (outcome == "unexpected-cancel")
                return Task.FromException<SysMgr.Core.Queue.OperationResult>(new OperationCanceledException("unexpected service interruption; staging: sample.partial"));
            return outcome == "exception" ? Task.FromException<SysMgr.Core.Queue.OperationResult>(new IOException("controlled exception"))
                : Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), outcome == "success", TimeSpan.Zero,
                    outcome == "success" ? null : "controlled failure", null));
        }, showMessage: (_, _, _) =>
        {
            notices++;
            Assert.True(model!.IsMigrating);
            Assert.False(model.CanEditSelection);
            var originalDestination = model.DestinationPath;
            model.DestinationPath = @"E:\changed-during-operation";
            Assert.Equal(originalDestination, model.DestinationPath);
            notifiedStatus = model.StatusText;
            progress!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Preparing, 1, 1, "late preparation"));
            var frame = new System.Windows.Threading.DispatcherFrame();
            _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background, new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Assert.Equal(notifiedStatus, model.StatusText);
        }, validateDestination: (_, destination, _) => Task.FromResult(destination)) { DestinationPath = @"D:\target" };
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\sample\source.zip", "source.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var group = new LargeFileGroupViewModel("归档", [entry]);
        model.Groups.Add(group);
        await model.MigrateItemsAsync([Assert.Single(group.Items)]);
        Assert.Equal(1, notices);
        Assert.Equal(notifiedStatus, model.StatusText);
        Assert.False(model.IsBusy);
        Assert.True(model.CanEditSelection);
        if (outcome == "unexpected-cancel")
        {
            Assert.Contains("搬家异常", model.StatusText);
            Assert.Contains("sample.partial", model.ExecutionDetails);
            Assert.DoesNotContain("搬家已取消", model.StatusText);
        }
        if (outcome == "success") Assert.Single(model.Records);
        else Assert.Empty(model.Records);
        progress!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, 0, 1, "later execution"));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Equal(notifiedStatus, model.StatusText);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownCleanupCapacityIsDistinctFromVerifiedEmptyAcrossSummaries(bool hasKnownBytes)
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false));
        var group = Group();
        group.AddItem(Item(JunkKind.Temp, 0, false));
        if (hasKnownBytes) group.AddItem(Item(JunkKind.Temp, 25) with { Target = @"C:\sample\known" });
        model.Groups.Add(group);
        var tile = Assert.Single(group.Tiles);
        if (hasKnownBytes)
        {
            Assert.Equal("已计量至少", model.TotalLabel);
            Assert.StartsWith("共 至少 ", group.SummaryText);
        }
        else
        {
            Assert.Equal("容量待复核", model.TotalLabel);
            Assert.Equal("待复核", model.TotalText);
            Assert.StartsWith("共 待复核", group.SummaryText);
            Assert.Equal("待复核", tile.SizeText);
        }
        tile.ApplyRemaining(tile.Items.ToDictionary(item => item.ItemId, _ => 0L), new HashSet<Guid>());
        Assert.Equal("预计可清理", model.TotalLabel);
        Assert.DoesNotContain("待复核", model.TotalText);
        Assert.DoesNotContain("待复核", group.SummaryText);
        Assert.DoesNotContain("至少", group.SummaryText);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task DuplicateRemainingMeasurementsAreSharedOnlyWithinOneMeasurementMode(bool mixedModes, bool unreadable)
        => RunOnDispatcherAsync(async () =>
    {
        var calls = 0;
        var service = new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            remaining: (item, _) =>
            {
                calls++;
                return unreadable ? Task.FromException<long>(new IOException("unreadable sample"))
                    : Task.FromResult(item.IncludesAlternateStreams ? 40L : 25L);
            });
        var model = new CleanupViewModel(service);
        var items = Enumerable.Range(0, 100).Select(index => Item(JunkKind.AppCache) with
        {
            Target = index % 2 == 0 ? @"C:\Sample\cache" : @"c:\sample\CACHE\",
            IncludesAlternateStreams = mixedModes && index % 2 != 0,
            ScanExcludedPaths = [@"C:\Sample\cache\keep-" + index % 2]
        }).ToArray();
        var group = Group();
        foreach (var item in items) group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync(items, "测试清理");
        Assert.Equal(mixedModes ? 2 : 1, calls);
        var tile = Assert.Single(group.Tiles);
        Assert.Equal(100, tile.Items.Count);
        Assert.All(tile.Items, item =>
        {
            Assert.Equal(!unreadable, item.MeasurementComplete);
            if (!unreadable)
            {
                Assert.Equal(item.IncludesAlternateStreams ? 40L : 25L, item.EstimatedSizeBytes);
                Assert.Equal(2, item.ScanExcludedPaths!.Count);
            }
        });
        if (unreadable) Assert.Equal("待复核", tile.SizeText);
        else Assert.Equal(mixedModes ? 40L : 25L, tile.TotalBytes);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CleanupExecutionDetailsPreserveFullWarningsAndResetForNextRun(bool success) => RunOnDispatcherAsync(async () =>
    {
        var recoveryId = Guid.NewGuid();
        var longWarning = "保留路径：" + new string('长', 500) + @"\keep.dat";
        var warnings = Enumerable.Range(0, 8).Select(index => $"位置 {index} 未删除").Prepend(longWarning).ToArray();
        var calls = 0;
        CleanupViewModel model = null!;
        var service = new FailedCleanup(false, false, enqueue: _ =>
        {
            Assert.False(model.HasExecutionDetails);
            return Task.FromResult(++calls == 1
                ? new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), success, TimeSpan.Zero,
                    success ? null : "执行中断", success ? null : recoveryId, warnings)
                : new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
        });
        model = new CleanupViewModel(service);
        var item = Item(JunkKind.AppCache);
        var group = Group();
        group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync([item], "测试清理");
        Assert.True(model.HasExecutionDetails);
        Assert.All(warnings, warning => Assert.Contains(warning, model.ExecutionDetails));
        if (!success)
        {
            Assert.Contains("执行中断", model.ExecutionDetails);
            Assert.Contains(recoveryId.ToString(), model.ExecutionDetails);
        }
        await model.RunCleanAsync([item], "测试清理");
        Assert.False(model.HasExecutionDetails);
        Assert.Equal(string.Empty, model.ExecutionDetails);
    });

    [Fact]
    public Task NegativeRemainingMeasurementIsUnknownInsteadOfInflatingFreedBytes() => RunOnDispatcherAsync(async () =>
    {
        var item = Item(JunkKind.Temp, 100);
        var model = new CleanupViewModel(new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            remaining: (_, _) => Task.FromResult(-1000L)));
        var group = Group();
        group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync([item], "测试清理");
        var tile = Assert.Single(group.Tiles);
        Assert.False(Assert.Single(tile.Items).MeasurementComplete);
        Assert.Equal("待复核", tile.SizeText);
        Assert.False(tile.DefaultSelected);
        Assert.Contains("1 个位置无法复核", model.StatusText);
    });

    [Fact]
    public void LargeFileProgressSeparatesExaminedFilesFromMatchesAndSupportsLegacyReports()
    {
        var report = new SysMgr.Modules.ScanProgress(SysMgr.Modules.ScanPhase.Enumerating, 0, null, null, null, ExaminedCount: 1234);
        var text = CSlimViewModel.DescribeLargeScanProgress(report);
        Assert.Contains("已检查 1234 个文件", text);
        Assert.Contains("已发现 0 项", text);
        Assert.Equal("扫描大文件中… 已发现 0 项", CSlimViewModel.DescribeLargeScanProgress(report with { ExaminedCount = null }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CleanupSynchronousResultsYieldToInputAndStopConsumingAfterCancellation(bool cancel) => RunOnDispatcherAsync(async () =>
    {
        var produced = 0;
        async IAsyncEnumerable<JunkItem> Results()
        {
            await Task.CompletedTask;
            for (var index = 0; index < 1000; index++)
            {
                produced++;
                yield return Item(JunkKind.Temp) with { Target = @"C:\sample\cache-" + index };
            }
        }
        var model = new CleanupViewModel(new FailedCleanup(false, false, scan: (_, _, _) => Results()));
        var inputAt = -1;
        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                inputAt = produced;
                Assert.True(model.IsScanning);
                if (cancel) model.CancelCommand.Execute(null);
            }));
        await model.ScanAsync();
        Assert.InRange(inputAt, 1, 64);
        Assert.False(model.IsBusy);
        if (cancel)
        {
            Assert.InRange(produced, 1, 64);
            Assert.Contains("取消", model.StatusText);
            Assert.Contains("不完整", model.StatusText);
        }
        else
        {
            Assert.Equal(1000, produced);
            Assert.Equal(1000, model.Groups.SelectMany(group => group.Tiles).Sum(tile => tile.Items.Count));
            Assert.Contains("已检查 1000 个位置", model.StatusText);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedStreamModesMarkOverlappingCapacityAtEverySummaryLevel(bool duplicate)
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false));
        var group = Group();
        var parent = Item(JunkKind.AppCache, 100);
        group.AddItem(parent);
        group.AddItem(parent with { ItemId = Guid.NewGuid(), IncludesAlternateStreams = true,
            Target = duplicate ? parent.Target : Path.Combine(parent.Target, "child"), EstimatedSizeBytes = 40 });
        model.Groups.Add(group);
        Assert.Equal(100, model.TotalBytes);
        Assert.Contains("待复核", model.TotalLabel);
        Assert.Contains("待复核", model.SelectedText);
        Assert.Contains("待复核", group.SummaryText);
        Assert.Contains("待复核", Assert.Single(group.Tiles).SizeText);
        Assert.Contains("混合快速与深入计量", Assert.Single(group.Tiles).TooltipText);
    }

    [Fact]
    public Task CleanupDeepMeasurementChoiceAppliesToNextScanAndPreservesResultBasis() => RunOnDispatcherAsync(async () =>
    {
        var requested = new List<bool>();
        async IAsyncEnumerable<JunkItem> ScanMode(JunkScope scope)
        {
            await Task.CompletedTask;
            requested.Add(scope.IncludeAlternateStreams);
            yield return Item(JunkKind.Temp) with { IncludesAlternateStreams = scope.IncludeAlternateStreams };
        }
        var model = new CleanupViewModel(new FailedCleanup(false, false, scan: (scope, _, _) => ScanMode(scope)));
        await model.ScanAsync();
        var quick = Assert.Single(Assert.Single(model.Groups).Tiles);
        Assert.Contains("不含备用数据流", quick.TooltipText);
        model.ScanIncludeAlternateStreams = true;
        Assert.False(Assert.Single(quick.Items).IncludesAlternateStreams);
        await model.ScanAsync();
        var deep = Assert.Single(Assert.Single(model.Groups).Tiles);
        Assert.Contains("含备用数据流", deep.TooltipText);
        Assert.True(Assert.Single(deep.Items).IncludesAlternateStreams);
        model.ScanIncludeAlternateStreams = false;
        Assert.True(Assert.Single(deep.Items).IncludesAlternateStreams);
        Assert.Equal(new[] { false, true }, requested);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FailureRecoveryIdentifierFindsExactHistoryRecord(bool manual) => RunOnDispatcherAsync(async () =>
    {
        var id = Guid.NewGuid();
        var entry = new SysMgr.Core.Rollback.RollbackEntry(id, DateTimeOffset.UtcNow, "migration", null,
            "Sample operation", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100,
            manual ? SysMgr.Core.Rollback.SnapshotStatus.FailedNeedsManual : SysMgr.Core.Rollback.SnapshotStatus.RolledBack);
        var result = new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), false, TimeSpan.Zero,
            manual ? "含无备份步骤，无法完整恢复" : "执行中断，已恢复", id, RequiresManualRecovery: manual);
        var text = OperationResultPresentation.Failure(result, "搬家", true);
        Assert.Contains(id.ToString(), text);
        Assert.Contains("历史与回滚中搜索", text);
        Assert.DoesNotContain("恢复失败", text);
        var model = new HistoryViewModel(new HistorySource([entry, entry with { OpId = Guid.NewGuid() }]));
        await model.RefreshAsync();
        model.SearchText = id.ToString();
        Assert.Same(entry, Assert.Single(model.EntriesView.Cast<SysMgr.Core.Rollback.RollbackEntry>()));
        var beforeSnapshot = OperationResultPresentation.Failure(result with { RollbackOpId = null }, "搬家");
        Assert.DoesNotContain("恢复记录编号", beforeSnapshot);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CSlimSynchronousScanYieldsToInputAndObservesCancellation(bool cancel) => RunOnDispatcherAsync(async () =>
    {
        var produced = 0;
        async IAsyncEnumerable<SysMgr.Modules.CSlim.LargeFileItem> Results()
        {
            await Task.CompletedTask;
            for (var index = 0; index < 5000; index++)
            {
                produced++;
                yield return new(@"C:\sample\" + index + ".zip", index + 1,
                    DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer);
            }
        }
        var model = new CSlimViewModel(null!, (_, _, _) => Results());
        var inputAt = -1;
        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                inputAt = produced;
                Assert.True(model.IsScanning);
                if (cancel) model.CancelCommand.Execute(null);
            }));
        await model.ScanLargeAsync();
        Assert.InRange(inputAt, 1, 64);
        Assert.False(model.IsScanning);
        if (cancel)
        {
            Assert.InRange(produced, 1, 64);
            Assert.Contains("取消", model.StatusText);
            Assert.Contains("不完整", model.StatusText);
        }
        else
        {
            Assert.Equal(5000, produced);
            Assert.Equal(5000, model.LargeFiles.Count);
            Assert.Equal("大文件共 5000 项", model.StatusText);
        }
    });

    [Fact]
    public Task CSlimMigrationCompletionPublishesOneResetAndDetachesCompletedRows() => RunOnDispatcherAsync(async () =>
    {
        var model = new CSlimViewModel(null!, null, migrateLarge: (items, _, _, _) =>
        {
            Assert.Equal(5000, items.Count);
            return Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
        }) { DestinationRoot = @"D:\destination" };
        var completed = Enumerable.Range(0, 5000).Select(index => new SelectableLargeFile(
            new SysMgr.Modules.CSlim.LargeFileItem(@"C:\sample\" + index + ".zip", 1, DateTimeOffset.UtcNow,
                SysMgr.Modules.CSlim.LargeFileKind.Installer), true)).ToArray();
        var retained = new SelectableLargeFile(new SysMgr.Modules.CSlim.LargeFileItem(@"C:\sample\keep.zip", 10,
            DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer), false);
        model.LargeFiles.ReplaceAll(completed.Append(retained));
        var collectionChanges = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        var viewChanges = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        model.LargeFiles.CollectionChanged += (_, change) => collectionChanges.Add(change.Action);
        ((System.Collections.Specialized.INotifyCollectionChanged)model.LargeFilesView).CollectionChanged += (_, change) => viewChanges.Add(change.Action);
        await model.MigrateAsync();
        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, Assert.Single(collectionChanges));
        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, Assert.Single(viewChanges));
        Assert.Same(retained, Assert.Single(model.LargeFiles));
        Assert.Same(retained, Assert.Single(model.LargeFilesView.Cast<SelectableLargeFile>()));
        completed[0].IsSelected = false;
        completed[0].IsSelected = true;
        Assert.Contains("已选 0 项", model.LargeFileSummary);
        retained.IsSelected = true;
        Assert.Contains("已选 1 项", model.LargeFileSummary);
        Assert.Contains("10 B", model.LargeFileSummary);
        Assert.False(model.IsScanning);
    });

    [Fact]
    public Task CSlimUnexpectedMigrationCancellationReportsFailureAndKeepsSelection() => RunOnDispatcherAsync(async () =>
    {
        var model = new CSlimViewModel(null!, null, migrateLarge: (_, _, _, _) =>
            Task.FromException<SysMgr.Core.Queue.OperationResult>(new OperationCanceledException("service interrupted")))
            { DestinationRoot = @"D:\destination" };
        var row = new SelectableLargeFile(new SysMgr.Modules.CSlim.LargeFileItem(@"C:\sample\file.zip", 123,
            DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer), true);
        model.LargeFiles.Add(row);
        await model.MigrateAsync();
        Assert.Contains("迁移异常", model.StatusText);
        Assert.Contains("service interrupted", model.StatusText);
        Assert.Contains("历史恢复记录", model.StatusText);
        Assert.DoesNotContain("已取消", model.StatusText);
        Assert.Same(row, Assert.Single(model.LargeFiles));
        Assert.True(row.IsSelected);
        Assert.False(model.IsScanning);
        Assert.True(model.MigrateCommand.CanExecute(null));
    });

    [Fact]
    public Task CSlimMigrationCancellationKeepsRowsAndRejectsLateProgressAndReentry() => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SysMgr.Core.Queue.OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<SysMgr.Core.Queue.OperationProgress>? report = null;
        CancellationToken operationToken = default;
        var calls = 0;
        var model = new CSlimViewModel(null!, null, migrateLarge: (items, destination, progress, token) =>
        {
            calls++;
            report = progress;
            operationToken = token;
            Assert.Equal(@"D:\destination", destination);
            entered.TrySetResult();
            return release.Task;
        }) { DestinationRoot = @"D:\destination" };
        var row = new SelectableLargeFile(new SysMgr.Modules.CSlim.LargeFileItem(
            @"C:\sample\file.zip", 123, DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer), true);
        model.LargeFiles.Add(row);
        var operation = model.MigrateAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(model.CanEditSelection);
            model.DestinationRoot = @"E:\changed-during-operation";
            Assert.Equal(@"D:\destination", model.DestinationRoot);
            await model.MigrateAsync();
            Assert.Equal(1, calls);
            model.CancelCommand.Execute(null);
            Assert.True(operationToken.IsCancellationRequested);
            var stopping = model.StatusText;
            report!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, 0, 1, "late execution"));
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Assert.Equal(stopping, model.StatusText);
        }
        finally
        {
            release.TrySetCanceled(operationToken);
            await operation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Same(row, Assert.Single(model.LargeFiles));
        Assert.True(row.IsSelected);
        Assert.Contains("重新扫描", model.StatusText);
        Assert.False(model.IsScanning);
        Assert.False(model.CancelCommand.CanExecute(null));
        Assert.True(model.CanEditSelection);
        model.DestinationRoot = @"E:\after-operation";
        Assert.Equal(@"E:\after-operation", model.DestinationRoot);
        var final = model.StatusText;
        report!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, 0, 1, "later execution"));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Equal(final, model.StatusText);
    });

    [Fact]
    public Task CleanupRemainingSummaryKeepsPartitionedParentAndChildSizes() => RunOnDispatcherAsync(async () =>
    {
        var parent = Item(JunkKind.AppCache, 100);
        var child = parent with { ItemId = Guid.NewGuid(), Target = Path.Combine(parent.Target, "child"), EstimatedSizeBytes = 40 };
        var service = new FailedCleanup(false, false, remaining: (item, _) => Task.FromResult(item.ItemId == parent.ItemId ? 4L : 5L));
        var model = new CleanupViewModel(service);
        var group = Group();
        group.AddItem(parent);
        group.AddItem(child);
        model.Groups.Add(group);
        await model.RunCleanAsync([parent, child], "测试清理");
        Assert.Equal(9L, model.TotalBytes);
        Assert.Equal(9L, group.TotalBytes);
        Assert.Equal(9L, Assert.Single(group.Tiles).TotalBytes);
        Assert.Contains(child.Target, group.Tiles[0].Items.Single(item => item.ItemId == parent.ItemId).ScanExcludedPaths!);
    });

    [Fact]
    public Task CleanupSummariesDeduplicateParentsAndRefreshWithSelection() => RunOnDispatcherAsync(() =>
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false));
        var group = Group();
        var parent = Item(JunkKind.AppCache, 100);
        group.AddItem(parent);
        group.AddItem(parent with { ItemId = Guid.NewGuid(), Target = parent.Target + "\\" });
        group.AddItem(Item(JunkKind.Temp, 40) with { Target = Path.Combine(parent.Target, "child") });
        group.AddItem(Item(JunkKind.MemoryDump, 20) with { Target = parent.Target + "-other" });
        model.Groups.Add(group);
        Assert.Equal(120, model.TotalBytes);
        Assert.Equal(120, group.TotalBytes);
        Assert.Equal(100, group.Tiles.Single(tile => tile.Kind == JunkKind.AppCache).TotalBytes);
        Assert.Equal(120, model.SelectedBytes);
        Assert.Equal(3, model.SelectedCount);
        group.Tiles.Single(tile => tile.Kind == JunkKind.Temp).IsSelected = false;
        Assert.Equal(120, model.SelectedBytes);
        group.Tiles.Single(tile => tile.Kind == JunkKind.AppCache).IsSelected = false;
        Assert.Equal(20, model.SelectedBytes);
        Assert.Equal(1, model.SelectedCount);
        Assert.DoesNotContain("待复核", model.TotalLabel);
        return Task.CompletedTask;
    });

    [Fact]
    public Task CleanupMixedScopesShowLowerBoundAtEverySummaryLevel() => RunOnDispatcherAsync(() =>
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false));
        var group = Group();
        var parent = Item(JunkKind.AppCache, 100);
        group.AddItem(parent);
        group.AddItem(parent with { ItemId = Guid.NewGuid(), Target = Path.Combine(parent.Target, "child"),
            EstimatedSizeBytes = 40, ScanExcludedPaths = [Path.Combine(parent.Target, "child", "keep")] });
        model.Groups.Add(group);
        Assert.Equal(100, model.TotalBytes);
        Assert.Contains("下限", model.TotalLabel);
        Assert.Contains("待复核", model.SelectedText);
        Assert.Contains("待复核", group.SummaryText);
        Assert.Contains("待复核", Assert.Single(group.Tiles).SizeText);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CleanupProgressMapsDeduplicatedTargetsAndSeparatesBrowserClosing(bool closeBrowser) => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SysMgr.Core.Queue.OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<SysMgr.Core.Queue.OperationProgress>? progress = null;
        IReadOnlyList<JunkItem>? submitted = null;
        var service = new FailedCleanup(false, false, remaining: (_, _) => Task.FromResult(0L),
            enqueueProgress: (items, report, _) => { submitted = items; progress = report; entered.SetResult(); return release.Task; });
        var first = Item(JunkKind.BrowserCache) with { Browser = JunkBrowser.Chrome };
        var duplicate = first with { ItemId = Guid.NewGuid(), Kind = JunkKind.BrowserHistory, Target = first.Target + "\\" };
        var second = Item(JunkKind.Temp) with { Target = @"C:\Other\cache" };
        var input = new List<JunkItem> { first, duplicate, second };
        var model = new CleanupViewModel(service) { KillRunningBrowsers = closeBrowser };
        var group = Group();
        foreach (var item in input) group.AddItem(item);
        model.Groups.Add(group);
        var operation = model.RunCleanAsync(input, "测试清理");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            input.Clear();
            Assert.Equal(3, submitted!.Count);
            if (closeBrowser)
            {
                progress!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, 0, 3, "close"));
                await System.Windows.Threading.Dispatcher.Yield();
                Assert.Contains("正在关闭浏览器", model.StatusText);
                Assert.All(group.Tiles, tile => Assert.False(tile.IsCleaning));
            }
            progress!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, closeBrowser ? 2 : 1, closeBrowser ? 3 : 2, "second"));
            await System.Windows.Threading.Dispatcher.Yield();
            Assert.Contains("（2/2）", model.StatusText);
            Assert.True(group.Tiles.Single(tile => tile.Kind == JunkKind.Temp).IsCleaning);
            Assert.All(group.Tiles.Where(tile => tile.Kind != JunkKind.Temp), tile => Assert.False(tile.IsCleaning));
        }
        finally
        {
            release.TrySetResult(new(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
            await operation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        var final = model.StatusText;
        progress!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, 0, 2, "late"));
        await System.Windows.Threading.Dispatcher.Yield();
        Assert.Equal(final, model.StatusText);
        Assert.All(group.Tiles, tile => Assert.False(tile.IsCleaning));
    });

    [Theory]
    [InlineData("nested")]
    [InlineData("duplicate")]
    [InlineData("shared-exclusion")]
    public Task CleanupVerificationUsesBatchScopeAndDoesNotInventReduction(string mode) => RunOnDispatcherAsync(async () =>
    {
        var childPath = mode == "nested" ? @"C:\Sample\cache\child" : mode == "duplicate" ? @"C:\Sample\cache" : @"C:\Sample\other";
        var retained = Path.Combine(childPath, "keep");
        var first = Item(JunkKind.AppCache) with { ScanExcludedPaths = [retained] };
        var second = first with { ItemId = Guid.NewGuid(), Target = childPath, ScanExcludedPaths = [] };
        var inspected = new List<JunkItem>();
        var service = new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            remaining: (item, _) => { inspected.Add(item); return Task.FromResult(0L); });
        var model = new CleanupViewModel(service);
        var group = Group();
        group.AddItem(first);
        group.AddItem(second);
        model.Groups.Add(group);
        await model.RunCleanAsync([first, second], "测试清理");
        Assert.Equal(mode == "duplicate" ? 1 : 2, inspected.Count);
        Assert.All(inspected, item => Assert.Contains(retained, item.ScanExcludedPaths!));
        if (mode == "nested") Assert.Contains(childPath, inspected[0].ScanExcludedPaths!);
        Assert.Contains("按本次清理范围复核", model.StatusText);
        Assert.DoesNotContain("计量减少", model.StatusText);
        Assert.Equal(0L, Assert.Single(group.Tiles).TotalBytes);
    });

    [Fact]
    public Task LargeUninstallRefreshReplacesSortedViewWithOneCollectionReset() => RunOnDispatcherAsync(async () =>
    {
        var rows = Enumerable.Range(0, 5000).Select(index => new SysMgr.Modules.Uninstall.UninstallItem(
            Guid.NewGuid(), "Sample " + index, null, null, null, index, null, null,
            SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, false, false, null, false)).ToArray();
        var model = new UninstallViewModel(null!, null, (progress, token) => BulkInventory(rows, token));
        var previous = rows[42] with { DisplayName = "Previous" };
        model.Items.Add(previous);
        model.Selected = previous;
        model.SortIndex = 1;
        var changes = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        model.Items.CollectionChanged += (_, change) => changes.Add(change.Action);
        await model.ScanAsync();
        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, Assert.Single(changes));
        Assert.Equal(5000, model.Items.Count);
        Assert.Equal(5000, model.ItemsView.Cast<object>().Count());
        Assert.Same(rows[4999], model.ItemsView.Cast<object>().First());
        Assert.Same(rows[42], model.Selected);
        Assert.Contains("共 5000 款", model.DriveSummaryText);
    });

    private static async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> BulkInventory(
        IEnumerable<SysMgr.Modules.Uninstall.UninstallItem> rows,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            yield return row;
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("partial")]
    [InlineData("success")]
    public Task UninstallRefreshPreservesPreviousRowsUntilComplete(string outcome) => RunOnDispatcherAsync(async () =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new SysMgr.Modules.Uninstall.UninstallItem(Guid.NewGuid(), "Old", null, null, null, null, null, null,
            SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, false, false, null, false);
        var updated = old with { DisplayName = "Updated" };
        var model = new UninstallViewModel(null!, null, (progress, token) => RefreshInventory(progress, token, updated, release.Task, outcome));
        model.Items.Add(old);
        model.Selected = old;
        var scanning = model.ScanAsync();
        Assert.Same(old, Assert.Single(model.Items));
        Assert.Same(old, model.Selected);
        Assert.True(model.IsScanning);
        release.SetResult();
        await scanning;
        if (outcome == "success") Assert.True(model.StatusText.StartsWith("共"), model.StatusText);
        Assert.Same(outcome == "success" ? updated : old, Assert.Single(model.Items));
        Assert.Same(outcome == "success" ? updated : old, model.Selected);
        if (outcome != "success") Assert.Contains("保留上次列表", model.StatusText);
        Assert.False(model.IsBusy);
    });

    private static async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> RefreshInventory(
        IProgress<SysMgr.Modules.ScanProgress>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        SysMgr.Modules.Uninstall.UninstallItem updated, Task release, string outcome)
    {
        yield return updated;
        await release;
        token.ThrowIfCancellationRequested();
        if (outcome == "failure") throw new IOException("failed");
        if (outcome == "cancel") throw new OperationCanceledException();
        progress?.Report(new(SysMgr.Modules.ScanPhase.Done, 1, null, null, null, outcome == "partial" ? 1 : 0));
    }

    [Fact]
    public Task UninstallFilterRefreshesSummaryAndClearsHiddenSelection() => RunOnDispatcherAsync(() =>
    {
        var model = new UninstallViewModel(null!, null);
        var item = new SysMgr.Modules.Uninstall.UninstallItem(Guid.NewGuid(), "Sample", "Publisher", null, null, null, null, null,
            SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, false, false, null, false);
        model.Items.Add(item);
        model.Selected = item;
        model.Filter = "Publisher";
        Assert.Contains("共 1 款", model.DriveSummaryText);
        Assert.Contains("1 款大小未知", model.DriveSummaryText);
        model.Filter = "missing";
        Assert.Contains("没有匹配", model.DriveSummaryText);
        Assert.Null(model.Selected);
        Assert.False(model.UninstallStandardCommand.CanExecute(null));
        Assert.Empty(model.DriveStats);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UninstallInventoryShowsPartialCoverageEvenWithoutItems(bool item) => RunOnDispatcherAsync(async () =>
    {
        var model = new UninstallViewModel(null!, null, (progress, token) => PartialInventory(progress, token, item));
        await model.ScanAsync();
        Assert.Contains("扫描不完整", model.StatusText);
        Assert.Contains("权限不足", model.StatusText);
        Assert.Equal(item ? 1 : 0, model.Items.Count);
        await System.Windows.Threading.Dispatcher.Yield();
        Assert.Contains("扫描不完整", model.StatusText);
    });

    private static async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> PartialInventory(
        IProgress<SysMgr.Modules.ScanProgress>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token, bool item)
    {
        await Task.CompletedTask;
        token.ThrowIfCancellationRequested();
        if (item) yield return new(Guid.NewGuid(), "Sample", null, null, null, null, null, null,
            SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, false, false, null, false);
        progress?.Report(new(SysMgr.Modules.ScanPhase.Done, item ? 1 : 0, null, null, null, 1, ["权限不足"]));
    }

    [Fact]
    public Task UninstallPreparationLocksOtherEntryPointsUntilItEnds() => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var model = new UninstallViewModel(null!, async (_, _) =>
        {
            calls++;
            entered.SetResult();
            await release.Task;
        });
        var item = new SysMgr.Modules.Uninstall.UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, @"C:\sample", null,
            SysMgr.Modules.Uninstall.SoftwareSource.RegistryX64, false, false, null, false);
        model.Selected = item;
        var uninstalling = model.RunUninstallAsync(item, SysMgr.Modules.Uninstall.UninstallMode.Standard);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(model.IsBusy);
        Assert.False(model.ScanCommand.CanExecute(null));
        Assert.False(model.UninstallStandardCommand.CanExecute(null));
        Assert.False(model.UninstallForceCommand.CanExecute(null));
        Assert.False(model.RowUninstallCommand.CanExecute(item));
        await model.RunUninstallAsync(item, SysMgr.Modules.Uninstall.UninstallMode.Force);
        Assert.Equal(1, calls);
        release.SetResult();
        await uninstalling.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsBusy);
        Assert.True(model.ScanCommand.CanExecute(null));
    });

    [Fact]
    public Task ResidualRecommendedSelectionOnlyChangesVisibleEligibleItems() => RunOnDispatcherAsync(() =>
    {
        var model = new ResidualViewModel(new ResidualService((_, _) => throw new NotSupportedException()));
        var visible = Residual("visible-high", false);
        var low = new SelectableResidualItem(Residual("visible-low", false).Item with
        { Verdict = new SafetyVerdict(SafetyLevel.Low, "共享目录", []) }, true);
        var unknown = new SelectableResidualItem(Residual("visible-unknown", false).Item with { EstimatedSizeBytes = null }, false);
        var hidden = Residual("hidden", true);
        foreach (var item in new[] { visible, low, unknown, hidden }) model.Items.Add(item);
        model.FilterText = " visible ";
        Assert.Equal(3, model.ItemsView.Cast<object>().Count());
        var notifications = 0;
        model.CleanCommand.CanExecuteChanged += (_, _) => notifications++;
        model.SelectRecommendedCommand.Execute(null);
        Assert.True(visible.IsSelected);
        Assert.False(low.IsSelected);
        Assert.False(unknown.IsSelected);
        Assert.True(hidden.IsSelected);
        Assert.Contains("已勾选 2 项", model.SelectionSummary);
        Assert.Equal(1, notifications);
        model.ClearSelectionCommand.Execute(null);
        Assert.All(model.Items, item => Assert.False(item.IsSelected));
        Assert.False(model.CleanCommand.CanExecute(null));
        return Task.CompletedTask;
    });

    [Fact]
    public Task ResidualFilterDoesNotExcludeHiddenSelectedItemsFromSubmission() => RunOnDispatcherAsync(async () =>
    {
        var service = new ResidualService((_, _) => Task.FromResult(new SysMgr.Core.Queue.OperationResult(
            Guid.NewGuid(), true, TimeSpan.Zero, null, null)));
        var model = new ResidualViewModel(service);
        var selected = Residual("hidden", true);
        var visible = Residual("visible", false);
        model.Items.Add(selected);
        model.Items.Add(visible);
        model.FilterText = "visible";
        Assert.Same(visible, Assert.Single(model.ItemsView.Cast<SelectableResidualItem>()));
        await model.CleanAsync();
        Assert.Same(selected.Item, Assert.Single(service.Submitted!));
        Assert.Same(visible, Assert.Single(model.Items));
        Assert.Contains("已勾选 0 项", model.SelectionSummary);
    });

    [Fact]
    public Task ResidualResetDetachesOldSelectionAndFilterCanUseSafetyReason() => RunOnDispatcherAsync(() =>
    {
        var model = new ResidualViewModel(new ResidualService((_, _) => throw new NotSupportedException()));
        var old = Residual("old", true);
        model.Items.Add(old);
        model.Items.Clear();
        old.IsSelected = false;
        old.IsSelected = true;
        Assert.Contains("已勾选 0 项", model.SelectionSummary);
        var candidate = new SelectableResidualItem(Residual("new", false).Item with
        { Verdict = new SafetyVerdict(SafetyLevel.Low, "仅发布商关联", []) }, false);
        model.Items.Add(candidate);
        model.FilterText = "no-match-value";
        Assert.False(model.SelectRecommendedCommand.CanExecute(null));
        model.FilterText = "发布商";
        Assert.True(model.SelectRecommendedCommand.CanExecute(null));
        Assert.Same(candidate, Assert.Single(model.ItemsView.Cast<SelectableResidualItem>()));
        Assert.Contains("谨慎处理", candidate.SafetyText);
        Assert.Contains("仅发布商关联", candidate.EvidenceText);
        return Task.CompletedTask;
    });

    private static SelectableResidualItem Residual(string name, bool selected) => new(new ResidualItem(
        Guid.NewGuid(), Guid.NewGuid(), ResidualCategory.File, @"C:\sample\" + name, null,
        new SafetyVerdict(SafetyLevel.High, "test", []), 100, name, name), selected);

    [Fact]
    public Task ResidualCleanupLocksOperationsAndRemovesOnlySubmittedItems() => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var model = new ResidualViewModel(new ResidualService(async (_, _) =>
        {
            calls++;
            entered.SetResult();
            await release.Task;
            return new(Guid.NewGuid(), true, TimeSpan.Zero, null, null);
        }));
        var submitted = Residual("submitted", true);
        var other = Residual("other", false);
        model.Items.Add(submitted);
        model.Items.Add(other);
        var cleaning = model.CleanAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(model.IsBusy);
        Assert.False(model.CanEditSelection);
        Assert.False(model.ScanCommand.CanExecute(null));
        await model.CleanAsync();
        Assert.Equal(1, calls);
        submitted.IsSelected = false;
        other.IsSelected = true; // 即使外部改变模型，也不能用当前选择代替提交集合。
        release.SetResult();
        await cleaning.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(other, Assert.Single(model.Items));
        Assert.False(model.IsBusy);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResidualCancelWaitsForRecoveryAndPreservesManualConflict(bool conflict) => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ResidualViewModel(new ResidualService(async (_, token) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException)
            {
                await recovery.Task;
                if (!conflict) throw;
            }
            return new(Guid.NewGuid(), false, TimeSpan.Zero, "恢复冲突：report.txt", null, RequiresManualRecovery: true);
        }));
        var item = Residual("sample", true);
        model.Items.Add(item);
        var cleaning = model.CleanAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        model.CancelCommand.Execute(null);
        Assert.True(model.IsBusy);
        Assert.False(cleaning.IsCompleted);
        Assert.False(model.CancelCommand.CanExecute(null));
        Assert.Contains("等待执行和恢复", model.StatusText);
        recovery.SetResult();
        await cleaning.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsBusy);
        Assert.Same(item, Assert.Single(model.Items));
        Assert.False(item.IsSelected);
        Assert.Contains(conflict ? "需人工检查" : "已停止", model.StatusText);
    });

    [Fact]
    public Task ResidualWarningsKeepItemsAndLateProgressCannotReplaceResult() => RunOnDispatcherAsync(async () =>
    {
        IProgress<SysMgr.Core.Queue.OperationProgress>? captured = null;
        var model = new ResidualViewModel(new ResidualService((progress, _) =>
        {
            captured = progress;
            return Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null,
                Warnings: ["部分内容未删除"]));
        }));
        var item = Residual("sample", false);
        model.Items.Add(item);
        var changes = 0;
        model.CleanCommand.CanExecuteChanged += (_, _) => changes++;
        item.IsSelected = true;
        Assert.True(changes > 0);
        await model.CleanAsync();
        Assert.Same(item, Assert.Single(model.Items));
        Assert.False(item.IsSelected);
        Assert.Contains("部分内容未删除", model.StatusText);
        var final = model.StatusText;
        captured!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, 0, 1, "迟到进度"));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal(final, model.StatusText);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResidualPartialScanCannotBePresentedAsComplete(bool unknownFile) => RunOnDispatcherAsync(async () =>
    {
        var model = new ResidualViewModel(new ResidualService((_, _) => throw new NotSupportedException(),
            (progress, token) => PartialResidualScan(progress, unknownFile, token)));
        await model.ScanForAsync(new ResidualScanTarget(Guid.NewGuid(), "sample", null, null));
        Assert.Contains("扫描不完整", model.StatusText);
        Assert.Contains("权限不足", model.StatusText);
        Assert.DoesNotContain("预计释放", model.StatusText);
        if (unknownFile) Assert.False(Assert.Single(model.Items).IsSelected);
    });

    private static async IAsyncEnumerable<ResidualItem> PartialResidualScan(IProgress<SysMgr.Modules.ScanProgress>? progress, bool unknownFile,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await Task.CompletedTask;
        token.ThrowIfCancellationRequested();
        if (unknownFile) yield return Residual("sample", false).Item with { EstimatedSizeBytes = null };
        progress?.Report(new(SysMgr.Modules.ScanPhase.Done, unknownFile ? 1 : 0, null, null, null,
            UnreadableCount: 1, UnreadableSamples: ["位置：权限不足"]));
    }

    private sealed class ResidualService(Func<IProgress<SysMgr.Core.Queue.OperationProgress>?, CancellationToken, Task<SysMgr.Core.Queue.OperationResult>> clean,
        Func<IProgress<SysMgr.Modules.ScanProgress>?, CancellationToken, IAsyncEnumerable<ResidualItem>>? scan = null) : IResidualService
    {
        public IReadOnlyList<ResidualItem>? Submitted { get; private set; }
        public string ModuleId => "residual";
        public string DisplayName => "Test";
        public SysMgr.Modules.ModuleVersion Version => new(1, 0, "test");
        public Task InitializeAsync(SysMgr.Modules.IModuleContext context, CancellationToken token) => Task.CompletedTask;
        public Task<SysMgr.Modules.ModuleHealthReport> HealthCheckAsync(CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<ResidualItem> ScanResidualAsync(ResidualScanTarget target, ResidualScanOptions options,
            IProgress<SysMgr.Modules.ScanProgress>? progress, CancellationToken token) => scan?.Invoke(progress, token) ?? throw new NotSupportedException();
        public Task<SysMgr.Core.Queue.OperationResult> EnqueueCleanupAsync(IReadOnlyList<ResidualItem> items,
            ResidualCleanupOptions options, IProgress<SysMgr.Core.Queue.OperationProgress>? progress, CancellationToken token)
        { Submitted = items; return clean(progress, token); }
    }

    [Fact]
    public Task ApplicationPreflightRejectionDoesNotPretendCleanupRanOrStartRemainingScan()
        => RunOnDispatcherAsync(async () =>
    {
        var remainingCalls = 0;
        var service = new FailedCleanup(false, false,
            enqueue: _ => Task.FromException<SysMgr.Core.Queue.OperationResult>(
                new SysMgr.Modules.Cleanup.Errors.ApplicationRunningException(["Code"])),
            remaining: (_, _) => { remainingCalls++; return Task.FromResult(0L); });
        var model = new CleanupViewModel(service);
        var item = Item(JunkKind.AppCache);
        var group = Group();
        group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync([item], "测试清理");
        Assert.Equal(0, remainingCalls);
        Assert.Equal(item.EstimatedSizeBytes, Assert.Single(group.Tiles).TotalBytes);
        Assert.Contains("尚未开始清理", model.StatusText);
        Assert.Contains("Code", model.StatusText);
        Assert.False(model.IsCleaning);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ApplyingSaveLocationRefreshesActualStateAndDistinguishesRefreshFailure(bool refreshFails)
        => RunOnDispatcherAsync(async () =>
    {
        var updated = new SysMgr.Modules.CSlim.SaveLocationSuggestion(
            SysMgr.Modules.CSlim.SaveLocationCategory.NewDocuments, @"D:\", @"D:\", false, "当前无需更新");
        var model = new CSlimViewModel(null!, null,
            applySaveLocations: (_, _, _, _) => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            loadSaveLocations: _ => refreshFails
                ? Task.FromException<IReadOnlyList<SysMgr.Modules.CSlim.SaveLocationSuggestion>>(new IOException("刷新读取失败"))
                : Task.FromResult<IReadOnlyList<SysMgr.Modules.CSlim.SaveLocationSuggestion>>([updated]));
        var original = new SelectableSaveLocation(updated with { CurrentDrive = @"C:\", CanApply = true }, true);
        model.SaveLocations.Add(original);
        await model.ApplySaveLocationsAsync();
        Assert.Contains("保存路径已更新，已有文件未搬迁", model.StatusText);
        Assert.False(Assert.Single(model.SaveLocations).IsSelected);
        Assert.False(model.ApplySaveLocationCommand.CanExecute(null));
        Assert.False(model.IsScanning);
        if (refreshFails)
        {
            Assert.Same(original, Assert.Single(model.SaveLocations));
            Assert.Contains("列表刷新失败", model.StatusText);
            Assert.DoesNotContain("应用异常", model.StatusText);
        }
        else Assert.Same(updated, Assert.Single(model.SaveLocations).Suggestion);
    });

    [Fact]
    public void UnsupportedSaveLocationCannotBeSelectedAndHasChineseLabel()
    {
        var item = new SelectableSaveLocation(new SysMgr.Modules.CSlim.SaveLocationSuggestion(
            SysMgr.Modules.CSlim.SaveLocationCategory.NewApps, @"C:\", @"D:\", false, "不支持"), true);
        Assert.False(item.IsSelected);
        item.IsSelected = true;
        Assert.False(item.IsSelected);
        Assert.Equal("应用", item.CategoryText);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task SaveLocationRefreshKeepsPreviousChoiceOnFailureCancellationOrLateSuccess(int outcome)
        => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var model = new CSlimViewModel(null!, null, loadSaveLocations: async token =>
        {
            calls++;
            entered.SetResult();
            if (outcome == 1) await Task.Delay(Timeout.Infinite, token);
            else await release.Task;
            if (outcome == 0) throw new IOException("读取失败");
            return [];
        });
        var previous = new SelectableSaveLocation(new SysMgr.Modules.CSlim.SaveLocationSuggestion(
            SysMgr.Modules.CSlim.SaveLocationCategory.NewDocuments, @"C:\", @"D:\", true, "test"), true);
        model.SaveLocations.Add(previous);
        var operation = model.LoadSaveLocationsAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await model.LoadSaveLocationsAsync();
        Assert.Equal(1, calls);
        Assert.Same(previous, Assert.Single(model.SaveLocations));
        if (outcome != 0) model.CancelCommand.Execute(null);
        release.SetResult();
        await operation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(previous, Assert.Single(model.SaveLocations));
        Assert.True(previous.IsSelected);
        Assert.Contains("保留上次", model.StatusText);
        Assert.Contains(outcome == 0 ? "加载失败" : "已取消", model.StatusText);
        Assert.False(model.IsScanning);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CDriveAnalysisKeepsPreviousResultsWhenRefreshFailsOrIsCanceled(bool cancel)
        => RunOnDispatcherAsync(async () =>
    {
        var category = new SysMgr.Modules.CSlim.CDriveCategorySize(default, 200, "上次分类");
        var initial = new SysMgr.Modules.CSlim.CDriveAnalysis(@"C:\", 1000, 400, [category], DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        IProgress<SysMgr.Modules.ScanProgress>? oldProgress = null;
        var model = new CSlimViewModel(null!, null, analyze: async (_, progress, token) =>
        {
            if (++calls == 1) return initial;
            oldProgress = progress;
            entered.SetResult();
            if (cancel) await Task.Delay(Timeout.Infinite, token);
            else await release.Task;
            throw new IOException("测试读取失败");
        }, detectResidual: () => []);
        await model.AnalyzeAsync();
        var operation = model.AnalyzeAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(category, Assert.Single(model.AnalysisCategories));
        if (cancel) model.CancelCommand.Execute(null);
        else release.SetResult();
        await operation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(initial, model.Analysis);
        Assert.Same(category, Assert.Single(model.AnalysisCategories));
        Assert.Contains("保留上次分析结果", model.StatusText);
        Assert.False(model.IsScanning);
        var final = model.StatusText;
        oldProgress!.Report(new(SysMgr.Modules.ScanPhase.Enumerating, 999, null, null, "迟到"));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal(final, model.StatusText);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResidualDetectionFailureKeepsUpdatedAnalysisAndPreviousResiduals(bool cancel)
        => RunOnDispatcherAsync(async () =>
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var analysis = new SysMgr.Modules.CSlim.CDriveAnalysis(@"C:\", 1000, 400, [], DateTimeOffset.UtcNow);
        var model = new CSlimViewModel(null!, null, analyze: (_, _, _) => Task.FromResult(analysis), detectResidual: () =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("测试未释放");
            if (!cancel) throw new IOException("残留读取失败");
            return [];
        });
        var previous = new SelectableWindowsResidual(new SysMgr.Modules.CSlim.WindowsResidualItem(
            SysMgr.Modules.CSlim.WindowsResidualKind.UpdateDownload, @"C:\sample", 100, "test"), true);
        model.WindowsResiduals.Add(previous);
        var operation = model.AnalyzeAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Same(analysis, model.Analysis);
            if (cancel) model.CancelCommand.Execute(null);
        }
        finally { release.Set(); }
        await operation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(analysis, model.Analysis);
        Assert.Same(previous, Assert.Single(model.WindowsResiduals));
        Assert.Contains(cancel ? "残留检测已取消" : "残留检测失败", model.StatusText);
        Assert.DoesNotContain("分析失败", model.StatusText);
        Assert.False(model.IsScanning);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task CancelWindowsResidualWaitsForRecoveryAndPreservesFailurePriority(int outcome)
        => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submissions = 0;
        IProgress<SysMgr.Core.Queue.OperationProgress>? progress = null;
        var model = new CSlimViewModel(null!, null, async (_, report, token) =>
        {
            submissions++;
            progress = report;
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException)
            {
                await recovery.Task;
                if (outcome == 0) throw;
            }
            return new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), false, TimeSpan.Zero,
                outcome == 2 ? "恢复冲突：recovery.txt" : "已回滚", null, RequiresManualRecovery: outcome == 2);
        });
        var entry = new SelectableWindowsResidual(new SysMgr.Modules.CSlim.WindowsResidualItem(
            SysMgr.Modules.CSlim.WindowsResidualKind.UpdateDownload, @"C:\sample-residual", 100, "测试"), true);
        model.WindowsResiduals.Add(entry);
        var operation = model.CleanWindowsResidualAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(model.CancelCommand.CanExecute(null));
        model.CancelCommand.Execute(null);
        Assert.True(model.IsScanning);
        Assert.False(operation.IsCompleted);
        Assert.Contains("等待执行和恢复", model.StatusText);
        Assert.False(model.CancelCommand.CanExecute(null));
        Assert.False(model.AnalyzeCommand.CanExecute(null));
        await model.CleanWindowsResidualAsync();
        Assert.Equal(1, submissions);
        recovery.SetResult();
        await operation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsScanning);
        Assert.Same(entry, Assert.Single(model.WindowsResiduals));
        Assert.False(entry.IsSelected);
        Assert.Contains("重新检测", model.StatusText);
        if (outcome == 2)
        {
            Assert.Contains("需人工检查", model.StatusText);
            Assert.DoesNotContain("清除已停止", model.StatusText);
        }
        else Assert.Contains("已停止", model.StatusText);
        var final = model.StatusText;
        progress!.Report(new(Guid.NewGuid(), SysMgr.Core.Queue.OperationStage.Executing, 0, 1, "迟到进度"));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal(final, model.StatusText);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public Task WindowsResidualWarningsRemainVisibleAndDoNotRemoveUnverifiedLocations(bool success, bool warnings)
        => RunOnDispatcherAsync(async () =>
    {
        var model = new CSlimViewModel(null!, null, (_, _, _) => Task.FromResult(
            new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), success, TimeSpan.Zero,
                success ? null : "执行失败", null, Warnings: warnings ? ["2 个项目未删除：文件正在使用"] : null)));
        var entry = new SelectableWindowsResidual(new SysMgr.Modules.CSlim.WindowsResidualItem(
            SysMgr.Modules.CSlim.WindowsResidualKind.UpdateDownload, @"C:\sample-residual", 100, "测试"), true);
        model.WindowsResiduals.Add(entry);
        await model.CleanWindowsResidualAsync();
        Assert.False(model.IsScanning);
        if (success && !warnings)
        {
            Assert.Empty(model.WindowsResiduals);
            Assert.DoesNotContain("执行提示", model.StatusText);
        }
        else
        {
            Assert.Same(entry, Assert.Single(model.WindowsResiduals));
            Assert.Contains("2 个项目未删除", model.StatusText);
            if (success)
            {
                Assert.False(entry.IsSelected);
                Assert.Contains("清理前估算", model.StatusText);
                Assert.False(model.CleanWindowsResidualCommand.CanExecute(null));
            }
            else Assert.Contains("清除未完成", model.StatusText);
        }
    });

    [Fact]
    public void WarningSummaryIsBoundedAndRecoveryFailureKeepsPriority()
    {
        var result = new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), false, TimeSpan.Zero, "恢复冲突", null,
            Warnings: ["", "  ", new string('警', 2000), "重复提示", "重复提示"], RequiresManualRecovery: true);
        var text = OperationResultPresentation.Failure(result, "搬家", true);
        Assert.Contains("需人工检查", text);
        Assert.Contains("执行提示", text);
        Assert.Contains("执行日志", text);
        Assert.True(text.Length < 400);
        Assert.Equal("", OperationResultPresentation.WarningSuffix(["", "  "]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HistoryAllowsCancelOnlyBeforeRestoreStarts(bool started) => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "migration", null,
            "Sample", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new HistorySource([entry]);
        var model = new HistoryViewModel(source, async (id, progress, token) =>
        {
            if (started) progress!.Report(new(id, SysMgr.Core.Queue.OperationStage.RollingBack, 0, 1, "正在恢复"));
            entered.SetResult();
            if (started) await release.Task;
            else await Task.Delay(Timeout.Infinite, token);
            source.CurrentEntries = [entry with { Status = SysMgr.Core.Rollback.SnapshotStatus.RolledBack }];
            return new SysMgr.Core.Rollback.RollbackResult(true, null, []);
        });
        await model.RefreshAsync();
        model.Selected = entry;
        var restore = model.RollbackAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(!started, model.CancelRestoreWaitCommand.CanExecute(null));
        model.CancelRestoreWaitCommand.Execute(null);
        if (started)
        {
            Assert.False(restore.IsCompleted);
            release.SetResult();
        }
        await restore.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsBusy);
        Assert.False(model.IsRestoring);
        Assert.Contains(started ? "恢复完成" : "尚未开始恢复", model.StatusText);
    });

    [Fact]
    public Task HistoryShowsVerificationBytesAndIgnoresLateRecoveryProgress() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "migration", null,
            "Sample", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<SysMgr.Core.Queue.OperationProgress>? captured = null;
        var source = new HistorySource([entry]);
        var model = new HistoryViewModel(source, async (id, progress, _) =>
        {
            captured = progress;
            progress!.Report(new(id, SysMgr.Core.Queue.OperationStage.RollingBack, 0, 1, "正在校验恢复副本：application.dat", 1024 * 1024, 2 * 1024 * 1024));
            entered.TrySetResult();
            await release.Task;
            source.CurrentEntries = [entry with { Status = SysMgr.Core.Rollback.SnapshotStatus.RolledBack }];
            return new SysMgr.Core.Rollback.RollbackResult(true, null, []);
        });
        await model.RefreshAsync();
        model.Selected = entry;
        var restoring = model.RollbackAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Contains("application.dat", model.StatusText);
        Assert.Contains("已处理 1 MB / 2 MB", model.StatusText);
        Assert.False(model.CancelRestoreWaitCommand.CanExecute(null));
        release.TrySetResult();
        await restoring.WaitAsync(TimeSpan.FromSeconds(2));
        captured!.Report(new(entry.OpId, SysMgr.Core.Queue.OperationStage.RollingBack, 0, 1, "迟到的校验进度", 1, 2));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Equal("恢复完成", model.StatusText);
    });

    [Fact]
    public Task HistoryUsesSerializedRestoreEntryAndDisplaysItsConflicts() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "migration", null,
            "Sample", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var source = new HistorySource([entry]);
        var calls = 0;
        var model = new HistoryViewModel(source, (id, _, _) =>
        {
            Assert.Equal(entry.OpId, id);
            calls++;
            return Task.FromResult(new SysMgr.Core.Rollback.RollbackResult(false, null, ["controlled conflict"]));
        });
        await model.RefreshAsync();
        model.Selected = entry;
        await model.RollbackAsync();
        Assert.Equal(1, calls);
        Assert.Equal(0, source.RestoreCalls);
        Assert.Equal("controlled conflict", Assert.Single(model.Conflicts));
        Assert.Contains("恢复未完成", model.StatusText);
    });

    [Fact]
    public Task HistoryRefreshFailureDoesNotReplaceSuccessfulRecoveryWithExecutionError() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "migration", null,
            "Sample", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var source = new HistorySource([entry]) { FailAfterRollback = true };
        var model = new HistoryViewModel(source);
        await model.RefreshAsync();
        model.Selected = entry;
        await model.RollbackAsync();
        Assert.Contains("恢复流程已结束", model.StatusText);
        Assert.Contains("历史列表刷新失败", model.StatusText);
        Assert.DoesNotContain("回滚异常", model.StatusText);
        Assert.Null(model.Selected);
        Assert.False(model.IsBusy);
        Assert.Same(entry, Assert.Single(model.Entries));
    });

    [Fact]
    public Task HistoryLoadsOffDispatcherAndCancellationPreservesOldRecords() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "cleanup", null,
            "Previous", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var source = new HistorySource([entry]);
        var model = new HistoryViewModel(source);
        var dispatcherThread = Environment.CurrentManagedThreadId;
        await model.RefreshAsync();
        Assert.NotEqual(dispatcherThread, source.EnumerationThread);
        source.WaitForCancellation = true;
        model.Selected = entry;
        var refresh = model.RefreshAsync();
        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(model.IsBusy);
        Assert.True(model.CancelRefreshCommand.CanExecute(null));
        model.CancelRefreshCommand.Execute(null);
        await refresh.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(entry, Assert.Single(model.Entries));
        Assert.Contains("刷新已取消", model.StatusText);
        Assert.Same(entry, model.Selected);
        Assert.False(model.IsRefreshing);
        Assert.False(model.IsBusy);
        Assert.False(model.CancelRefreshCommand.CanExecute(null));
        Assert.True(model.RefreshCommand.CanExecute(null));
    });

    [Fact]
    public Task FailedHistoryRefreshPreservesPreviouslyLoadedEntries() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "cleanup", null,
            "Previous record", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var source = new HistorySource([entry]);
        var model = new HistoryViewModel(source);
        await model.RefreshAsync();
        source.FailAfterFirst = true;
        model.Selected = entry;
        await model.RefreshAsync();
        Assert.Same(entry, Assert.Single(model.Entries));
        Assert.Contains("加载失败", model.StatusText);
        Assert.Same(entry, model.Selected);
        Assert.False(model.IsBusy);
    });

    [Fact]
    public Task HistorySortsByTimeAndClearsSelectionHiddenByFilter() => RunOnDispatcherAsync(async () =>
    {
        var older = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(-1), "cleanup", null,
            "清理缓存", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var newer = older with { OpId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, Description = @"搬家 C:\Sample", ModuleId = "migration" };
        var model = new HistoryViewModel(new HistorySource([older, newer]));
        await model.RefreshAsync();
        Assert.Equal("共 2 条历史记录", model.StatusText);
        Assert.Same(newer, model.EntriesView.Cast<SysMgr.Core.Rollback.RollbackEntry>().First());
        model.Selected = newer;
        Assert.True(model.RollbackCommand.CanExecute(null));
        model.SearchText = "清理缓存";
        Assert.Same(older, Assert.Single(model.EntriesView.Cast<SysMgr.Core.Rollback.RollbackEntry>()));
        Assert.Null(model.Selected);
        Assert.False(model.RollbackCommand.CanExecute(null));
        model.SearchText = "执行已提交";
        Assert.Equal(2, model.EntriesView.Cast<object>().Count());
        model.SearchText = newer.OpId.ToString();
        Assert.Same(newer, Assert.Single(model.EntriesView.Cast<SysMgr.Core.Rollback.RollbackEntry>()));
    });

    [Fact]
    public Task HistoryRefreshRebindsSelectionAndDropsMissingOrFilteredRecords() => RunOnDispatcherAsync(async () =>
    {
        var entry = new SysMgr.Core.Rollback.RollbackEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "migration", null,
            "selected operation", SysMgr.Core.Rollback.RollbackStrategy.Copy, 100, SysMgr.Core.Rollback.SnapshotStatus.Committed);
        var source = new HistorySource([entry]);
        var model = new HistoryViewModel(source);
        await model.RefreshAsync();
        model.Selected = entry;
        var updated = entry with { Description = "updated operation" };
        source.CurrentEntries = [updated];
        await model.RefreshAsync();
        Assert.Same(updated, model.Selected);
        Assert.True(model.RollbackCommand.CanExecute(null));
        model.SearchText = "updated";
        source.CurrentEntries = [updated with { Description = "hidden operation" }];
        await model.RefreshAsync();
        Assert.Null(model.Selected);
        Assert.False(model.RollbackCommand.CanExecute(null));
        model.SearchText = "";
        model.Selected = Assert.Single(model.Entries);
        source.CurrentEntries = [];
        await model.RefreshAsync();
        Assert.Null(model.Selected);
        Assert.Empty(model.Entries);
    });

    private sealed class HistorySource(IReadOnlyList<SysMgr.Core.Rollback.RollbackEntry> entries) : SysMgr.Core.Rollback.IRollbackEngine
    {
        public IReadOnlyList<SysMgr.Core.Rollback.RollbackEntry> CurrentEntries { get; set; } = entries;
        public bool FailAfterFirst { get; set; }
        public bool FailAfterRollback { get; set; }
        public int RestoreCalls { get; private set; }
        public bool WaitForCancellation { get; set; }
        public int EnumerationThread { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<SysMgr.Core.Rollback.SnapshotHandle> CreateSnapshotAsync(SysMgr.Core.Operations.OperationPlan plan, CancellationToken ct)
            => throw new NotSupportedException();
        public Task CommitAsync(SysMgr.Core.Rollback.SnapshotHandle handle, CancellationToken ct) => throw new NotSupportedException();
        public Task<SysMgr.Core.Rollback.RollbackResult> RollbackAsync(Guid id, CancellationToken ct)
        {
            RestoreCalls++;
            FailAfterFirst = FailAfterRollback;
            return Task.FromResult(new SysMgr.Core.Rollback.RollbackResult(true, null, []));
        }
        public async IAsyncEnumerable<SysMgr.Core.Rollback.RollbackEntry> EnumerateHistoryAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            EnumerationThread = Environment.CurrentManagedThreadId;
            if (WaitForCancellation)
            {
                Entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            foreach (var entry in CurrentEntries)
            {
                ct.ThrowIfCancellationRequested();
                yield return entry;
                if (FailAfterFirst) throw new IOException("History read interrupted");
            }
        }
    }

    [Fact]
    public async Task DisabledCleanupCancelCannotOverwriteCompletedResult()
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false));
        await model.RunCleanAsync([Item(JunkKind.BrowserCache)], "测试清理");
        var final = model.StatusText;
        Assert.False(model.CancelCleanCommand.CanExecute(null));
        model.CancelCleanCommand.Execute(null);
        Assert.Equal(final, model.StatusText);
    }

    [Fact]
    public Task DisabledMigrationCancelCommandsPreserveIdleStatus() => RunOnDispatcherAsync(() =>
    {
        var software = new SoftwareMoveViewModel(null!);
        var softwareStatus = software.StatusText;
        Assert.False(software.CancelScanCommand.CanExecute(null));
        Assert.False(software.CancelMoveCommand.CanExecute(null));
        software.CancelScanCommand.Execute(null);
        software.CancelMoveCommand.Execute(null);
        Assert.Equal(softwareStatus, software.StatusText);
        var migration = new MigrationViewModel(null!);
        var migrationStatus = migration.StatusText;
        Assert.False(migration.CancelCommand.CanExecute(null));
        migration.CancelCommand.Execute(null);
        Assert.Equal(migrationStatus, migration.StatusText);
        return Task.CompletedTask;
    });

    [Fact]
    public Task InlineSoftwareScanCancellationPreservesFinalStatus() => RunOnDispatcherAsync(async () =>
    {
        var model = new SoftwareMoveViewModel(null!, null, null, (_, token) => InlineCancelInventory(token));
        model.ApplyEntries([new SoftwareMoveEntry("Previous", null, null, @"C:\previous", 100, null)]);
        var scan = model.ScanAsync();
        model.CancelScanCommand.Execute(null);
        await scan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsBusy);
        Assert.Contains("保留上次", model.StatusText);
        Assert.DoesNotContain("正在取消", model.StatusText);
    });

    private static async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> InlineCancelInventory(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var completion = new TaskCompletionSource();
        using var registration = token.Register(() => completion.TrySetCanceled(token));
        await completion.Task;
        yield break;
    }

    [Fact]
    public Task InlineCleanupCancellationCannotOverwriteFinalStatus() => RunOnDispatcherAsync(async () =>
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false, enqueue: token =>
        {
            var completion = new TaskCompletionSource<SysMgr.Core.Queue.OperationResult>();
            token.Register(() => completion.TrySetCanceled(token));
            return completion.Task;
        }));
        var item = Item(JunkKind.BrowserCache);
        var group = Group();
        group.AddItem(item);
        model.Groups.Add(group);
        var clean = model.RunCleanAsync([item], "测试清理");
        model.CancelCleanCommand.Execute(null);
        await clean.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsCleaning);
        Assert.Contains("已取消", model.StatusText);
        Assert.DoesNotContain("正在停止", model.StatusText);
    });

    [Fact]
    public Task PreviousCleanupProgressCannotOverwriteNextScanStatus() => RunOnDispatcherAsync(async () =>
    {
        IProgress<SysMgr.Modules.ScanProgress>? previous = null;
        var calls = 0;
        var model = new CleanupViewModel(new FailedCleanup(false, false, scan: (_, progress, token) =>
        {
            if (++calls == 1) { previous = progress; return EmptyJunk(); }
            previous!.Report(new(SysMgr.Modules.ScanPhase.Enumerating, 999, null, null, "old scan"));
            return WaitingJunk(token);
        }));
        await model.ScanAsync();
        var scan = model.ScanAsync();
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.DoesNotContain("999", model.StatusText);
        model.CancelCommand.Execute(null);
        await scan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsScanning);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CleanupScanLocationClearsAndIgnoresLateProgress(bool cancel) => RunOnDispatcherAsync(async () =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<SysMgr.Modules.ScanProgress>? captured = null;
        var model = new CleanupViewModel(new FailedCleanup(false, false, scan: (_, progress, token) =>
        { captured = progress; return WaitForRelease(token); }));
        var scan = model.ScanAsync();
        var path = @"C:\cache\" + new string('x', 180);
        captured!.Report(new(SysMgr.Modules.ScanPhase.Sizing, 0, null, 0, path, ExaminedCount: 0));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Equal(path, model.ScanCurrentPath);
        Assert.Contains("当前目标", model.StatusText);
        if (cancel) model.CancelCommand.Execute(null);
        else release.TrySetResult();
        await scan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsScanning);
        Assert.Empty(model.ScanCurrentPath);
        captured.Report(new(SysMgr.Modules.ScanPhase.Sizing, 999, null, 1, @"C:\late", ExaminedCount: 999));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Empty(model.ScanCurrentPath);
        Assert.DoesNotContain("999", model.StatusText);

        async IAsyncEnumerable<JunkItem> WaitForRelease([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await release.Task.WaitAsync(token);
            yield break;
        }
    });

    private static async IAsyncEnumerable<JunkItem> EmptyJunk()
    {
        await Task.CompletedTask;
        yield break;
    }

    [Fact]
    public async Task CleanupCanceledRescanRestoresGroupAndSelection()
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false,
            scan: (_, _, token) => WaitingJunk(token)));
        var group = Group();
        group.AddItem(Item(JunkKind.BrowserCache));
        var tile = Assert.Single(group.Tiles);
        tile.IsSelected = true;
        model.Groups.Add(group);
        var scan = model.ScanAsync();
        Assert.True(model.IsScanning);
        model.CancelCommand.Execute(null);
        await scan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(group, Assert.Single(model.Groups));
        Assert.True(tile.IsSelected);
        Assert.Equal(1, model.SelectedCount);
        Assert.Contains("保留上次", model.StatusText);
        Assert.False(model.IsBusy);
        Assert.True(model.ScanCommand.CanExecute(null));
    }

    private static async IAsyncEnumerable<JunkItem> WaitingJunk(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        yield return Item(JunkKind.Temp);
        await Task.Delay(Timeout.Infinite, token);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task CleanupFailedRescanPreservesPreviousSelectionAndCanRetry(bool hasPrevious, bool unexpectedCancellation) => RunOnDispatcherAsync(async () =>
    {
        var calls = 0;
        var model = new CleanupViewModel(new FailedCleanup(false, false,
            scan: (_, _, _) => ++calls == 1 ? FailingJunk(unexpectedCancellation) : SuccessfulJunk()));
        var previous = Group();
        previous.AddItem(Item(JunkKind.BrowserCache));
        var tile = Assert.Single(previous.Tiles);
        tile.IsSelected = false;
        if (hasPrevious) model.Groups.Add(previous);
        await model.ScanAsync();
        Assert.Contains("扫描未完成", model.StatusText);
        Assert.Contains("controlled scan failure", model.StatusText);
        Assert.DoesNotContain("已取消", model.StatusText);
        Assert.False(model.IsBusy);
        if (hasPrevious)
        {
            Assert.Same(previous, Assert.Single(model.Groups));
            Assert.False(tile.IsSelected);
            Assert.Equal(0, model.SelectedCount);
            Assert.Contains("保留上次", model.StatusText);
        }
        else Assert.Equal(JunkKind.Temp, Assert.Single(Assert.Single(model.Groups).Tiles).Kind);
        await model.ScanAsync();
        Assert.False(model.IsBusy);
        Assert.DoesNotContain("扫描未完成", model.StatusText);
        Assert.Equal(JunkKind.Temp, Assert.Single(Assert.Single(model.Groups).Tiles).Kind);
        Assert.Single(Assert.Single(Assert.Single(model.Groups).Tiles).Items);
        Assert.DoesNotContain(previous, model.Groups);
    });

    private static async IAsyncEnumerable<JunkItem> FailingJunk(bool unexpectedCancellation = false)
    {
        await Task.CompletedTask;
        yield return Item(JunkKind.Temp);
        if (unexpectedCancellation) throw new OperationCanceledException("controlled scan failure");
        throw new IOException("controlled scan failure");
    }

    private static async IAsyncEnumerable<JunkItem> SuccessfulJunk()
    {
        await Task.CompletedTask;
        yield return Item(JunkKind.Temp);
    }

    [Fact]
    public void IncompleteCleanupScanExplainsCoverageFailure()
    {
        var status = CleanupViewModel.DescribeIncompleteScan(new(SysMgr.Modules.ScanPhase.Done, 0,
            null, null, null, UnreadableCount: 1, UnreadableSamples: ["Chrome：拒绝访问"]));
        Assert.Contains("扫描不完整", status);
        Assert.Contains("Chrome", status);
        Assert.DoesNotContain("未发现", status);
    }

    [Fact]
    public Task CSlimCanceledRescanRestoresPreviousRowsAndSelection() => RunOnDispatcherAsync(async () =>
    {
        var model = new CSlimViewModel(null!, (_, _, token) => WaitingLargeFiles(token));
        var previous = new SelectableLargeFile(new SysMgr.Modules.CSlim.LargeFileItem(
            @"C:\sample\previous.zip", 123, DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer), true);
        model.LargeFiles.Add(previous);
        var scan = model.ScanLargeAsync();
        Assert.True(model.IsScanning);
        Assert.True(model.CancelCommand.CanExecute(null));
        model.CancelCommand.Execute(null);
        await scan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(previous, Assert.Single(model.LargeFiles));
        Assert.True(previous.IsSelected);
        Assert.Contains("已选 1 项", model.LargeFileSummary);
        Assert.Contains("保留上次", model.StatusText);
        Assert.False(model.IsScanning);
        Assert.True(model.ScanLargeFilesCommand.CanExecute(null));
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task CSlimFailedRescanPreservesSelectionAndRecoversOnRetry(bool hasPrevious, bool unexpectedCancellation) => RunOnDispatcherAsync(async () =>
    {
        var calls = 0;
        var model = new CSlimViewModel(null!, (_, _, _) => LargeFilesWithOptionalFailure(++calls == 1, unexpectedCancellation));
        var previous = new SelectableLargeFile(new SysMgr.Modules.CSlim.LargeFileItem(
            @"C:\sample\previous.zip", 123, DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer), true);
        if (hasPrevious) model.LargeFiles.Add(previous);
        await model.ScanLargeAsync();
        Assert.Contains("扫描未完成", model.StatusText);
        Assert.Contains("controlled scan failure", model.StatusText);
        Assert.DoesNotContain("已取消", model.StatusText);
        Assert.False(model.IsScanning);
        Assert.True(model.ScanLargeFilesCommand.CanExecute(null));
        if (hasPrevious)
        {
            Assert.Same(previous, Assert.Single(model.LargeFiles));
            Assert.True(previous.IsSelected);
            Assert.Contains("已选 1 项", model.LargeFileSummary);
            Assert.Contains("保留上次", model.StatusText);
        }
        else Assert.False(Assert.Single(model.LargeFiles).IsSelected);
        await model.ScanLargeAsync();
        Assert.DoesNotContain("扫描未完成", model.StatusText);
        Assert.Equal(@"C:\sample\new.zip", Assert.Single(model.LargeFiles).Item.Path);
        Assert.False(model.LargeFiles[0].IsSelected);
        previous.IsSelected = false;
        previous.IsSelected = true;
        Assert.Contains("已选 0 项", model.LargeFileSummary);
    });

    private static async IAsyncEnumerable<SysMgr.Modules.CSlim.LargeFileItem> LargeFilesWithOptionalFailure(bool fail, bool unexpectedCancellation = false)
    {
        await Task.CompletedTask;
        yield return new(@"C:\sample\new.zip", 456, DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer);
        if (fail && unexpectedCancellation) throw new OperationCanceledException("controlled scan failure");
        if (fail) throw new IOException("controlled scan failure");
    }

    [Fact]
    public Task CSlimFailedScanRestoresThousandsOfRowsWithOneReplacement() => RunOnDispatcherAsync(async () =>
    {
        var model = new CSlimViewModel(null!, (_, _, _) => LargeFilesWithOptionalFailure(true));
        var previous = Enumerable.Range(0, 5000).Select(index => new SelectableLargeFile(
            new SysMgr.Modules.CSlim.LargeFileItem(@"C:\sample\" + index + ".zip", index + 1,
                DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer), true)).ToArray();
        model.LargeFiles.ReplaceAll(previous);
        var resets = 0;
        var adds = 0;
        model.LargeFiles.CollectionChanged += (_, change) =>
        {
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add) adds++;
        };
        await model.ScanLargeAsync();
        Assert.Equal(2, resets); // Initial clear and one complete restoration.
        Assert.Equal(1, adds); // Only the partial scan item, not 5,000 restored rows.
        Assert.Equal(previous, model.LargeFiles);
        Assert.Contains("已选 5000 项", model.LargeFileSummary);
        Assert.Same(previous[^1], model.LargeFilesView.Cast<SelectableLargeFile>().First());
        previous[0].IsSelected = false;
        Assert.Contains("已选 4999 项", model.LargeFileSummary);
    });

    private static Task RunOnDispatcherAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await action(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background); }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async IAsyncEnumerable<SysMgr.Modules.CSlim.LargeFileItem> WaitingLargeFiles(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        yield return new(@"C:\sample\new.zip", 456, DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer);
        await Task.Delay(Timeout.Infinite, token);
    }

    [Fact]
    public async Task SoftwareRecoveryConflictStopsBatchAndRetainsUnfinishedItems()
    {
        var submitted = 0;
        var planId = Guid.NewGuid();
        var recoveryId = Guid.NewGuid();
        var fullWarning = new string('警', 1000) + "完整警告末尾";
        var model = new SoftwareMoveViewModel(null!, (_, _, _) =>
        {
            submitted++;
            return Task.FromResult(new SysMgr.Core.Queue.OperationResult(planId, false, TimeSpan.Zero,
                "恢复冲突；报告：recovery.txt", recoveryId, Warnings: [fullWarning], RequiresManualRecovery: true));
        }, (_, _) => Task.FromResult(false));
        model.DestinationPath = @"D:\software-move-test";
        var items = Enumerable.Range(1, 2).Select(index => new SoftwareMoveItemViewModel(
            new SoftwareMoveEntry("Sample " + index, null, null, @"C:\sample-" + index, 100, null))).ToArray();
        foreach (var item in items) model.Items.Add(item);
        await model.MoveAsync(items);
        Assert.Equal(1, submitted);
        Assert.Equal(2, model.Items.Count);
        Assert.Empty(model.Records);
        Assert.Contains("需人工检查", model.StatusText);
        Assert.Contains("recovery.txt", model.StatusText);
        Assert.True(model.HasExecutionDetails);
        Assert.Contains(planId.ToString(), model.ExecutionDetails);
        Assert.Contains(recoveryId.ToString(), model.ExecutionDetails);
        Assert.Contains(fullWarning, model.ExecutionDetails);
        Assert.Contains(items[0].InstallPath, model.ExecutionDetails);
        Assert.False(model.IsMoving);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryFailureTakesPriorityOverCancellation(bool cancellationRequested)
    {
        var result = new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), false, TimeSpan.Zero,
            "目标已被修改；报告：sample-report.txt", Guid.NewGuid(), RequiresManualRecovery: true);
        var status = CleanupViewModel.DescribeFailure(result, cancellationRequested);
        Assert.Contains("需人工检查", status);
        Assert.Contains("执行及恢复状态", status);
        Assert.Contains(result.RollbackOpId!.Value.ToString(), status);
        Assert.Contains("sample-report.txt", status);
        Assert.DoesNotContain("清理已停止", status);
    }

    [Fact]
    public async Task CancelCleanupWaitsForServiceRecoveryAndRechecksRemaining()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FailedCleanup(false, false, async token =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { await recovery.Task; }
            throw new InvalidOperationException("Unreachable");
        });
        var model = new CleanupViewModel(service);
        var item = Item(JunkKind.BrowserCache);
        var group = Group();
        group.AddItem(item);
        model.Groups.Add(group);
        var clean = model.RunCleanAsync([item], "测试清理");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(model.CancelCleanCommand.CanExecute(null));
        model.CancelCleanCommand.Execute(null);
        Assert.True(model.IsCleaning);
        Assert.False(clean.IsCompleted);
        Assert.False(model.CancelCleanCommand.CanExecute(null));
        Assert.False(model.ScanCommand.CanExecute(null));
        recovery.SetResult();
        await clean.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsCleaning);
        Assert.Contains("已取消", model.StatusText);
        Assert.Equal(25, Assert.Single(group.Tiles).TotalBytes);
        Assert.True(model.ScanCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FailedCleanupRechecksRemainingInsteadOfKeepingOldSize(bool throws, bool unreadable)
    {
        var model = new CleanupViewModel(new FailedCleanup(throws, unreadable));
        var group = Group();
        var item = Item(JunkKind.BrowserCache);
        group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync([item], "测试清理");
        var tile = Assert.Single(group.Tiles);
        Assert.Equal(unreadable ? 0 : 25, tile.TotalBytes);
        Assert.Contains(unreadable ? "待复核" : "剩余", tile.SizeText);
        Assert.Contains(unreadable ? "无法复核" : "重新统计", model.StatusText);
        Assert.False(model.IsCleaning);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task StopVerificationPreservesCompletedMeasurementsAndMarksOtherLocationsUnknown(bool success, bool ignoresCancellation)
        => RunOnDispatcherAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var service = new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), success, TimeSpan.Zero,
                success ? null : "执行失败", null)),
            remaining: async (_, token) =>
            {
                if (++calls == 1) return 25;
                entered.SetResult();
                if (ignoresCancellation) return await release.Task;
                await Task.Delay(Timeout.Infinite, token);
                return 0;
            });
        var model = new CleanupViewModel(service);
        var items = Enumerable.Range(0, 3).Select(index => Item(JunkKind.BrowserCache) with { Target = @"C:\sample\cache-" + index }).ToArray();
        var group = Group();
        foreach (var item in items) group.AddItem(item);
        model.Groups.Add(group);
        var operation = model.RunCleanAsync(items, "测试清理");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("停止复核", model.CancelCleanButtonText);
        Assert.True(model.CancelCleanCommand.CanExecute(null));
        model.CancelCleanCommand.Execute(null);
        release.TrySetResult(0);
        await operation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, calls);
        var tile = Assert.Single(group.Tiles);
        Assert.Equal(25, tile.TotalBytes);
        Assert.True(tile.Items[0].MeasurementComplete);
        Assert.All(tile.Items.Skip(1), item => Assert.False(item.MeasurementComplete));
        Assert.False(tile.IsSelected);
        Assert.Contains("2 个位置无法复核", model.StatusText);
        Assert.Equal("停止清理", model.CancelCleanButtonText);
        Assert.False(model.IsCleaning);
        Assert.False(model.CancelCleanCommand.CanExecute(null));
    });

    [Theory]
    [InlineData("io", true)]
    [InlineData("security", true)]
    [InlineData("interrupted", true)]
    [InlineData("io", false)]
    [InlineData("security", false)]
    [InlineData("interrupted", false)]
    public Task RemainingVerificationFailureIsIsolatedAndPreservesOtherMeasurements(string failure, bool success)
        => RunOnDispatcherAsync(async () =>
    {
        var items = Enumerable.Range(0, 3).Select(index => Item(JunkKind.AppCache) with
            { Target = @"C:\sample\cache-" + index }).ToArray();
        var calls = new List<Guid>();
        var planId = Guid.NewGuid();
        var service = new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(planId, success, TimeSpan.Zero,
                success ? null : "execution failed", null, Warnings: ["execution warning retained"])),
            remaining: (item, _) =>
            {
                calls.Add(item.ItemId);
                if (item.ItemId != items[1].ItemId) return Task.FromResult(item.ItemId == items[0].ItemId ? 10L : 20L);
                Exception error = failure switch
                {
                    "security" => new System.Security.SecurityException("verification denied"),
                    "interrupted" => new OperationCanceledException("verification interrupted"),
                    _ => new IOException("verification IO failed")
                };
                return Task.FromException<long>(error);
            });
        var model = new CleanupViewModel(service);
        var group = Group();
        foreach (var item in items) group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync(items, "测试清理");
        Assert.Equal(items.Select(item => item.ItemId), calls);
        var tile = Assert.Single(group.Tiles);
        Assert.Equal(10, tile.Items[0].EstimatedSizeBytes);
        Assert.True(tile.Items[0].MeasurementComplete);
        Assert.False(tile.Items[1].MeasurementComplete);
        Assert.Equal(20, tile.Items[2].EstimatedSizeBytes);
        Assert.True(tile.Items[2].MeasurementComplete);
        Assert.False(tile.IsSelected);
        Assert.Contains("1 个位置无法复核", model.StatusText);
        Assert.Contains("execution warning retained", model.ExecutionDetails);
        Assert.Contains("剩余量复核失败", model.ExecutionDetails);
        Assert.Contains(items[1].Target, model.ExecutionDetails);
        Assert.Contains("verification", model.ExecutionDetails);
        if (!success) Assert.Contains("execution failed", model.StatusText);
        Assert.False(model.IsCleaning);
        Assert.True(model.ScanCommand.CanExecute(null));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SynchronousRemainingMeasurementsYieldToInputAndObserveStop(bool cancel) => RunOnDispatcherAsync(async () =>
    {
        var calls = 0;
        var callsAtInput = -1;
        CleanupViewModel model = null!;
        var service = new FailedCleanup(false, false,
            enqueue: _ => Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null)),
            remaining: (_, _) =>
            {
                if (++calls == 1)
                    _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                        {
                            callsAtInput = calls;
                            Assert.Equal("停止复核", model.CancelCleanButtonText);
                            if (cancel) model.CancelCleanCommand.Execute(null);
                        }));
                return Task.FromResult(25L);
            });
        model = new CleanupViewModel(service);
        var items = Enumerable.Range(0, 1000).Select(index => Item(JunkKind.AppCache) with
        { Target = @"C:\sample\cache-" + index }).ToArray();
        var group = Group();
        foreach (var item in items) group.AddItem(item);
        model.Groups.Add(group);
        await model.RunCleanAsync(items, "测试清理");
        Assert.InRange(callsAtInput, 1, 64);
        Assert.Equal(cancel ? callsAtInput : 1000, calls);
        var measured = Assert.Single(group.Tiles).Items;
        Assert.All(measured.Take(calls), item =>
        {
            Assert.True(item.MeasurementComplete);
            Assert.Equal(25L, item.EstimatedSizeBytes);
        });
        Assert.All(measured.Skip(calls), item => Assert.False(item.MeasurementComplete));
        Assert.False(model.IsCleaning);
    });

    private sealed class FailedCleanup(bool throws, bool unreadable,
        Func<CancellationToken, Task<SysMgr.Core.Queue.OperationResult>>? enqueue = null,
        Func<JunkScope, IProgress<SysMgr.Modules.ScanProgress>?, CancellationToken, IAsyncEnumerable<JunkItem>>? scan = null,
        Func<JunkItem, CancellationToken, Task<long>>? remaining = null,
        Func<IReadOnlyList<JunkItem>, IProgress<SysMgr.Core.Queue.OperationProgress>?, CancellationToken, Task<SysMgr.Core.Queue.OperationResult>>? enqueueProgress = null) : ICleanupService
    {
        public string ModuleId => "cleanup";
        public string DisplayName => "Test";
        public SysMgr.Modules.ModuleVersion Version => new(1, 0, "test");
        public Task InitializeAsync(SysMgr.Modules.IModuleContext context, CancellationToken ct) => Task.CompletedTask;
        public Task<SysMgr.Modules.ModuleHealthReport> HealthCheckAsync(CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<JunkItem> ScanJunkAsync(JunkScope scope, IProgress<SysMgr.Modules.ScanProgress>? progress, CancellationToken ct)
            => scan?.Invoke(scope, progress, ct) ?? throw new NotSupportedException();
        public Task<SysMgr.Core.Queue.OperationResult> EnqueueCleanAsync(IReadOnlyList<JunkItem> items, CleanOptions options,
            IProgress<SysMgr.Core.Queue.OperationProgress>? progress, CancellationToken ct)
            => enqueueProgress is not null ? enqueueProgress(items, progress, ct) : enqueue is not null ? enqueue(ct) : throws ? Task.FromException<SysMgr.Core.Queue.OperationResult>(new IOException("执行中断"))
                : Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), false, TimeSpan.Zero, "部分执行后失败", null));
        public Task<long> GetRemainingSizeAsync(JunkItem item, CancellationToken ct)
            => remaining is not null ? remaining(item, ct)
                : unreadable ? Task.FromException<long>(new IOException("无法读取")) : Task.FromResult(25L);
    }

    [Fact]
    public Task CSlimCoverageDetailsKeepAllSamplesSurviveFailedRescanAndClearOnSuccess() => RunOnDispatcherAsync(async () =>
    {
        var calls = 0;
        var samples = Enumerable.Range(0, 10).Select(index => @"C:\sample\unreadable-" + index + "：未扫描链接目标").ToArray();
        async IAsyncEnumerable<SysMgr.Modules.CSlim.LargeFileItem> Scan(int attempt, IProgress<SysMgr.Modules.ScanProgress>? progress)
        {
            await Task.CompletedTask;
            if (attempt == 2) throw new IOException("rescan failed");
            if (attempt == 1)
            {
                yield return new(@"C:\sample\readable.zip", 123, DateTimeOffset.UtcNow, SysMgr.Modules.CSlim.LargeFileKind.Installer);
                progress?.Report(new(SysMgr.Modules.ScanPhase.Done, 1, null, null, null,
                    UnreadableCount: 15, UnreadableSamples: samples));
            }
        }
        var model = new CSlimViewModel(null!, (_, progress, _) => Scan(++calls, progress));
        await model.ScanLargeAsync();
        Assert.True(model.HasScanCoverageDetails);
        Assert.Contains("15 处未完成检查", model.ScanCoverageDetails);
        Assert.Contains("并非全部遗漏位置", model.ScanCoverageDetails);
        Assert.All(samples, sample => Assert.Contains(sample, model.ScanCoverageDetails));
        var coverage = model.ScanCoverageDetails;
        var row = Assert.Single(model.LargeFiles);
        row.IsSelected = true;
        await model.ScanLargeAsync();
        Assert.Same(row, Assert.Single(model.LargeFiles));
        Assert.True(row.IsSelected);
        Assert.Equal(coverage, model.ScanCoverageDetails);
        Assert.Contains("rescan failed", model.StatusText);
        await model.ScanLargeAsync();
        Assert.Empty(model.LargeFiles);
        Assert.False(model.HasScanCoverageDetails);
        Assert.Empty(model.ScanCoverageDetails);
        Assert.Equal("大文件共 0 项", model.StatusText);
    });

    [Fact]
    public void CSlimEmptyPartialScanKeepsCoverageWarning()
    {
        var final = new SysMgr.Modules.ScanProgress(SysMgr.Modules.ScanPhase.Done, 0, null, null, null,
            UnreadableCount: 2, UnreadableSamples: [@"C:\unreadable：权限不足"]);
        var status = CSlimViewModel.DescribeLargeScan(0, final);
        Assert.Contains("不完整", status);
        Assert.Contains("2 处未完成检查", status);
        Assert.Contains(@"C:\unreadable", status);
    }

    [Fact]
    public void EmptyPartialScanIsNotDescribedAsCompleteEmptyResult()
    {
        var report = new SysMgr.Modules.Migration.LargeFileScanReport([], 1, [@"C:\unreadable：权限不足"]);
        var status = MigrationViewModel.DescribeScanResult(0, "0 B", report);
        Assert.Contains("不完整", status);
        Assert.Contains("无法读取", status);
        Assert.Contains(@"C:\unreadable", status);
        Assert.DoesNotContain("没有发现", status);
    }

    [Fact]
    public async Task GroupSelectionUpdatesPageAggregateOnceForManyFiles()
    {
        var entries = Enumerable.Range(0, 1000).Select(index => new SysMgr.Modules.Migration.LargeFileEntry(
            @"C:\Sample\" + index + ".zip", index + ".zip", 100, SysMgr.Modules.Migration.LargeFileCategory.Archive)).ToList();
        var model = new MigrationViewModel(null!, (_, _) => Task.FromResult(entries));
        await model.ScanAsync();
        var notifications = 0;
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.SelectedCount)) notifications++; };
        var group = Assert.Single(model.Groups);
        group.IsAllSelected = true;
        Assert.Equal(1, notifications);
        Assert.Equal(1000, model.SelectedCount);
        Assert.Equal(100000, model.SelectedBytes);
        group.Items[0].IsSelected = false;
        Assert.Equal(2, notifications);
        Assert.Equal(999, model.SelectedCount);
        Assert.False(group.IsAllSelected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(123)]
    public void PartialSoftwareSizeIsMarkedInRowAndAggregates(long size)
    {
        var model = new SoftwareMoveViewModel(null!);
        model.ApplyEntries([new SoftwareMoveEntry("Partial app", null, null, @"C:\partial", size, null, MeasurementComplete: false)]);
        var item = Assert.Single(model.Items);
        Assert.False(item.MeasurementComplete);
        Assert.Contains(size == 0 ? "未完整统计" : "至少", item.SizeText);
        Assert.Contains("至少", model.HeaderText);
        item.IsSelected = true;
        Assert.Contains("至少", model.SelectedText);
    }

    private static async IAsyncEnumerable<SysMgr.Modules.Uninstall.UninstallItem> WaitingInventory(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        yield break;
    }

    [Fact]
    public async Task SoftwareRescanCancellationPreservesPreviousResultsAndSelection()
    {
        var model = new SoftwareMoveViewModel(null!, null, null, (_, token) => WaitingInventory(token));
        var entry = new SoftwareMoveEntry("Previous app", null, null, @"C:\sample-previous", 100, null);
        model.ApplyEntries([entry]);
        var previous = Assert.Single(model.Items);
        previous.IsSelected = true;
        var scan = model.ScanAsync();
        Assert.True(model.CancelScanCommand.CanExecute(null));
        model.CancelScanCommand.Execute(null);
        await scan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(previous, Assert.Single(model.Items));
        Assert.True(previous.IsSelected);
        Assert.True(model.HasScanned);
        Assert.False(model.IsBusy);
        Assert.False(model.CancelScanCommand.CanExecute(null));
        Assert.True(model.ScanCommand.CanExecute(null));
        Assert.Contains("保留上次", model.StatusText);
    }

    [Fact]
    public Task CancelingSoftwareBatchPreservesCompletedRecordAndUnfinishedItems() => RunOnDispatcherAsync(async () =>
    {
        SoftwareMoveViewModel model = null!;
        var submitted = 0;
        model = new SoftwareMoveViewModel(null!, (_, _, token) =>
        {
            if (++submitted == 1) return Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
            model.CancelMoveCommand.Execute(null);
            return Task.FromCanceled<SysMgr.Core.Queue.OperationResult>(token);
        }, (_, _) => Task.FromResult(false));
        model.DestinationPath = @"D:\software-move-test";
        var items = Enumerable.Range(1, 3).Select(index => new SoftwareMoveItemViewModel(
            new SoftwareMoveEntry("Sample " + index, null, null, @"C:\sample-" + index, 100, null))).ToArray();
        foreach (var item in items) model.Items.Add(item);
        await model.MoveAsync(items);
        Assert.Equal(2, submitted);
        Assert.Single(model.Records);
        Assert.Equal(2, model.Items.Count);
        Assert.DoesNotContain(items[0], model.Items);
        Assert.Contains(items[1], model.Items);
        Assert.Contains(items[2], model.Items);
        Assert.False(model.IsMoving);
        Assert.False(model.CancelMoveCommand.CanExecute(null));
        Assert.Contains("已取消", model.StatusText);
    });

    [Fact]
    public void SharedHistoryDatabaseIsNotSelectableOrIncludedInReclaimableBytes()
    {
        var group = Group();
        group.AddItem(Item(JunkKind.BrowserHistory) with { Browser = JunkBrowser.Firefox, CanClean = false });
        var tile = Assert.Single(group.Tiles);
        tile.IsSelected = true;
        Assert.False(tile.IsSelected);
        Assert.False(tile.CanSelect);
        Assert.False(tile.DefaultSelected);
        Assert.Equal(0, tile.TotalBytes);
        Assert.Equal("浏览器内清理", tile.SizeText);
        Assert.Contains("书签", tile.MetaText);
    }

    [Fact]
    public async Task CancelingRescanPreservesPreviousResultsAndReenablesCommands()
    {
        var calls = 0;
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\Sample\sample.zip", "sample.zip", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Archive);
        var model = new MigrationViewModel(null!, async (_, token) =>
        {
            if (++calls == 1) return [entry];
            await Task.Delay(Timeout.Infinite, token);
            return [];
        });
        await model.ScanAsync();
        Assert.True(model.HasScanned);
        var rescan = model.ScanAsync();
        Assert.True(model.IsScanning);
        Assert.True(model.CancelCommand.CanExecute(null));
        model.CancelCommand.Execute(null);
        await rescan.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(model.IsBusy);
        Assert.False(model.CancelCommand.CanExecute(null));
        Assert.True(model.ScanCommand.CanExecute(null));
        Assert.Equal(entry.Path, Assert.Single(Assert.Single(model.Groups).Items).Path);
        Assert.Contains("保留上一次", model.StatusText);
    }

    [Fact]
    public void LargeFileResultsRequireExplicitSelection()
    {
        var entry = new SysMgr.Modules.Migration.LargeFileEntry(@"C:\Sample\database.sqlite", "database.sqlite", 100,
            SysMgr.Modules.Migration.LargeFileCategory.Other);
        var group = new LargeFileGroupViewModel("其他大文件", [entry]);
        Assert.False(Assert.Single(group.Items).IsSelected);
        Assert.False(group.IsAllSelected);
        group.IsAllSelected = true;
        Assert.True(Assert.Single(group.Items).IsSelected);
    }

    [Fact]
    public void RetainedContentIsExplicitlyShownAsRemaining()
    {
        var group = Group();
        var item = Item(JunkKind.Temp);
        group.AddItem(item);
        var tile = Assert.Single(group.Tiles);
        tile.ApplyRemaining(new Dictionary<Guid, long> { [item.ItemId] = 40 }, new HashSet<Guid>());
        Assert.Equal(40, tile.TotalBytes);
        Assert.StartsWith("剩余", tile.SizeText);
        Assert.Contains("仍有剩余", tile.MetaText);
        Assert.DoesNotContain("已清理", tile.MetaText);
    }

    [Fact]
    public void UnrelatedRecheckDoesNotMarkUntouchedTileAsCleaned()
    {
        var group = Group();
        group.AddItem(Item(JunkKind.RecycleBin, 0));
        var tile = Assert.Single(group.Tiles);
        var previous = tile.MetaText;
        tile.ApplyRemaining(new Dictionary<Guid, long> { [Guid.NewGuid()] = 0 }, new HashSet<Guid>());
        Assert.Equal(previous, tile.MetaText);
        Assert.DoesNotContain("已清理", tile.MetaText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedDefaultSelectionNeverSelectsWholeCategoryAutomatically(bool manualItemFirst)
    {
        var group = Group();
        var automatic = Item(JunkKind.AppCache);
        var manual = Item(JunkKind.AppCache) with { DefaultSelected = false, Verdict = new(SafetyLevel.Medium, "Review contents", []) };
        group.AddItem(manualItemFirst ? manual : automatic);
        group.AddItem(manualItemFirst ? automatic : manual);
        var tile = Assert.Single(group.Tiles);
        Assert.False(tile.IsSelected);
        Assert.False(tile.DefaultSelected);
        tile.IsSelected = true;
        Assert.True(tile.IsSelected);
    }

    private static CleanupGroupViewModel Group() => new("test", "Test", SymbolRegular.Broom24, Colors.Blue, () => { });
    private static JunkItem Item(JunkKind kind, long size = 100, bool complete = true) => new(
        Guid.NewGuid(), kind, null, @"C:\Sample\cache", new(SafetyLevel.High, "Test", []), size, complete, "Sample", complete);

    [Fact]
    public void IncompleteLocationDeselectsPreviouslySelectedAggregate()
    {
        var group = Group();
        group.AddItem(Item(JunkKind.Temp));
        var tile = Assert.Single(group.Tiles);
        Assert.True(tile.IsSelected);
        group.AddItem(Item(JunkKind.Temp, 0, false));
        Assert.False(tile.IsSelected);
        Assert.False(tile.DefaultSelected);
        Assert.Contains("计量不完整", tile.MetaText);
        Assert.Contains("至少", tile.SizeText);
        Assert.Contains("计量不完整", tile.TooltipText);
    }

    [Fact]
    public void ManuallySelectedIncompleteLocationUsesLowerBoundInAllSummaries()
    {
        var model = new CleanupViewModel(new FailedCleanup(false, false));
        var group = Group();
        group.AddItem(Item(JunkKind.Temp, 100, false));
        model.Groups.Add(group);
        var tile = Assert.Single(group.Tiles);
        Assert.StartsWith("共 至少 ", group.SummaryText);
        Assert.DoesNotContain("已选 至少", group.SummaryText);
        tile.IsSelected = true;
        Assert.StartsWith("至少 ", model.SelectedText);
        Assert.Contains("已选 至少 ", group.SummaryText);
        Assert.StartsWith("至少 ", tile.SizeText);
        Assert.DoesNotContain("重叠", model.SelectedText);
        tile.ApplyRemaining(new Dictionary<Guid, long> { [tile.Items[0].ItemId] = 25 }, new HashSet<Guid>());
        Assert.DoesNotContain("至少", group.SummaryText);
        Assert.DoesNotContain("至少", model.SelectedText);
    }

    [Fact]
    public Task OneClickCleanupExcludesIncompleteTileEvenWithStaleDefaultFlag() => RunOnDispatcherAsync(async () =>
    {
        var submitted = new TaskCompletionSource<IReadOnlyList<JunkItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new CleanupViewModel(new FailedCleanup(false, false, remaining: (_, _) => Task.FromResult(0L),
            enqueueProgress: (items, _, _) =>
            {
                submitted.TrySetResult(items);
                return Task.FromResult(new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), true, TimeSpan.Zero, null, null));
            }));
        var group = Group();
        var safe = Item(JunkKind.Temp);
        group.AddItem(safe);
        group.AddItem(Item(JunkKind.AppCache) with { MeasurementComplete = false, DefaultSelected = true,
            Target = @"C:\Sample\incomplete" });
        model.Groups.Add(group);
        var incomplete = group.Tiles.Single(tile => tile.Kind == JunkKind.AppCache);
        Assert.False(incomplete.IsSelected);
        Assert.False(incomplete.DefaultSelected);
        Assert.Equal(1, model.DefaultSelectedCount);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.OneClickCleanCommand.CanExecuteChanged += (_, _) =>
        {
            if (!model.OneClickCleanCommand.IsRunning && submitted.Task.IsCompleted) finished.TrySetResult();
        };
        model.OneClickCleanCommand.Execute(null);
        Assert.Same(safe, Assert.Single(await submitted.Task.WaitAsync(TimeSpan.FromSeconds(2))));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("至少", incomplete.SizeText);
        Assert.Equal(100, incomplete.TotalBytes);
        Assert.False(model.OneClickCleanCommand.CanExecute(null));
    });

    [Fact]
    public void FailedRecheckDoesNotClaimCleanedOrRetainOldSize()
    {
        var group = Group();
        var item = Item(JunkKind.Temp);
        group.AddItem(item);
        var tile = Assert.Single(group.Tiles);
        tile.ApplyRemaining(new Dictionary<Guid, long>(), new HashSet<Guid> { item.ItemId });
        Assert.Equal(0, tile.TotalBytes);
        Assert.Equal("待复核", tile.SizeText);
        Assert.Contains("计量不完整", tile.MetaText);
        Assert.False(tile.IsSelected);
        Assert.False(tile.DefaultSelected);
        Assert.False(Assert.Single(tile.Items).MeasurementComplete);
    }

    [Fact]
    public void SuccessfulRecheckClearsIncompleteStateAndAllowsKnownEmptyResult()
    {
        var group = Group();
        var item = Item(JunkKind.Temp, 0, false);
        group.AddItem(item);
        var tile = Assert.Single(group.Tiles);
        tile.ApplyRemaining(new Dictionary<Guid, long> { [item.ItemId] = 0 }, new HashSet<Guid>());
        Assert.True(Assert.Single(tile.Items).MeasurementComplete);
        Assert.Equal("已清理", tile.MetaText);
        Assert.DoesNotContain("待复核", tile.SizeText);
        Assert.False(tile.IsSelected);
    }
}
