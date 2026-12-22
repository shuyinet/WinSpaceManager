using SysMgr.Core.Operations;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Modules.Tests.Fakes;
using SysMgr.Modules;
using SysMgr.Modules.CSlim;
using SysMgr.Modules.CSlim.Errors;
using Xunit;

namespace SysMgr.Modules.Tests;

public class CSlimServiceTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeFileScanDetectsDirectoryReplacedAfterStartOrYield(bool afterYield)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("scan");
        var held = Path.Combine(ws.Root, "original-scan");
        var external = ws.CreateDirectory("external");
        foreach (var name in new[] { "a.zip", "b.zip" })
        {
            ws.CreateFile("scan/" + name, "data");
            ws.CreateFile("external/" + name, new string('e', 10000));
        }
        var replaced = false;
        void Replace()
        {
            Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(root)));
            Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(held)));
            Directory.Move(root, held);
            new SysMgr.Infra.LinkManager().CreateJunction(root, external);
            replaced = true;
        }
        var reports = new List<ScanProgress>();
        var progress = new ScanFeedback(value =>
        {
            reports.Add(value);
            if (!afterYield && !replaced && value.Phase == ScanPhase.Enumerating) Replace();
        });
        try
        {
            var results = new List<LargeFileItem>();
            var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
            await foreach (var item in service.FindLargeFilesAsync(root, 1, progress, CancellationToken.None))
            {
                results.Add(item);
                if (afterYield && !replaced) Replace();
            }
            Assert.True(replaced);
            Assert.Equal(afterYield ? 1 : 0, results.Count);
            Assert.All(results, item => Assert.Equal(4, item.SizeBytes));
            Assert.Equal(ScanPhase.Done, reports[^1].Phase);
            Assert.True(reports[^1].UnreadableCount > 0);
            Assert.Contains(reports[^1].UnreadableSamples!, sample => sample.Contains(root));
            Assert.Equal("data", File.ReadAllText(Path.Combine(held, "b.zip")));
            Assert.Equal(10000, File.ReadAllText(Path.Combine(external, "b.zip")).Length);
        }
        finally { if (replaced) Directory.Delete(root, recursive: false); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DriveAnalysisDoesNotCountKnownApplicationsAgainInDirectoryCategories(bool fullScan)
    {
        using var ws = new TempWorkspace();
        var windows = ws.CreateDirectory("Windows");
        var profile = ws.CreateDirectory("profile");
        var temp = ws.CreateDirectory("profile/Temp");
        ws.CreateFile("Windows/core", "sys");
        ws.CreateFile("Windows/Temp/cache", "wt");
        ws.CreateFile("profile/Temp/cache", "temp");
        ws.CreateFile("profile/Documents/note", "notes");
        ws.CreateFile("profile/Tools/App-data/neighbor", "sibling");
        var registry = new FakeRegistry();
        var apps = new[] { "profile/Tools/App", "Windows/Tools/App", "profile/Temp/App", "profile/AppData/Local/App" };
        for (var i = 0; i < apps.Length; i++)
        {
            var file = ws.CreateFile(apps[i] + "/data", new string('a', 20));
            AddEstimate(registry, RegistryRoots.UninstallHklm, "Product-" + i, Path.GetDirectoryName(file), "1");
        }
        var capacityReads = 0;
        var result = new CSlimService(registry, new FakeKnownFolder()).AnalyzeDrive(windows, profile, temp, fullScan, null, CancellationToken.None,
            _ => { capacityReads++; return (1000000L, capacityReads == 1 ? 700000L : 600000L); }, (_, _) => 0);
        long Size(CDriveCategory category) => result.Categories.Single(item => item.Category == category).SizeBytes;
        Assert.Equal(4096, Size(CDriveCategory.InstalledApps));
        Assert.Equal(3, Size(CDriveCategory.SystemReserved));
        Assert.Equal(6, Size(CDriveCategory.TempFiles));
        Assert.Equal(12, Size(CDriveCategory.UserFiles));
        Assert.Equal(2, capacityReads);
        Assert.Equal(600000, result.FreeBytes);
        Assert.Equal(result.TotalBytes, result.Categories.Sum(item => item.SizeBytes) + result.FreeBytes);
        Assert.All(result.Categories, item => Assert.DoesNotContain("部分计量", item.Description));
        Assert.Equal("sibling", File.ReadAllText(Path.Combine(profile, "Tools", "App-data", "neighbor")));
    }

    [Theory]
    [InlineData("invalid-size")]
    [InlineData("broad-location")]
    public void UnconfirmedApplicationDoesNotExcludeOrdinaryUserFiles(string mode)
    {
        using var ws = new TempWorkspace();
        var windows = ws.CreateDirectory("Windows");
        var profile = ws.CreateDirectory("profile");
        var temp = ws.CreateDirectory("temp");
        var file = ws.CreateFile("profile/Tools/App/data", "user data");
        ws.CreateFile("profile/document", "document");
        var registry = new FakeRegistry();
        AddEstimate(registry, RegistryRoots.UninstallHklm, "Uncertain", mode == "broad-location" ? profile : Path.GetDirectoryName(file),
            mode == "invalid-size" ? "invalid" : "1");
        var result = new CSlimService(registry, new FakeKnownFolder()).AnalyzeDrive(windows, profile, temp, true, null, CancellationToken.None,
            _ => (100000L, 50000L), (_, _) => 0);
        Assert.Equal(0, result.Categories.Single(item => item.Category == CDriveCategory.InstalledApps).SizeBytes);
        Assert.Equal(17, result.Categories.Single(item => item.Category == CDriveCategory.UserFiles).SizeBytes);
        Assert.Contains(result.Categories, item => item.Description.Contains("部分计量"));
        Assert.Equal("user data", File.ReadAllText(file));
    }

    [Fact]
    public void InstalledEstimatesUseActualVolumeAndDeduplicateProductRegistrations()
    {
        var registry = new FakeRegistry();
        AddEstimate(registry, RegistryRoots.UninstallHklm, "SameProduct", @"C:\App\.", "10");
        AddEstimate(registry, RegistryRoots.UninstallHkcu, "sameproduct", @"c:\APP", "20");
        AddEstimate(registry, RegistryRoots.UninstallHklmWow, "DifferentProduct", @"C:\App", "30");
        AddEstimate(registry, RegistryRoots.UninstallHklm, "OtherDrive", @"D:\Other", "90");
        AddEstimate(registry, RegistryRoots.UninstallHklm, "MountedOtherVolume", @"C:\Mounted\App", "80");
        AddEstimate(registry, RegistryRoots.UninstallHklm, "AliasOfSystemVolume", @"D:\Alias", "15");
        var component = AddEstimate(registry, RegistryRoots.UninstallHklm, "Component", @"C:\Component", "100");
        registry.SetValue(component, "SystemComponent", "1");
        var update = AddEstimate(registry, RegistryRoots.UninstallHklm, "Update", @"C:\Update", "100");
        registry.SetValue(update, "ParentKeyName", "SameProduct");
        var service = new CSlimService(registry, new FakeKnownFolder());
        var result = service.EstimateInstalledAppBytes(@"C:\", 1024 * 1024, CancellationToken.None,
            path => path.StartsWith(@"D:\Other", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"C:\Mounted", StringComparison.OrdinalIgnoreCase)
                ? "other-volume" : "system-volume", _ => true);
        Assert.Equal(65 * 1024, result.Bytes);
        Assert.True(result.Complete);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-1")]
    [InlineData("not-a-number")]
    [InlineData("9223372036854775807")]
    [InlineData("1025")]
    public void InvalidInstalledEstimateDoesNotOverflowOrDiscardOtherProducts(string? size)
    {
        var registry = new FakeRegistry();
        AddEstimate(registry, RegistryRoots.UninstallHklm, "Good", @"C:\Good", "10");
        AddEstimate(registry, RegistryRoots.UninstallHklm, "Invalid", @"C:\Invalid", size);
        var result = new CSlimService(registry, new FakeKnownFolder()).EstimateInstalledAppBytes(@"C:\", 1024 * 1024,
            CancellationToken.None, _ => "system-volume", _ => true);
        Assert.Equal(10 * 1024, result.Bytes);
        Assert.False(result.Complete);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("relative")]
    [InlineData("drive-relative")]
    [InlineData("unknown-volume")]
    [InlineData("missing-directory")]
    public void UnconfirmedInstalledLocationIsNotCountedAndMarksPartial(string mode)
    {
        var registry = new FakeRegistry();
        AddEstimate(registry, RegistryRoots.UninstallHklm, "Good", @"C:\Good", "1");
        var location = mode switch { "missing" => null, "relative" => "relative", "drive-relative" => "C:App", _ => @"C:\Uncertain" };
        AddEstimate(registry, RegistryRoots.UninstallHklm, "Uncertain", location, "9");
        var result = new CSlimService(registry, new FakeKnownFolder()).EstimateInstalledAppBytes(@"C:\", 1024 * 1024, CancellationToken.None,
            path => mode == "unknown-volume" && path == @"C:\Uncertain" ? null : "system-volume",
            path => mode != "missing-directory" || path != @"C:\Uncertain");
        Assert.Equal(1024, result.Bytes);
        Assert.False(result.Complete);
        var analysis = CSlimService.BuildAnalysis(@"C:\", new Dictionary<CDriveCategory, long> { [CDriveCategory.InstalledApps] = result.Bytes },
            !result.Complete, _ => (10240L, 1024L));
        Assert.Contains("部分计量", analysis.Categories.Single(item => item.Category == CDriveCategory.InstalledApps).Description);
    }

    [Fact]
    public void AggregateInstalledEstimatesCannotExceedVolumeCapacity()
    {
        var registry = new FakeRegistry();
        AddEstimate(registry, RegistryRoots.UninstallHklm, "First", @"C:\First", "700");
        AddEstimate(registry, RegistryRoots.UninstallHklm, "Second", @"C:\Second", "700");
        var result = new CSlimService(registry, new FakeKnownFolder()).EstimateInstalledAppBytes(@"C:\", 1024 * 1024,
            CancellationToken.None, _ => "system-volume", _ => true);
        Assert.Equal(700 * 1024, result.Bytes);
        Assert.False(result.Complete);
    }

    private static string AddEstimate(FakeRegistry registry, string hive, string product, string? location, string? size)
    {
        var key = Path.Combine(hive, product);
        registry.SetValue(key, "DisplayName", product);
        if (location is not null) registry.SetValue(key, "InstallLocation", location);
        if (size is not null) registry.SetValue(key, "EstimatedSize", size);
        return key;
    }

    [Fact]
    public void AnalysisUsesOneCapacitySampleWhenFreeSpaceChangesBetweenQueries()
    {
        var calls = 0;
        var measured = new Dictionary<CDriveCategory, long>
        { [CDriveCategory.SystemReserved] = 2000, [CDriveCategory.UserFiles] = 1000 };
        var analysis = CSlimService.BuildAnalysis(@"C:\", measured, false, _ =>
        {
            calls++;
            return calls == 1 ? (10000L, 4000L) : (10000L, 7000L);
        });
        Assert.Equal(1, calls);
        Assert.Equal(4000, analysis.FreeBytes);
        Assert.Equal(3000, analysis.Categories.Single(item => item.Category == CDriveCategory.Other).SizeBytes);
        Assert.Equal(analysis.TotalBytes, analysis.Categories.Sum(item => item.SizeBytes) + analysis.FreeBytes);
        Assert.Equal(2000, measured[CDriveCategory.SystemReserved]);
        Assert.False(measured.ContainsKey(CDriveCategory.Other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeFileScanReportsStartAndDoesNotReportCompletionAfterCancellation(bool cancel)
    {
        using var ws = new TempWorkspace();
        ws.CreateFile("small.txt", "small");
        using var cancellation = new CancellationTokenSource();
        var reports = new List<ScanProgress>();
        var progress = new ScanFeedback(value =>
        {
            reports.Add(value);
            if (cancel && value.Phase == ScanPhase.Enumerating) cancellation.Cancel();
        });
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        async Task Consume()
        {
            await foreach (var item in service.FindLargeFilesAsync(ws.Root, 1024, progress, cancellation.Token))
                Assert.Fail("No file exceeds the minimum size");
        }
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Consume);
        else await Consume();
        Assert.Equal(ScanPhase.Enumerating, reports[0].Phase);
        Assert.Equal(0, reports[0].ScannedCount);
        Assert.Equal(0, reports[0].ExaminedCount);
        if (cancel) Assert.DoesNotContain(reports, report => report.Phase == ScanPhase.Done);
        else
        {
            Assert.Equal(ScanPhase.Done, reports[^1].Phase);
            Assert.Equal(0, reports[^1].ScannedCount);
            Assert.Equal(1, reports[^1].ExaminedCount);
        }
    }

    private sealed class ScanFeedback(Action<ScanProgress> callback) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => callback(value);
    }

    [Theory]
    [InlineData(@"C:\target")]
    [InlineData(@"relative-target")]
    public async Task LargeFileMigrationRejectsSameVolumeAndRelativeDestination(string destination)
    {
        var context = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(context, CancellationToken.None);
        var item = new LargeFileItem(@"C:\source\sample.zip", 1, DateTimeOffset.UtcNow, LargeFileKind.Installer);
        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueLargeFileMigrationAsync([item], destination, null, CancellationToken.None));
        Assert.Null(context.Recorder.LastRequest);
        Assert.Empty(context.Queue.Plans);
    }

    private static readonly Guid DocumentsFolderId =
        new("FDD39AD0-238F-46AF-ADB4-6C85480369C7");

    private readonly string _localAppData =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private string? _bigFile;

    public void Dispose()
    {
        try
        {
            if (_bigFile is not null && File.Exists(_bigFile))
            {
                File.Delete(_bigFile);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnalyzeHonorsCanceledTokenBeforeDiskTraversal(bool fullScan)
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AnalyzeCDriveAsync(fullScan, null, cts.Token));
    }
    [Theory]
    [InlineData(WindowsResidualKind.WinSxSBackup)]
    [InlineData(WindowsResidualKind.UpdateDownload)]
    public async Task ResidualRejectsUnsupportedOrForgedTarget(WindowsResidualKind kind)
    {
        var ctx = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(ctx, CancellationToken.None);
        var item = new WindowsResidualItem(kind, @"C:\Users", 0, "");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.EnqueueWindowsResidualCleanAsync(new[] { item }, null, CancellationToken.None));
        Assert.Empty(ctx.Queue.Plans);
    }
    [Theory]
    [InlineData(ServiceState.Running)]
    [InlineData(ServiceState.Other)]
    public async Task ActiveUpdateServicePreventsResidualDeletion(ServiceState state)
    {
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo("wuauserv", "Windows Update", null, state));
        var ctx = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder(), services);
        await service.InitializeAsync(ctx, CancellationToken.None);
        var item = new WindowsResidualItem(WindowsResidualKind.UpdateDownload,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download"), 1, "");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueWindowsResidualCleanAsync(new[] { item }, null, CancellationToken.None));
        Assert.Empty(ctx.Queue.Plans);
        Assert.Empty(services.Stopped);
    }
    [Fact]
    public async Task LargeFileScanHonorsSavedExcludedSubtree()
    {
        using var ws = new TempWorkspace();
        ws.CreateFile("visible.mp4", "video");
        var excluded = ws.CreateDirectory("protected");
        ws.CreateFile("protected/hidden.mp4", "video");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        await config.UpdateAsync("app", new { ExcludePaths = excluded }, CancellationToken.None);
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(new FakeModuleContext { Config = config }, CancellationToken.None);
        var items = new List<LargeFileItem>();
        await foreach (var item in service.FindLargeFilesAsync(ws.Root, 1, null, CancellationToken.None)) items.Add(item);
        Assert.DoesNotContain(items, item => item.Path.Contains("hidden.mp4"));
        Assert.Contains(items, item => item.Path.EndsWith("visible.mp4"));
    }
    [Fact]
    public async Task AnalyzeCDrive_ReturnsFiveCategories_AllNonnegative()
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());

        var analysis = await service.AnalyzeCDriveAsync(null, CancellationToken.None);

        Assert.Equal(5, analysis.Categories.Count);
        Assert.All(analysis.Categories, c => Assert.True(c.SizeBytes >= 0));
        Assert.True(analysis.TotalBytes > 0);
        Assert.True(analysis.FreeBytes >= 0);
        Assert.False(string.IsNullOrEmpty(analysis.DriveRoot));

        // Other 兜底后，分类之和 + 剩余空间不应超过总量（允许口径误差为 0 或正）
        Assert.True(
            analysis.Categories.Sum(c => c.SizeBytes) + analysis.FreeBytes <= analysis.TotalBytes + 1024,
            $"Total={analysis.TotalBytes}, Free={analysis.FreeBytes}, Categories={string.Join(", ", analysis.Categories.Select(item => item.Category + "=" + item.SizeBytes))}");
    }

    [Fact]
    public async Task FindLargeFiles_FindsCreatedMp4_ClassifiedVideo()
    {
        using var ws = new TempWorkspace();
        var name = "zqxsut_big_" + Guid.NewGuid().ToString("N") + ".mp4";
        _bigFile = Path.Combine(ws.Root, name);
        var size = 1024 * 1024;
        await File.WriteAllBytesAsync(_bigFile, new byte[size]);

        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        LargeFileItem? found = null;
        await foreach (var item in service.FindLargeFilesAsync(ws.Root, size, null, cts.Token))
        {
            if (item.Path.Equals(_bigFile, StringComparison.OrdinalIgnoreCase))
            {
                found = item;
                break;
            }
        }

        Assert.NotNull(found);
        Assert.Equal(LargeFileKind.Video, found.Kind);
        Assert.Equal(size, found.SizeBytes);
    }

    [Fact]
    public async Task EnqueueLargeFileMigration_EmptyItems_Throws()
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<CslimItemsEmptyException>(
            () => service.EnqueueLargeFileMigrationAsync(
                Array.Empty<LargeFileItem>(), "C:\\", null, CancellationToken.None));
    }

    [Fact]
    public async Task EnqueueLargeFileMigration_InvalidTarget_Throws()
    {
        using var ws = new TempWorkspace();
        var item = new LargeFileItem("C:\\x.mp4", 10, DateTimeOffset.Now, LargeFileKind.Video);
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidMigrationTargetException>(
            () => service.EnqueueLargeFileMigrationAsync(
                new[] { item }, "Z:\\", null, CancellationToken.None));
    }

    [Fact]
    public async Task EnqueueLargeFileMigration_RoutesViaCoordinatorWithFileRequest()
    {
        using var ws = new TempWorkspace();
        var destination = ws.CreateDirectory("d-drive");
        var ctx = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var item = new LargeFileItem(
            Path.GetPathRoot(destination)!.Equals(@"C:\", StringComparison.OrdinalIgnoreCase) ? @"D:\movie.mp4" : @"C:\movie.mp4",
            1024,
            DateTimeOffset.Now,
            LargeFileKind.Video);

        await service.EnqueueLargeFileMigrationAsync(
            new[] { item }, destination, null, CancellationToken.None);

        var request = ctx.Recorder.LastRequest;
        Assert.NotNull(request);
        Assert.Equal(MigrationKind.File, request.Kind);
        Assert.Equal(item.Path, Assert.Single(request.Sources));
        Assert.Equal(destination, request.Destination);
        Assert.False(request.CreateJunction);
        Assert.True(request.DeleteSourceAfterVerify);
    }

    [Fact]
    public void DetectWindowsResiduals_NoDuplicateKindsAndWarningsPresent()
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());

        var items = service.DetectWindowsResiduals();

        Assert.Equal(items.Count, items.Select(i => i.Kind).Distinct().Count());
        Assert.All(items, i => Assert.False(string.IsNullOrEmpty(i.Warning)));
    }

    [Fact]
    public async Task EnqueueWindowsResidual_Empty_Throws()
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<CslimItemsEmptyException>(
            () => service.EnqueueWindowsResidualCleanAsync(
                Array.Empty<WindowsResidualItem>(), null, CancellationToken.None));
    }

    [Fact]
    public async Task EnqueueWindowsResidual_ConfirmedPlanHasDeleteActions()
    {
        var ctx = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var item = new WindowsResidualItem(
            WindowsResidualKind.UpdateDownload,
            @"C:\Windows\SoftwareDistribution\Download",
            4096,
            "已下载的更新安装缓存，可安全删除");

        await service.EnqueueWindowsResidualCleanAsync(
            new[] { item }, null, CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.Equal("FR-CSLIM-05", plan.FrId);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(ActionKind.DeleteFile, action.Kind);
        Assert.Equal(item.Target, action.Target);
        Assert.True(plan.UserConfirmed);
    }

    [Fact]
    public async Task GetSaveLocationSuggestions_SevenItems_UnsupportedMarked()
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());

        var suggestions = await service.GetSaveLocationSuggestionsAsync(CancellationToken.None);

        Assert.Equal(7, suggestions.Count);
        foreach (var category in new[]
                 {
                     SaveLocationCategory.NewApps,
                     SaveLocationCategory.NewMovies,
                     SaveLocationCategory.OfflineMaps
                 })
        {
            var suggestion = suggestions.Single(s => s.Category == category);
            Assert.False(suggestion.CanApply);
        }
    }

    [Fact]
    public async Task ApplySaveLocation_EmptyCategories_Throws()
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<CslimItemsEmptyException>(
            () => service.ApplySaveLocationSuggestionsAsync(
                Array.Empty<SaveLocationCategory>(), "D:\\", null, CancellationToken.None));
    }

    [Fact]
    public async Task ApplySaveLocation_RedirectActionCarriesCurrentAndNewPath()
    {
        using var ws = new TempWorkspace();
        var targetDrive = ws.CreateDirectory("d-drive");
        var knownFolders = new FakeKnownFolder();
        var currentPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
        knownFolders.Paths[DocumentsFolderId] = currentPath;

        var ctx = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), knownFolders);
        await service.InitializeAsync(ctx, CancellationToken.None);

        await service.ApplySaveLocationSuggestionsAsync(
            new[] { SaveLocationCategory.NewDocuments, SaveLocationCategory.NewDocuments },
            targetDrive,
            null,
            CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.Equal("FR-CSLIM-08", plan.FrId);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(ActionKind.RedirectKnownFolder, action.Kind);
        Assert.Equal(DocumentsFolderId.ToString(), action.Key);
        Assert.Equal(currentPath, action.OriginalValue);
        Assert.Equal(Path.Combine(targetDrive, "Documents"), action.NewValue);
    }

    [Fact]
    public async Task ApplySaveLocation_RejectsCollidingCategoryDirectoriesBeforeQueue()
    {
        var folders = new FakeKnownFolder();
        folders.Paths[DocumentsFolderId] = @"C:\profile\Shared";
        folders.Paths[new Guid("4BD8D571-6D19-48D3-BE97-422220080E43")] = @"C:\other\shared";
        var context = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), folders);
        await service.InitializeAsync(context, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => service.ApplySaveLocationSuggestionsAsync(
            [SaveLocationCategory.NewDocuments, SaveLocationCategory.NewMusic], @"D:\", null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        Assert.Empty(folders.Redirected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative-folder")]
    public async Task ApplySaveLocation_RejectsRelativeDestination(string target)
    {
        var context = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(context, CancellationToken.None);
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplySaveLocationSuggestionsAsync(
            [SaveLocationCategory.NewDocuments], target, null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("relative-source")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\profile\..")]
    public async Task ApplySaveLocation_RejectsUncertainCurrentPath(string? current)
    {
        var folders = new FakeKnownFolder();
        if (current is not null) folders.Paths[DocumentsFolderId] = current;
        var context = new FakeModuleContext();
        var service = new CSlimService(new FakeRegistry(), folders);
        await service.InitializeAsync(context, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => service.ApplySaveLocationSuggestionsAsync(
            [SaveLocationCategory.NewDocuments], @"D:\", null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
    }

    [Fact]
    public async Task ApplySaveLocation_OnlyUnsupportedCategories_Throws()
    {
        var service = new CSlimService(new FakeRegistry(), new FakeKnownFolder());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<CslimItemsEmptyException>(
            () => service.ApplySaveLocationSuggestionsAsync(
                new[] { SaveLocationCategory.NewApps },
                "D:\\",
                null,
                CancellationToken.None));
    }
}
