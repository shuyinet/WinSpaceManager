using SysMgr.Core.Operations;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Modules.Tests.Fakes;
using SysMgr.Modules;
using SysMgr.Modules.Uninstall;
using SysMgr.Modules.Uninstall.Errors;
using Xunit;

namespace SysMgr.Modules.Tests;

public class UninstallServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAssociationDoesNotIncludeSimilarDirectoryPrefix(bool owned)
    {
        using var ws = new TempWorkspace();
        var install = ws.CreateDirectory("app");
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new ProcessInfo(7, "Other", Path.Combine(install + "Other", "other.exe")));
        if (owned) processes.Processes.Add(new ProcessInfo(8, "Owned", Path.Combine(install, "owned.exe")));
        var service = new UninstallService(new FakeRegistry(), processes, new FakeServiceQuery(), new FakeTaskQuery());
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var item = new UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, install, @"C:\uninstall.exe",
            SoftwareSource.RegistryX64, false, false, null, false);
        if (owned)
        {
            var error = await Assert.ThrowsAsync<SoftwareRunningException>(() => service.EnqueueUninstallAsync(item, Options(), null, CancellationToken.None));
            Assert.Equal("Owned", Assert.Single(error.RunningProcesses));
        }
        else Assert.True((await service.EnqueueUninstallAsync(item, Options(), null, CancellationToken.None)).Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessPreparationDoesNotBlockCallingSchedulerAndCancellationPreventsQueue(bool cancel)
    {
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processes = new InventoryProcesses(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("query not released");
            return [];
        });
        var service = new UninstallService(new FakeRegistry(), processes, new FakeServiceQuery(), new FakeTaskQuery());
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var item = new UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, @"C:\sample", @"C:\uninstall.exe",
            SoftwareSource.RegistryX64, false, false, null, false);
        var schedulers = new ConcurrentExclusiveSchedulerPair();
        var operation = Task.Factory.StartNew(() => service.EnqueueUninstallAsync(item, Options(), null, cancellation.Token),
            CancellationToken.None, TaskCreationOptions.None, schedulers.ExclusiveScheduler).Unwrap();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.None,
                schedulers.ExclusiveScheduler).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(operation.IsCompleted);
            if (cancel) cancellation.Cancel();
            release.Set();
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Empty(context.Queue.Plans);
            }
            else Assert.True((await operation.WaitAsync(TimeSpan.FromSeconds(3))).Success);
        }
        finally { release.Set(); schedulers.Complete(); await schedulers.Completion.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    private sealed class InventoryProcesses(Func<IReadOnlyCollection<ProcessInfo>> query) : IProcessQuery
    {
        public IReadOnlyCollection<ProcessInfo> Enumerate() => query();
        public void Kill(int id, bool tree) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(SoftwareSource.RegistryX64)]
    [InlineData(SoftwareSource.RegistryX86)]
    [InlineData(SoftwareSource.RegistryUser)]
    public async Task SameNameRegistrationsUseExactScannedIdentity(SoftwareSource source)
    {
        var keys = new[] { RegistryRoots.UninstallHklm + @"\one", RegistryRoots.UninstallHklmWow + @"\two", RegistryRoots.UninstallHkcu + @"\three" };
        var registry = new FakeRegistry();
        foreach (var key in keys) registry.SetValue(key, "DisplayName", "Same name");
        var service = new UninstallService(registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var items = await Drain(service.ScanInstalledAsync(null, CancellationToken.None, false));
        var selected = Assert.Single(items.Where(item => item.Source == source));
        Assert.NotNull(selected.RegistryKeyPath);
        var command = await service.GetUninstallCommandAsync(selected, CancellationToken.None);
        Assert.Equal(selected.RegistryKeyPath, Assert.Single(command.RelatedRegistryKeys));
        await service.EnqueueUninstallAsync(selected, Options(UninstallMode.Force), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        Assert.Equal(selected.RegistryKeyPath, Assert.Single(plan.Actions.Where(action => action.Kind == ActionKind.DeleteRegistry)).Key);
        var legacy = selected with { RegistryKeyPath = null };
        Assert.Equal(selected.RegistryKeyPath, Assert.Single((await service.GetUninstallCommandAsync(legacy, CancellationToken.None)).RelatedRegistryKeys));
    }

    [Theory]
    [InlineData("DisplayName")]
    [InlineData("DisplayVersion")]
    [InlineData("InstallLocation")]
    [InlineData("UninstallString")]
    [InlineData("removed")]
    public async Task ChangedRegistrationIsRejectedBeforePreviewAndQueue(string field)
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sample");
        var service = new UninstallService(registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None, false)));
        if (field == "removed") registry.DeleteKeyTree(HklmApp);
        else registry.SetValue(HklmApp, field, "Changed");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueUninstallAsync(item, Options(UninstallMode.Force), null, CancellationToken.None));
        Assert.Contains("重新扫描", error.Message);
        Assert.Empty(context.Queue.Plans);
    }

    [Fact]
    public async Task InventorySizeBudgetDoesNotPublishPartialSizeAndEmptyDirectoryIsMeasuredZero()
    {
        using var ws = new TempWorkspace();
        var folder = ws.CreateDirectory("size");
        var item = new UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, folder, null,
            SoftwareSource.RegistryX64, false, false, null, false);
        var empty = await UninstallService.FillSizeFromDiskAsync(item, CancellationToken.None);
        Assert.Equal(0L, empty.EstimatedSizeBytes);
        File.WriteAllBytes(Path.Combine(folder, "data"), new byte[8192]);
        var timedOut = await UninstallService.FillSizeFromDiskAsync(item, CancellationToken.None, TimeSpan.Zero);
        Assert.Null(timedOut.EstimatedSizeBytes);
        var measured = await UninstallService.FillSizeFromDiskAsync(item, CancellationToken.None);
        Assert.Equal(8192L, measured.EstimatedSizeBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InventoryReportsUnreadableLocationsAndContinuesLaterHives(bool wholeHive)
    {
        var inner = new FakeRegistry();
        inner.SetValue(RegistryRoots.UninstallHklm + @"\blocked", "DisplayName", "Blocked");
        inner.SetValue(RegistryRoots.UninstallHkcu + @"\readable", "DisplayName", "Readable");
        var service = new UninstallService(new InventoryRegistry(inner, wholeHive), new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        var reports = new List<ScanProgress>();
        var items = await Drain(service.ScanInstalledAsync(new InventoryProgress(reports.Add), CancellationToken.None, false));
        Assert.Equal("Readable", Assert.Single(items).DisplayName);
        var final = Assert.Single(reports.Where(p => p.Phase == ScanPhase.Done));
        Assert.Equal(1, final.UnreadableCount);
        Assert.Contains("denied", Assert.Single(final.UnreadableSamples!));
    }

    private sealed class InventoryRegistry(IRegistry inner, bool wholeHive) : IRegistry
    {
        public bool KeyExists(string key) => inner.KeyExists(key);
        public string? GetValue(string key, string? name) => !wholeHive && key.EndsWith("blocked") ? throw new UnauthorizedAccessException("denied") : inner.GetValue(key, name);
        public IReadOnlyCollection<string> EnumerateSubKeyNames(string key) => wholeHive && key == RegistryRoots.UninstallHklm ? throw new UnauthorizedAccessException("denied") : inner.EnumerateSubKeyNames(key);
        public IReadOnlyCollection<RegistryValueInfo> EnumerateValues(string key) => inner.EnumerateValues(key);
        public void CreateKey(string key) => inner.CreateKey(key);
        public void SetValue(string key, string name, string value) => inner.SetValue(key, name, value);
        public byte[]? GetBinaryValue(string key, string name) => inner.GetBinaryValue(key, name);
        public void SetBinaryValue(string key, string name, byte[] value) => inner.SetBinaryValue(key, name, value);
        public void DeleteValue(string key, string name) => inner.DeleteValue(key, name);
        public void DeleteKeyTree(string key) => inner.DeleteKeyTree(key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InventoryStreamsAcrossBatchesAndDoesNotPublishAfterCancellation(bool cancel)
    {
        var registry = new FakeRegistry();
        for (var i = 0; i < 70; i++)
            registry.SetValue(RegistryRoots.UninstallHklm + @"\sample" + i, "DisplayName", "Sample " + i);
        var service = new UninstallService(registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        using var cancellation = new CancellationTokenSource();
        var reports = new List<ScanProgress>();
        var progress = new InventoryProgress(p =>
        {
            reports.Add(p);
            if (cancel && p.ScannedCount == 33) cancellation.Cancel();
        });
        var items = new List<UninstallItem>();
        async Task Read()
        {
            await foreach (var item in service.ScanInstalledAsync(progress, cancellation.Token, false)) items.Add(item);
        }
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Read);
            Assert.Equal(32, items.Count);
            Assert.DoesNotContain(reports, p => p.Phase == ScanPhase.Done);
        }
        else
        {
            await Read();
            Assert.Equal(70, items.Count);
            Assert.Equal(70, items.Select(i => i.SoftwareId).Distinct().Count());
            Assert.Equal(70, reports.Single(p => p.Phase == ScanPhase.Done).ScannedCount);
        }
    }

    private sealed class InventoryProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }

    [Fact]
    public async Task ForcePlanUsesPathBoundariesAndPreservesSharedOrUnresolvedTasks()
    {
        using var ws = new TempWorkspace();
        var install = ws.CreateDirectory("app");
        var owned = Path.Combine(install, "owned.exe");
        var other = Path.Combine(install + "Other", "other.exe");
        var registry = new FakeRegistry();
        registry.SetValue(RegistryRoots.AppPaths + @"\owned.exe", "", owned);
        registry.SetValue(RegistryRoots.AppPaths + @"\other.exe", "", other);
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo("OwnedService", "Owned", "\"" + owned + "\" --service", ServiceState.Stopped));
        services.Services.Add(new ServiceInfo("OtherService", "Other", other, ServiceState.Stopped));
        services.Services.Add(new ServiceInfo("HostService", "Host", @"C:\Windows\host.exe --data " + install, ServiceState.Stopped));
        var tasks = new FakeTaskQuery();
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\owned", "Owned", owned, ExecutablePaths: [owned, Path.Combine(install, "second.exe")]));
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\shared-first", "Shared", owned, ExecutablePaths: [owned, other]));
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\shared-second", "Shared", other, ExecutablePaths: [other, owned]));
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\mixed-com", "Mixed", owned, ExecutablePaths: [owned], HasUnresolvedActions: true));
        tasks.Tasks.Add(new ScheduledTaskInfo(@"\other", "Other", other));
        var service = new UninstallService(registry, new FakeProcessQuery(), services, tasks);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var item = new UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, install, null,
            SoftwareSource.RegistryX64, false, false, null, false);
        var command = await service.GetUninstallCommandAsync(item, CancellationToken.None);
        Assert.Equal("OwnedService", Assert.Single(command.RelatedServices));
        Assert.Equal(@"\owned", Assert.Single(command.RelatedScheduledTasks));
        Assert.Equal(3, command.PreservedSharedTasks!.Count);
        Assert.Contains(RegistryRoots.AppPaths + @"\owned.exe", command.RelatedRegistryKeys);
        Assert.DoesNotContain(RegistryRoots.AppPaths + @"\other.exe", command.RelatedRegistryKeys);
        var result = await service.EnqueueUninstallAsync(item, Options(UninstallMode.Force), null, CancellationToken.None);
        Assert.True(result.Success);
        var plan = Assert.Single(context.Queue.Plans);
        Assert.Equal(@"\owned", Assert.Single(plan.Actions.Where(action => action.Kind == ActionKind.DeleteScheduledTask)).TaskPath);
        Assert.Equal("OwnedService", Assert.Single(plan.Actions.Where(action => action.Kind == ActionKind.StopService)).ServiceName);
        foreach (var task in command.PreservedSharedTasks) Assert.Contains(task, plan.Description);
        Assert.Contains(result.Warnings!, warning => warning.Contains("已保留") && warning.Contains("shared-second") && warning.Contains("mixed-com"));
    }

    [Theory]
    [InlineData("drive")]
    [InlineData("windows")]
    [InlineData("shared")]
    [InlineData("relative")]
    public async Task ForcePlanRejectsProtectedOrRelativeInstallLocationBeforeQueue(string kind)
    {
        var location = kind switch
        {
            "drive" => Path.GetPathRoot(Environment.SystemDirectory)!,
            "windows" => Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "shared" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            _ => "relative-folder"
        };
        var service = new UninstallService(new FakeRegistry(), new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var item = new UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, location, null,
            SoftwareSource.RegistryX64, false, false, null, false);
        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueUninstallAsync(item, Options(UninstallMode.Force), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandPreparationReturnsBeforeBlockingQueryAndHonorsCancellation(bool cancel)
    {
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource<Task<UninstallCommand>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new QueryServices(() =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test query not released");
            return [];
        });
        var service = new UninstallService(new FakeRegistry(), new FakeProcessQuery(), services, new FakeTaskQuery());
        var item = new UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, @"C:\sample", null,
            SoftwareSource.RegistryX64, false, false, null, false);
        var caller = new Thread(() =>
        {
            try { returned.TrySetResult(service.GetUninstallCommandAsync(item, cancellation.Token)); }
            catch (Exception ex) { returned.TrySetException(ex); }
        }) { IsBackground = true };
        caller.Start();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var preparing = await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(preparing.IsCompleted);
            if (cancel) cancellation.Cancel();
            Assert.False(preparing.IsCompleted);
            release.Set();
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await preparing.WaitAsync(TimeSpan.FromSeconds(3)));
            else Assert.Equal(item.SoftwareId, (await preparing.WaitAsync(TimeSpan.FromSeconds(3))).SoftwareId);
        }
        finally { release.Set(); caller.Join(TimeSpan.FromSeconds(3)); }
    }

    [Fact]
    public async Task PreCanceledCommandPreparationDoesNotQueryServices()
    {
        var calls = 0;
        var service = new UninstallService(new FakeRegistry(), new FakeProcessQuery(), new QueryServices(() => { calls++; return []; }), new FakeTaskQuery());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var item = new UninstallItem(Guid.NewGuid(), "Sample", null, null, null, null, @"C:\sample", null,
            SoftwareSource.RegistryX64, false, false, null, false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetUninstallCommandAsync(item, cancellation.Token));
        Assert.Equal(0, calls);
    }

    private sealed class QueryServices(Func<IReadOnlyCollection<ServiceInfo>> query) : IServiceQuery
    {
        public IReadOnlyCollection<ServiceInfo> EnumerateServices() => query();
        public void Stop(string name) => throw new NotSupportedException();
    }

    private const string HklmApp =
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SutApp";
    private const string HkcuApp =
        @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SutUserApp";

    private static async Task<List<T>> Drain<T>(
        IAsyncEnumerable<T> source, CancellationToken ct = default)
    {
        var list = new List<T>();
        await foreach (var x in source.WithCancellation(ct))
        {
            list.Add(x);
        }
        return list;
    }

    private static UninstallOptions Options(
        UninstallMode mode = UninstallMode.Standard,
        bool kill = false,
        string? customArgs = null)
        => new(mode, kill, customArgs);

    [Fact]
    public async Task InventoryCanSkipDiskSizingWithoutLosingApps()
    {
        using var ws = new TempWorkspace();
        var location = ws.CreateDirectory("app");
        ws.CreateFile("app/data.bin", "payload");
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sample");
        registry.SetValue(HklmApp, "InstallLocation", location);
        var service = new UninstallService(registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        var fast = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None, false)));
        var full = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));
        Assert.Equal(fast.SoftwareId, full.SoftwareId);
        Assert.True(fast.EstimatedSizeBytes is null or <= 0);
        Assert.True(full.EstimatedSizeBytes > 0);
    }
    [Fact]
    public async Task Scan_ListsAppsFromAllHives_SkipsNameless()
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HkcuApp, "DisplayName", "Sut User App");
        registry.SetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Nameless",
            "Publisher", "Acme");

        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());

        var items = await Drain(service.ScanInstalledAsync(null, CancellationToken.None));

        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.Source == SoftwareSource.RegistryX64);
        Assert.Contains(items, i => i.Source == SoftwareSource.RegistryUser);
    }

    [Fact]
    public async Task Scan_RecentInstallDate_NotLongUnused()
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(
            HklmApp, "InstallDate", DateTimeOffset.Now.AddDays(-10).ToString("yyyyMMdd"));

        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());

        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));
        Assert.False(item.IsLongUnused);
    }

    [Fact]
    public async Task Scan_OldInstallNoPrefetchNoStartup_LongUnused()
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(
            HklmApp, "InstallDate", DateTimeOffset.Now.AddDays(-200).ToString("yyyyMMdd"));
        registry.SetValue(HklmApp, "UninstallString", @"C:\Sut\zqxsutapp.exe");

        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());

        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));
        Assert.True(item.IsLongUnused);
    }

    [Fact]
    public async Task GetCommand_Msi_ClassifiedAndSilentCapable()
    {
        var registry = new FakeRegistry();
        registry.SetValue(
            HklmApp,
            "UninstallString",
            "msiexec.exe /i{11111111-1111-1111-1111-111111111111}");
        var item = new UninstallItem(
            Guid.NewGuid(), "Sut App", null, null, null, null, null,
            registry.GetValue(HklmApp, "UninstallString"),
            SoftwareSource.RegistryX64, false, false, null, false);

        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());

        var command = await service.GetUninstallCommandAsync(item, CancellationToken.None);

        Assert.Equal(UninstallerType.Msi, command.UninstallerType);
        Assert.True(command.IsSilentSupported);
        Assert.Equal("/qn /norestart", command.SilentArgs);
    }

    [Fact]
    public async Task Enqueue_Standard_BuildsUninstallerPlanAndRegistersResidualTarget()
    {
        using var ws = new TempWorkspace();
        var registry = new FakeRegistry();
        var uninstaller = ws.CreateFile("uninst.exe");
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HklmApp, "Publisher", "Acme");
        registry.SetValue(HklmApp, "UninstallString", uninstaller);

        var ctx = new FakeModuleContext();
        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        var result = await service.EnqueueUninstallAsync(item, Options(), null, CancellationToken.None);

        Assert.True(result.Success);
        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.Equal("FR-UNINSTALL-02", plan.FrId);
        Assert.Equal(SafetyLevel.Medium, plan.SafetyLevel);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(ActionKind.RunExternalUninstaller, action.Kind);

        var registered = Assert.Single(ctx.Recorder.Targets);
        Assert.Equal(plan.PlanId, registered.Key);
        Assert.Equal("Sut App", registered.Value.DisplayName);
        Assert.Equal("Acme", registered.Value.Publisher);
        Assert.True(ctx.Recorder.ResidualTriggered);
    }

    [Fact]
    public async Task Enqueue_StandardWithCustomArgs_AppendedToTarget()
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HklmApp, "UninstallString", @"C:\Sut\setup.exe");

        var ctx = new FakeModuleContext();
        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        await service.EnqueueUninstallAsync(
            item, Options(customArgs: "--foo"), null, CancellationToken.None);

        var action = Assert.Single(ctx.Queue.Plans).Actions.Single();
        Assert.EndsWith("--foo", action.Target);
    }

    [Fact]
    public async Task Enqueue_StandardWithoutUninstallString_Throws()
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");

        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        await Assert.ThrowsAsync<UninstallerNotFoundException>(
            () => service.EnqueueUninstallAsync(item, Options(), null, CancellationToken.None));
    }

    [Fact]
    public async Task Enqueue_ForceWhenUninstallerAvailable_Throws()
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HklmApp, "UninstallString", @"C:\Sut\setup.exe");

        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        await Assert.ThrowsAsync<UninstallerAvailableException>(
            () => service.EnqueueUninstallAsync(item, Options(UninstallMode.Force), null, CancellationToken.None));
    }

    [Fact]
    public async Task Enqueue_ForceNoUninstaller_BuildsLowPlanWithFileAndRegistry()
    {
        using var ws = new TempWorkspace();
        var installDir = ws.CreateDirectory("install");
        ws.CreateFile("install/app.exe", "abc");

        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HklmApp, "InstallLocation", installDir);

        var ctx = new FakeModuleContext();
        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        await service.EnqueueUninstallAsync(
            item, Options(UninstallMode.Force), null, CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.Equal("FR-UNINSTALL-04", plan.FrId);
        Assert.Equal(SafetyLevel.Low, plan.SafetyLevel);
        Assert.Equal(
            new[] { ActionKind.DeleteFile, ActionKind.DeleteRegistry },
            plan.Actions.Select(a => a.Kind));
        Assert.Equal(installDir, plan.Actions[0].Target);
    }

    [Fact]
    public async Task Enqueue_RunningProcessWithoutKill_Throws()
    {
        using var ws = new TempWorkspace();
        var installDir = ws.CreateDirectory("install");
        var runningExe = Path.Combine(installDir, "app.exe");
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HklmApp, "InstallLocation", installDir);

        var processes = new FakeProcessQuery();
        processes.Processes.Add(new ProcessInfo(4242, "app", runningExe));

        var service = new UninstallService(
            registry, processes, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        var ex = await Assert.ThrowsAsync<SoftwareRunningException>(
            () => service.EnqueueUninstallAsync(item, Options(), null, CancellationToken.None));
        Assert.Contains("app", ex.RunningProcesses);
    }

    [Fact]
    public async Task Enqueue_RunningProcessWithKill_IncludesKillAction()
    {
        using var ws = new TempWorkspace();
        var installDir = ws.CreateDirectory("install");
        var runningExe = Path.Combine(installDir, "app.exe");
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HklmApp, "InstallLocation", installDir);
        registry.SetValue(HklmApp, "UninstallString", @"C:\Sut\uninstall.exe");

        var processes = new FakeProcessQuery();
        processes.Processes.Add(new ProcessInfo(4242, "app", runningExe));

        var ctx = new FakeModuleContext();
        var service = new UninstallService(
            registry, processes, new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        await service.EnqueueUninstallAsync(
            item, Options(UninstallMode.Standard, kill: true), null, CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.Equal(ActionKind.KillProcess, plan.Actions[0].Kind);
        Assert.Equal("4242", plan.Actions[0].OriginalValue);
    }

    [Fact]
    public async Task Enqueue_Uwp_Throws()
    {
        var item = new UninstallItem(
            Guid.NewGuid(), "Sut Uwp", null, null, null, null, null, null,
            SoftwareSource.Uwp, false, false, null, false);
        var service = new UninstallService(
            new FakeRegistry(), new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<UwpNotSupportedV1Exception>(
            () => service.EnqueueUninstallAsync(item, Options(), null, CancellationToken.None));
    }

    [Fact]
    public async Task Enqueue_SilentMode_Throws()
    {
        var item = new UninstallItem(
            Guid.NewGuid(), "Sut App", null, null, null, null, null, @"C:\Sut\a.exe",
            SoftwareSource.RegistryX64, false, false, null, false);
        var service = new UninstallService(
            new FakeRegistry(), new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<NotSupportedException>(
            () => service.EnqueueUninstallAsync(item, Options(UninstallMode.Silent), null, CancellationToken.None));
    }

    [Fact]
    public async Task Enqueue_PreviewCancelled_ReturnsFalseAndSkipsQueue()
    {
        var registry = new FakeRegistry();
        registry.SetValue(HklmApp, "DisplayName", "Sut App");
        registry.SetValue(HklmApp, "UninstallString", @"C:\Sut\setup.exe");

        var ctx = new FakeModuleContext();
        ctx.TrustStub.Confirmed = false;
        var service = new UninstallService(
            registry, new FakeProcessQuery(), new FakeServiceQuery(), new FakeTaskQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);
        var item = Assert.Single(await Drain(service.ScanInstalledAsync(null, CancellationToken.None)));

        var result = await service.EnqueueUninstallAsync(item, Options(), null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(ctx.Queue.Plans);
    }
}
