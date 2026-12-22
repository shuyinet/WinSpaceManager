using SysMgr.Core.Operations;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Modules.Tests.Fakes;
using SysMgr.Modules.Residual;
using SysMgr.Modules.Residual.Errors;
using Xunit;

namespace SysMgr.Modules.Tests;

public class ResidualServiceTests : IDisposable
{
    [Theory]
    [InlineData("root")]
    [InlineData("ancestor")]
    [InlineData("child")]
    public async Task FileScanSkipsLinkedRootsAndMovedApplicationEntrances(string mode)
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        var application = ws.CreateDirectory("external/" + Keyword);
        var outside = ws.CreateFile("external/" + Keyword + "/data", "keep moved data");
        var alias = Path.Combine(ws.Root, "alias");
        string root;
        if (mode == "child")
        {
            root = ws.CreateDirectory("scan");
            alias = Path.Combine(root, Keyword);
            external = application;
        }
        else if (mode == "ancestor")
        {
            ws.CreateFile("external/scan/" + Keyword + "/data", "keep");
            root = Path.Combine(alias, "scan");
        }
        else root = alias;
        new SysMgr.Infra.LinkManager().CreateJunction(alias, external);
        try
        {
            var progress = new CaptureProgress();
            var service = new ResidualService(new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery(), [root]);
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var found = new List<ResidualItem>();
            await foreach (var item in service.ScanResidualAsync(Target(), Options([ResidualCategory.File]), progress, CancellationToken.None)) found.Add(item);
            Assert.Empty(found);
            Assert.True(progress.Values.Last().UnreadableCount > 0);
            Assert.Equal("keep moved data", File.ReadAllText(outside));
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupRejectsStaleLinkedFileTargetsBeforeQueue(bool shortcut)
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        var outside = ws.CreateFile("external/app.lnk", "keep");
        var alias = Path.Combine(ws.Root, "alias");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, external);
        try
        {
            var context = new FakeModuleContext();
            var service = new ResidualService(new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery());
            await service.InitializeAsync(context, CancellationToken.None);
            var item = new ResidualItem(Guid.NewGuid(), Guid.NewGuid(), shortcut ? ResidualCategory.Startup : ResidualCategory.File,
                shortcut ? Path.Combine(alias, "app.lnk") : alias, null, new SafetyVerdict(SafetyLevel.High, "test", []), 4, Keyword, "test");
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => service.EnqueueCleanupAsync([item], new(false), null, CancellationToken.None));
            Assert.Empty(context.Queue.Plans);
            Assert.Equal("keep", File.ReadAllText(outside));
        }
        finally { Directory.Delete(alias); }
    }

    private const string SharedPublisher = "AcmeResidualVendorProbe";

    [Theory]
    [InlineData(ResidualCategory.Registry)]
    [InlineData(ResidualCategory.Startup)]
    [InlineData(ResidualCategory.Service)]
    [InlineData(ResidualCategory.ScheduledTask)]
    public async Task PublisherOnlyAssociationRequiresManualConfirmation(ResidualCategory category)
    {
        var path = @"C:\Apps\" + SharedPublisher + @"\OtherProduct\app.exe";
        var registry = new FakeRegistry();
        registry.SetValue(RegistryRoots.UninstallHkcu + @"\vendor-other", "DisplayName", SharedPublisher + " OtherProduct");
        registry.SetValue(RegistryRoots.RunHkcu, "Neutral", path);
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo("Neutral", "Neutral", path, ServiceState.Stopped));
        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\neutral", "Neutral", path));
        var service = new ResidualService(registry, services, tasks);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var target = Target() with { Publisher = SharedPublisher };
        var item = Assert.Single(await Scan(service, target, Options([category])));
        Assert.Equal(SharedPublisher, item.MatchedBy);
        Assert.Equal(SafetyLevel.Low, item.Verdict.Level);
        Assert.Contains("仅发布商", item.Description);
        Assert.Contains("其他软件", item.Verdict.Reason);
    }

    [Theory]
    [InlineData(ResidualCategory.Service)]
    [InlineData(ResidualCategory.ScheduledTask)]
    public async Task ProductPathEvidenceTakesPriorityOverPublisherName(ResidualCategory category)
    {
        var path = @"C:\Apps\" + SharedPublisher + @"\" + Keyword + @"\app.exe";
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo(SharedPublisher + " Service", "Neutral", path, ServiceState.Stopped));
        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\neutral", SharedPublisher + " Task", path));
        var service = new ResidualService(new FakeRegistry(), services, tasks);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Scan(service, Target() with { Publisher = SharedPublisher }, Options([category])));
        Assert.Equal(Keyword, item.MatchedBy);
        Assert.Equal(SafetyLevel.High, item.Verdict.Level);
        Assert.DoesNotContain("仅发布商", item.Description);
    }

    [Fact]
    public async Task ExplicitAdditionalKeywordIsNotMistakenForImplicitPublisherFallback()
    {
        var registry = new FakeRegistry();
        registry.SetValue(RegistryRoots.UninstallHkcu + @"\explicit", "DisplayName", SharedPublisher + " Product");
        var service = new ResidualService(registry, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Scan(service, Target() with { Publisher = SharedPublisher },
            Options([ResidualCategory.Registry], [SharedPublisher])));
        Assert.Equal(SafetyLevel.High, item.Verdict.Level);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TaskScanFindsLaterExecAndFlagsMixedOwnership(bool allAssociated, bool unresolved)
    {
        var tasks = new FakeTaskQuery();
        var first = allAssociated ? @"C:\Apps\" + Keyword + @"\first.exe" : @"C:\Other\first.exe";
        var second = @"C:\Apps\" + Keyword + @"\second.exe";
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\shared", "Neutral", first, ExecutablePaths: [first, second], HasUnresolvedActions: unresolved));
        var service = new ResidualService(new FakeRegistry(), new FakeServiceQuery(), tasks);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Scan(service, Target(), Options([ResidualCategory.ScheduledTask])));
        Assert.Equal(allAssociated && !unresolved ? SafetyLevel.High : SafetyLevel.Low, item.Verdict.Level);
        if (!allAssociated || unresolved)
        {
            Assert.Contains("全部执行动作", item.Description);
            Assert.Contains(first, item.Verdict.Evidence);
            Assert.Contains(second, item.Verdict.Evidence);
        }
    }

    [Fact]
    public async Task TaskNameWithoutExecutableEvidenceRequiresManualReview()
    {
        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\unknown", Keyword, null));
        var service = new ResidualService(new FakeRegistry(), new FakeServiceQuery(), tasks);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Scan(service, Target(), Options([ResidualCategory.ScheduledTask])));
        Assert.Equal(SafetyLevel.Low, item.Verdict.Level);
    }

    [Theory]
    [InlineData(ResidualCategory.Startup)]
    [InlineData(ResidualCategory.Service)]
    [InlineData(ResidualCategory.ScheduledTask)]
    public async Task SimilarPathPrefixCannotAssociateOtherSoftware(ResidualCategory category)
    {
        var path = @"C:\Apps\" + Keyword + @"Other\app.exe";
        var registry = new FakeRegistry();
        registry.SetValue(RegistryRoots.RunHkcu, "Neutral", "\"" + path + "\"");
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo("Neutral", "Neutral", path, ServiceState.Stopped));
        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\neutral", "Neutral", path));
        var service = new ResidualService(registry, services, tasks);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        Assert.Empty(await Scan(service, Target(), Options([category])));
    }

    [Fact]
    public async Task StartupCategoryIncludesWowRunAndRegistryFilterDoesNotLeakStartupItems()
    {
        var registry = new FakeRegistry();
        registry.SetValue(RegistryRoots.RunHklmWow, "sample", @"C:\Apps\" + Keyword + @"\app.exe");
        registry.SetValue(RegistryRoots.UninstallHkcu + @"\sample", "DisplayName", Keyword);
        var service = new ResidualService(registry, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var startup = await Scan(service, Target(), Options([ResidualCategory.Startup]));
        Assert.Contains(startup, item => item.Target == RegistryRoots.RunHklmWow);
        Assert.All(startup, item => Assert.Equal(ResidualCategory.Startup, item.Category));
        var registrations = await Scan(service, Target(), Options([ResidualCategory.Registry]));
        Assert.All(registrations, item => Assert.Equal(ResidualCategory.Registry, item.Category));
        Assert.Single(registrations);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("ancestor")]
    [InlineData("child")]
    public void ShortcutTraversalDoesNotFollowLinks(string mode)
    {
        using var ws = new TempWorkspace();
        var menu = ws.CreateDirectory("menu");
        var external = ws.CreateDirectory("external");
        var outside = ws.CreateFile("external/outside.lnk", "keep");
        var normal = ws.CreateFile("menu/nested/normal.LNK", "keep");
        string alias;
        if (mode == "root")
        {
            alias = Path.Combine(ws.Root, "linked-menu");
            menu = alias;
        }
        else if (mode == "ancestor")
        {
            ws.CreateFile("external/menu/outside.lnk", "keep");
            alias = Path.Combine(ws.Root, "alias");
            menu = Path.Combine(alias, "menu");
        }
        else alias = Path.Combine(menu, "linked-child");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, external);
        try
        {
            var paths = ResidualService.EnumerateShortcuts(menu, CancellationToken.None, (_, _) => { }).ToArray();
            Assert.DoesNotContain(outside, paths);
            if (mode == "child") Assert.Equal(Path.GetFullPath(normal), Assert.Single(paths));
            else Assert.Empty(paths);
            Assert.Equal("keep", File.ReadAllText(outside));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public void ShortcutTraversalChecksCancellationBetweenEntries()
    {
        using var ws = new TempWorkspace();
        ws.CreateFile("menu/one.lnk");
        ws.CreateFile("menu/two.lnk");
        using var cancellation = new CancellationTokenSource();
        using var paths = ResidualService.EnumerateShortcuts(Path.Combine(ws.Root, "menu"), cancellation.Token, (_, _) => { }).GetEnumerator();
        Assert.True(paths.MoveNext());
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => paths.MoveNext());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClsidInstallLocationRequiresDirectoryBoundary(bool sibling)
    {
        var registry = new FakeRegistry();
        var clsid = RegistryRoots.Hklm + @"\SOFTWARE\Classes\CLSID\sample";
        registry.SetValue(clsid + @"\InprocServer32", "", sibling ? @"C:\Vendor\ToolOther\extension.dll" : @"C:\Vendor\Tool\extension.dll");
        var service = new ResidualService(registry, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var items = await Scan(service, Target(@"C:\Vendor\Tool"), Options([ResidualCategory.Registry]));
        Assert.Equal(sibling ? 0 : 1, items.Count);
    }

    [Fact]
    public async Task FailedServiceEnumerationReportsPartialCoverageAndContinuesTasks()
    {
        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\sample", Keyword, @"C:\sample\" + Keyword + ".exe"));
        var service = new ResidualService(new FakeRegistry(), new UnreadableServices(), tasks);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var progress = new CaptureProgress();
        var items = new List<ResidualItem>();
        await foreach (var item in service.ScanResidualAsync(Target(), Options([ResidualCategory.Service, ResidualCategory.ScheduledTask]), progress, CancellationToken.None))
            items.Add(item);
        Assert.Equal(ResidualCategory.ScheduledTask, Assert.Single(items).Category);
        var final = Assert.Single(progress.Values.Where(value => value.Phase == ScanPhase.Done));
        Assert.Equal(1, final.UnreadableCount);
        Assert.Contains(final.UnreadableSamples!, value => value.Contains("服务"));
    }

    [Theory]
    [InlineData("subkeys")]
    [InlineData("value")]
    [InlineData("run")]
    public async Task SkippedRegistryReadsAreIncludedInCoverage(string failure)
    {
        var registry = new FakeRegistry();
        registry.SetValue(RegistryRoots.UninstallHklm + @"\blocked", "DisplayName", Keyword);
        registry.SetValue(RegistryRoots.UninstallHkcu + @"\readable", "DisplayName", Keyword);
        var service = new ResidualService(new UnreadableRegistry(registry, failure), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var progress = new CaptureProgress();
        var items = new List<ResidualItem>();
        await foreach (var item in service.ScanResidualAsync(Target(), Options([failure == "run" ? ResidualCategory.Startup : ResidualCategory.Registry]), progress, CancellationToken.None)) items.Add(item);
        if (failure != "run") Assert.Contains(items, item => item.Target.EndsWith("readable"));
        Assert.True(progress.Values.Last().UnreadableCount > 0);
        Assert.NotEmpty(progress.Values.Last().UnreadableSamples!);
    }

    [Fact]
    public async Task CancellationDuringServiceQueryCannotProduceCompletedReport()
    {
        using var cancellation = new CancellationTokenSource();
        var services = new UnreadableServices(() =>
        {
            cancellation.Cancel();
            return [new ServiceInfo(Keyword, Keyword, null, ServiceState.Stopped)];
        });
        var service = new ResidualService(new FakeRegistry(), services, new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var progress = new CaptureProgress();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in service.ScanResidualAsync(Target(), Options([ResidualCategory.Service]), progress, cancellation.Token)) { }
        });
        Assert.DoesNotContain(progress.Values, value => value.Phase == ScanPhase.Done);
    }

    private sealed class UnreadableServices(Func<IReadOnlyCollection<ServiceInfo>>? query = null) : IServiceQuery
    {
        public IReadOnlyCollection<ServiceInfo> EnumerateServices() => query?.Invoke() ?? throw new UnauthorizedAccessException("denied");
        public void Stop(string name) => throw new NotSupportedException();
    }
    private sealed class CaptureProgress : IProgress<SysMgr.Modules.ScanProgress>
    {
        public List<SysMgr.Modules.ScanProgress> Values { get; } = [];
        public void Report(SysMgr.Modules.ScanProgress value) => Values.Add(value);
    }
    private sealed class UnreadableRegistry(IRegistry inner, string failure) : IRegistry
    {
        public bool KeyExists(string key) => inner.KeyExists(key);
        public string? GetValue(string key, string? name) => failure == "value" && key.EndsWith("blocked") ? throw new UnauthorizedAccessException("denied") : inner.GetValue(key, name);
        public IReadOnlyCollection<string> EnumerateSubKeyNames(string key) => failure == "subkeys" && key == RegistryRoots.UninstallHklm ? throw new UnauthorizedAccessException("denied") : inner.EnumerateSubKeyNames(key);
        public IReadOnlyCollection<RegistryValueInfo> EnumerateValues(string key) => failure == "run" && key == RegistryRoots.RunHkcu ? throw new UnauthorizedAccessException("denied") : inner.EnumerateValues(key);
        public void CreateKey(string key) => inner.CreateKey(key);
        public void SetValue(string key, string name, string value) => inner.SetValue(key, name, value);
        public byte[]? GetBinaryValue(string key, string name) => inner.GetBinaryValue(key, name);
        public void SetBinaryValue(string key, string name, byte[] value) => inner.SetBinaryValue(key, name, value);
        public void DeleteValue(string key, string name) => inner.DeleteValue(key, name);
        public void DeleteKeyTree(string key) => inner.DeleteKeyTree(key);
    }

    private const string Keyword = "Zqxsutres";

    private readonly string _localDir;
    private string? _lnk;

    public ResidualServiceTests()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _localDir = Path.Combine(local, Keyword);
        Directory.CreateDirectory(_localDir);
        File.WriteAllText(Path.Combine(_localDir, "f.txt"), "data");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_localDir))
            {
                Directory.Delete(_localDir, true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        try
        {
            if (_lnk is not null && File.Exists(_lnk))
            {
                File.Delete(_lnk);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static ResidualScanTarget Target(string? installLocation = null)
        => new(Guid.NewGuid(), Keyword, null, installLocation);

    private static ResidualScanOptions Options(
        IReadOnlyList<ResidualCategory>? categories = null,
        string[]? extras = null)
        => new(categories, extras);

    private static async Task<List<ResidualItem>> Scan(
        ResidualService service,
        ResidualScanTarget target,
        ResidualScanOptions options)
    {
        var items = new List<ResidualItem>();
        await foreach (var item in service.ScanResidualAsync(
                           target, options, null, CancellationToken.None))
        {
            items.Add(item);
        }
        return items;
    }

    [Fact]
    public async Task Scan_OrphanUninstallKey_FoundRegistry()
    {
        var registry = new FakeRegistry();
        var key = RegistryRoots.UninstallHkcu + @"\Orphan";
        registry.SetValue(key, "DisplayName", Keyword);

        var service = new ResidualService(
            registry, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var target = Target();
        var item = Assert.Single(await Scan(
            service, target, Options(new[] { ResidualCategory.Registry })));
        Assert.Equal(ResidualCategory.Registry, item.Category);
        Assert.Equal(key, item.Target);
        Assert.Equal(target.SoftwareId, item.SoftwareId);
    }

    [Fact]
    public async Task Scan_AppPaths_Found()
    {
        var registry = new FakeRegistry();
        var key = RegistryRoots.AppPaths + "\\" + Keyword + ".exe";
        registry.SetValue(key, string.Empty, @"C:\Sut\app.exe");

        var service = new ResidualService(
            registry, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var items = await Scan(service, Target(), Options(new[] { ResidualCategory.Registry }));
        Assert.Contains(items, i => i.Target == key);
    }

    [Fact]
    public async Task Scan_RunValue_FoundStartupWithValueName()
    {
        var registry = new FakeRegistry();
        registry.SetValue(
            RegistryRoots.RunHkcu, "SutTray", $"\"C:\\Sut\\{Keyword}\\app.exe\"");

        var service = new ResidualService(
            registry, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var item = Assert.Single(await Scan(service, Target(), Options(new[] { ResidualCategory.Startup })));
        Assert.Equal(ResidualCategory.Startup, item.Category);
        Assert.Equal(RegistryRoots.RunHkcu, item.Target);
        Assert.Equal("SutTray", item.ValueName);
    }

    [Fact]
    public async Task Scan_FileDirectory_FoundWithSize()
    {
        var service = new ResidualService(
            new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var item = Assert.Single(await Scan(service, Target(), Options(new[] { ResidualCategory.File })));
        Assert.Equal(ResidualCategory.File, item.Category);
        Assert.Equal(_localDir, item.Target);
        Assert.NotNull(item.EstimatedSizeBytes);
        Assert.True(item.EstimatedSizeBytes > 0);
    }

    [Fact]
    public async Task Scan_StartMenuShortcut_FoundStartupFile()
    {
        var menuRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs");
        Directory.CreateDirectory(menuRoot);
        _lnk = Path.Combine(menuRoot, Keyword + ".lnk");
        File.WriteAllText(_lnk, "x");

        var service = new ResidualService(
            new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var items = await Scan(service, Target(), Options(new[] { ResidualCategory.Startup }));
        var lnkItem = Assert.Single(items.Where(i => i.Target == _lnk));
        Assert.Equal(ResidualCategory.Startup, lnkItem.Category);
        Assert.Null(lnkItem.ValueName);
    }

    [Fact]
    public async Task Scan_Service_Found()
    {
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo(
            Keyword, "Sut Service", $@"C:\Sut\{Keyword}\svc.exe", ServiceState.Running));

        var service = new ResidualService(
            new FakeRegistry(), services, new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var item = Assert.Single(await Scan(service, Target(), Options(new[] { ResidualCategory.Service })));
        Assert.Equal(ResidualCategory.Service, item.Category);
        Assert.Equal(Keyword, item.Target);
    }

    [Fact]
    public async Task Scan_Task_Found()
    {
        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo(
            $@"\Sut\{Keyword}", Keyword, $@"C:\Sut\{Keyword}\task.exe"));

        var service = new ResidualService(
            new FakeRegistry(), new FakeServiceQuery(), tasks);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var item = Assert.Single(await Scan(service, Target(), Options(new[] { ResidualCategory.ScheduledTask })));
        Assert.Equal(ResidualCategory.ScheduledTask, item.Category);
        Assert.Equal($@"\Sut\{Keyword}", item.Target);
    }

    [Fact]
    public async Task Scan_CategoryFilter_OnlyReturnsRequested()
    {
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo(
            Keyword, "Sut Service", null, ServiceState.Running));

        var service = new ResidualService(
            new FakeRegistry(), services, new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var items = await Scan(service, Target(), Options(new[] { ResidualCategory.Service }));
        Assert.Single(items);
        Assert.Equal(ResidualCategory.Service, items[0].Category);
    }

    [Fact]
    public async Task Scan_AdditionalKeyword_MatchesOtherNames()
    {
        var registry = new FakeRegistry();
        var key = RegistryRoots.UninstallHkcu + @"\Legacy";
        registry.SetValue(key, "DisplayName", "Legacy Name");

        var service = new ResidualService(
            registry, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        // 主关键词不匹配，用户补充 "Legacy" 命中
        var items = await Scan(
            service,
            Target(),
            Options(new[] { ResidualCategory.Registry }, new[] { "Legacy" }));
        Assert.Contains(items, i => i.Target == key);
    }

    [Fact]
    public async Task Scan_StopwordOnlyTarget_Throws()
    {
        var service = new ResidualService(
            new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<ResidualTargetInvalidException>(
            () => Scan(
                service,
                new ResidualScanTarget(Guid.NewGuid(), "Update", null, null),
                Options(new[] { ResidualCategory.Registry })));
    }

    [Fact]
    public async Task Enqueue_EmptyItems_Throws()
    {
        var service = new ResidualService(
            new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<ResidualItemsEmptyException>(
            () => service.EnqueueCleanupAsync(
                Array.Empty<ResidualItem>(),
                new ResidualCleanupOptions(false),
                null,
                CancellationToken.None));
    }

    [Fact]
    public async Task Enqueue_DryRun_ReturnsSuccessWithoutTouchingQueue()
    {
        var ctx = new FakeModuleContext();
        var service = new ResidualService(
            new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var item = new ResidualItem(
            Guid.NewGuid(), Guid.NewGuid(), ResidualCategory.File, "C:\\x",
            null, new SafetyVerdict(SafetyLevel.High, "r", Array.Empty<string>()),
            0, Keyword, "d");

        var result = await service.EnqueueCleanupAsync(
            new[] { item },
            new ResidualCleanupOptions(DryRun: true),
            null,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Empty(ctx.Queue.Plans);
    }

    [Fact]
    public async Task Enqueue_PreviewCancelled_FalseAndSkipsQueue()
    {
        var ctx = new FakeModuleContext();
        ctx.TrustStub.Confirmed = false;
        var service = new ResidualService(
            new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var item = new ResidualItem(
            Guid.NewGuid(), Guid.NewGuid(), ResidualCategory.File, "C:\\x",
            null, new SafetyVerdict(SafetyLevel.High, "r", Array.Empty<string>()),
            0, Keyword, "d");

        var result = await service.EnqueueCleanupAsync(
            new[] { item },
            new ResidualCleanupOptions(false),
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(ctx.Queue.Plans);
    }

    [Fact]
    public async Task Enqueue_Confirmed_MapsActionsAndPlanSafetyIsLowest()
    {
        var registry = new FakeRegistry();
        var orphanKey = RegistryRoots.UninstallHkcu + @"\Orphan";
        registry.SetValue(orphanKey, "DisplayName", Keyword);
        registry.SetValue(
            RegistryRoots.RunHkcu, "SutTray", $"\"C:\\Sut\\{Keyword}\\app.exe\"");

        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo(
            Keyword, "Sut Service", null, ServiceState.Running));

        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo($@"\Sut\{Keyword}", Keyword, null));

        var ctx = new FakeModuleContext();
        // 服务项打 Low，其余 High → 整体 Low
        ctx.SafetyStub.Level = SafetyLevel.High;
        var original = ctx.Safety;
        ctx.Safety = new ServiceLowClassifier();

        var service = new ResidualService(registry, services, tasks);
        await service.InitializeAsync(ctx, CancellationToken.None);

        var items = await Scan(service, Target(), Options());

        await service.EnqueueCleanupAsync(
            items,
            new ResidualCleanupOptions(false),
            null,
            CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.True(plan.UserConfirmed);
        Assert.Equal(SafetyLevel.Low, plan.SafetyLevel);

        var kinds = plan.Actions.Select(a => a.Kind).ToList();
        Assert.Contains(ActionKind.DeleteRegistry, kinds);
        Assert.Contains(ActionKind.StopService, kinds);
        Assert.Contains(ActionKind.DeleteScheduledTask, kinds);

        var stopAction = plan.Actions.Single(a => a.Kind == ActionKind.StopService);
        Assert.Equal(Keyword, stopAction.ServiceName);

        var taskAction = plan.Actions.Single(a => a.Kind == ActionKind.DeleteScheduledTask);
        Assert.Equal($@"\Sut\{Keyword}", taskAction.TaskPath);
    }

    private sealed class ServiceLowClassifier : ISafetyClassifier
    {
        public SafetyVerdict Classify(ScannedItem item)
            => new(
                item.Type == ItemType.Service ? SafetyLevel.Low : SafetyLevel.High,
                "测试",
                Array.Empty<string>());
    }
}
