using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using SysMgr.Modules.Cleanup;
using SysMgr.Modules.Cleanup.Errors;
using Xunit;

namespace SysMgr.Modules.Tests;

public class CleanupServiceTests : IDisposable
{
    [Theory]
    [InlineData("missing")]
    [InlineData("file")]
    [InlineData("directory")]
    public async Task FileOnlyRemainingVerificationEnforcesTypeEvenWithoutSavedIdentity(string currentType)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "old-log.log");
        if (currentType == "file") File.WriteAllText(path, "log");
        if (currentType == "directory")
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "important.txt"), "retain");
        }
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = new JunkItem(Guid.NewGuid(), JunkKind.AppLogs, null, path,
            new(SafetyLevel.High, "fixture", []), 3, false, "old file-only result", RequireFileTarget: true);
        Assert.Null(item.ExpectedFileIdentity);
        if (currentType == "directory")
        {
            var error = await Assert.ThrowsAsync<IOException>(() => service.GetRemainingSizeAsync(item, CancellationToken.None));
            Assert.Contains("目录占用", error.Message);
            Assert.Equal("retain", File.ReadAllText(Path.Combine(path, "important.txt")));
        }
        else
        {
            Assert.Equal(currentType == "file" ? 3L : 0L, await service.GetRemainingSizeAsync(item, CancellationToken.None));
            if (currentType == "file") Assert.Equal("log", File.ReadAllText(path));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HandleBoundDeletionRejectsNewLinkedAncestorEvenWhenFileIdentityStillMatches(bool nested, bool nativeDirect)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("scan");
        var relative = nested ? @"nested\cache.log" : "cache.log";
        var file = Path.GetFullPath(ws.CreateFile(nested ? "scan/nested/cache.log" : "scan/cache.log", "original retained"));
        var held = Path.Combine(ws.Root, "held");
        var expected = new FileIdentityQuery().GetIdentity(file);
        var linked = false;
        void ReplaceAncestor()
        {
            Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(source)));
            Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(held)));
            Directory.Move(source, held);
            new LinkManager().CreateJunction(source, held);
            linked = true;
            Assert.Equal(expected, new FileIdentityQuery().GetIdentity(file));
        }
        var query = new CallbackFileIdentity(path =>
        {
            var observed = new FileIdentityQuery().GetIdentity(path);
            ReplaceAncestor();
            return observed;
        });
        try
        {
            var action = new OperationAction(ActionKind.Purge, file, null, null, null, null, null, null, null, null, null,
                RequireFileTarget: true, ExpectedFileIdentity: expected);
            var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!, fileIdentity: query);
            if (nativeDirect)
            {
                ReplaceAncestor();
                Assert.False(SysMgr.Infra.Native.FileIdentityNative.DeleteFileIfIdentityMatches(file, expected, CancellationToken.None));
            }
            else
            {
                var reports = new List<OperationProgress>();
                await executor.ExecuteAsync(action, new CaptureOperationProgress(reports), CancellationToken.None);
                Assert.Contains(reports, report => report.Warning?.Contains("目录链接") == true);
            }
            Assert.True(linked);
            Assert.Equal("original retained", File.ReadAllText(Path.Combine(held, relative)));
        }
        finally { if (linked) Directory.Delete(source, recursive: false); }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("link")]
    public async Task HandleBoundDeletionPreservesReplacementAfterLastPathIdentityCheck(string replacement)
    {
        using var ws = new TempWorkspace();
        var file = Path.GetFullPath(ws.CreateFile("cache.log", "original"));
        var held = Path.Combine(ws.Root, "original-held.log");
        var outside = ws.CreateFile("outside.txt", "outside retained");
        var expected = new FileIdentityQuery().GetIdentity(file);
        var action = new OperationAction(ActionKind.Purge, file, null, 8, null, null, null, null, null, null, null,
            RequireFileTarget: true, ExpectedFileIdentity: expected);
        var calls = 0;
        var query = new CallbackFileIdentity(path =>
        {
            var observed = new FileIdentityQuery().GetIdentity(path);
            Assert.Equal(1, ++calls);
            File.Move(file, held);
            if (replacement == "directory") File.WriteAllText(Path.Combine(Directory.CreateDirectory(file).FullName, "important.txt"), "new content");
            else if (replacement == "link") File.CreateSymbolicLink(file, outside);
            else File.WriteAllText(file, "new content");
            return observed;
        });
        try
        {
            var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!, fileIdentity: query);
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.Equal("original", File.ReadAllText(held));
            Assert.Equal("outside retained", File.ReadAllText(outside));
            if (replacement == "directory") Assert.Equal("new content", File.ReadAllText(Path.Combine(file, "important.txt")));
            else if (replacement == "link") Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint));
            else Assert.Equal("new content", File.ReadAllText(file));
        }
        finally { if (replacement == "link" && calls > 0) File.Delete(file); }
    }

    [Fact]
    public async Task HandleBoundDeletionKeepsFileWithOpenWriterAndCanRetryAfterClose()
    {
        using var ws = new TempWorkspace();
        var file = Path.GetFullPath(ws.CreateFile("cache.log", "retained until writer closes"));
        var action = new OperationAction(ActionKind.Purge, file, null, null, null, null, null, null, null, null, null,
            RequireFileTarget: true, ExpectedFileIdentity: new FileIdentityQuery().GetIdentity(file));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        var reports = new List<OperationProgress>();
        using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            await executor.ExecuteAsync(action, new CaptureOperationProgress(reports), CancellationToken.None);
            Assert.True(File.Exists(file));
            Assert.Contains(reports, report => report.Warning?.Contains("未删除") == true);
        }
        Assert.Equal("retained until writer closes", File.ReadAllText(file));
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(file));
    }

    private sealed class CallbackFileIdentity(Func<string, string> read) : IFileIdentity
    {
        public string GetIdentity(string path) => read(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SamePathReplacementFileIsPreservedBeforeSubmissionOrExecution(bool afterSubmission)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var file = Path.GetFullPath(ws.CreateFile("local/npm-cache/_logs/debug.log", "old log"));
        var originalTime = File.GetLastWriteTimeUtc(file);
        var context = new FakeModuleContext();
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, token, locations) => kind == JunkKind.AppLogs ? CleanupService.ResolveApplicationLogTargets(local, locations, token) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.AppLogs], [])));
        Assert.NotNull(item.ExpectedFileIdentity);
        OperationAction? action = null;
        if (afterSubmission)
        {
            await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
            action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
            Assert.Equal(item.ExpectedFileIdentity, action.ExpectedFileIdentity);
            action = System.Text.Json.JsonSerializer.Deserialize<OperationAction>(System.Text.Json.JsonSerializer.Serialize(action))!;
        }
        var held = Path.Combine(ws.Root, "original-held.log");
        File.Move(file, held);
        File.WriteAllText(file, "new log");
        File.SetLastWriteTimeUtc(file, originalTime);
        Assert.Equal(item.EstimatedSizeBytes, new FileInfo(file).Length);
        Assert.NotEqual(item.ExpectedFileIdentity, new FileIdentityQuery().GetIdentity(file));
        await Assert.ThrowsAsync<IOException>(() => service.GetRemainingSizeAsync(item, CancellationToken.None));
        if (afterSubmission)
        {
            var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, processes, null!);
            var error = await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action!, null, CancellationToken.None));
            Assert.Contains("已被替换", error.Message);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None));
            Assert.Contains("已被替换", error.Message);
            Assert.Empty(context.Queue.Plans);
        }
        Assert.Equal("new log", File.ReadAllText(file));
        Assert.Equal("old log", File.ReadAllText(held));
    }

    [Theory]
    [InlineData(JunkBrowser.Chrome, false)]
    [InlineData(JunkBrowser.Chrome, true)]
    [InlineData(JunkBrowser.Firefox, false)]
    [InlineData(JunkBrowser.Firefox, true)]
    public async Task BrowserStreamMeasurementBasisSurvivesScanAndRemainingVerification(JunkBrowser browser, bool deep)
    {
        using var ws = new TempWorkspace();
        var profile = ws.CreateDirectory("profile");
        var marker = ws.CreateFile(browser == JunkBrowser.Firefox ? "profile/prefs.js" : "profile/Preferences", "keep settings");
        var file = ws.CreateFile(browser == JunkBrowser.Firefox ? "profile/cache2/data" : "profile/Cache/data", "data");
        File.WriteAllText(file + ":metadata", "stream");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), new Dictionary<JunkBrowser, string> { [browser] = profile });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([], [new(browser, [JunkKind.BrowserCache])], IncludeAlternateStreams: deep)));
        Assert.Equal(deep, item.IncludesAlternateStreams);
        Assert.Equal(deep ? 10 : 4, item.EstimatedSizeBytes);
        using (var main = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.Read)) main.SetLength(0);
        Assert.Equal(deep ? 6 : 0, await service.GetRemainingSizeAsync(item, [item], CancellationToken.None));
        Assert.Equal("stream", File.ReadAllText(file + ":metadata"));
        Assert.Equal("keep settings", File.ReadAllText(marker));
    }

    [Theory]
    [InlineData("thumbnail", 1)]
    [InlineData("thumbnail", 2)]
    [InlineData("dump", 0)]
    [InlineData("dump", 1)]
    [InlineData("dump", 2)]
    [InlineData("browser", 0)]
    [InlineData("browser", 1)]
    [InlineData("browser", 2)]
    public async Task ExplicitCleanupFilesCannotExpandIntoReplacementDirectories(string kind, int replacementStage)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var system = ws.CreateDirectory("windows");
        var browser = ws.CreateDirectory("browser");
        ws.CreateFile("browser/Default/Preferences", "keep preferences");
        var file = Path.GetFullPath(ws.CreateFile(kind switch
        {
            "thumbnail" => "local/Microsoft/Windows/Explorer/thumbcache_sample.db",
            "dump" => "windows/MEMORY.DMP",
            _ => "browser/Default/History"
        }, "original file"));
        string ReplaceWithDirectory()
        {
            File.Delete(file);
            Directory.CreateDirectory(file);
            var retained = Path.Combine(file, "important.txt");
            File.WriteAllText(retained, "new directory content");
            return retained;
        }
        var context = new FakeModuleContext();
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes,
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = browser },
            (targetKind, token) => targetKind switch
            {
                JunkKind.ThumbnailCache => CleanupService.EnumerateThumbnailTargets(local),
                JunkKind.MemoryDump => CleanupService.ResolveMemoryDumpTargets(system, local, token),
                _ => []
            });
        await service.InitializeAsync(context, CancellationToken.None);
        var scope = kind == "browser" ? new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserHistory])])
            : new JunkScope([kind == "dump" ? JunkKind.MemoryDump : JunkKind.ThumbnailCache], []);
        string? retainedPath = replacementStage == 0 ? ReplaceWithDirectory() : null;
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var items = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(scope, new BrowserScanProgress(reports.Add), CancellationToken.None)) items.Add(item);
        if (replacementStage == 0)
        {
            Assert.Empty(items);
            Assert.Equal(1, reports.Last().UnreadableCount);
        }
        else
        {
            var item = Assert.Single(items);
            Assert.True(item.RequireFileTarget);
            if (replacementStage == 1)
            {
                retainedPath = ReplaceWithDirectory();
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None));
                Assert.Empty(context.Queue.Plans);
            }
            else
            {
                await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
                var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
                Assert.True(action.RequireFileTarget);
                retainedPath = ReplaceWithDirectory();
                var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, processes, null!);
                await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            }
        }
        Assert.Equal("new directory content", File.ReadAllText(retainedPath!));
        Assert.True(Directory.Exists(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogFileReplacedByDirectoryCannotBecomeRecursiveCleanup(bool afterSubmission)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var log = Path.GetFullPath(ws.CreateFile("local/npm-cache/_logs/debug.log", "old log"));
        var context = new FakeModuleContext();
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, token, locations) => kind == JunkKind.AppLogs ? CleanupService.ResolveApplicationLogTargets(local, locations, token) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.AppLogs], [])));
        Assert.True(item.RequireFileTarget);
        OperationAction? action = null;
        if (afterSubmission)
        {
            await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
            action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
            Assert.True(action.RequireFileTarget);
            action = System.Text.Json.JsonSerializer.Deserialize<OperationAction>(System.Text.Json.JsonSerializer.Serialize(action))!;
        }
        File.Delete(log);
        Directory.CreateDirectory(log);
        var retained = Path.Combine(log, "important.txt");
        File.WriteAllText(retained, "new directory content");
        if (afterSubmission)
        {
            var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, processes, null!);
            var error = await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action!, null, CancellationToken.None));
            Assert.Contains("已变成目录", error.Message);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None));
            Assert.Contains("已变成目录", error.Message);
            Assert.Empty(context.Queue.Plans);
        }
        Assert.Equal("new directory content", File.ReadAllText(retained));
        Assert.True(Directory.Exists(log));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("excluded")]
    [InlineData("linked")]
    public async Task LogDiscoveryHonorsScopeAndKeepsOtherTargetsWhenNpmRootCannotBeRead(string mode)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var windowsLog = ws.CreateFile("local/Microsoft/Windows/Logs/application.log", "ordinary log");
        var external = ws.CreateDirectory("external");
        var retained = ws.CreateFile("external/private.log", "outside retained");
        var npm = ws.CreateDirectory("local/npm-cache");
        var alias = Path.Combine(npm, "_logs");
        new LinkManager().CreateJunction(alias, external);
        try
        {
            var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "settings.json"));
            if (mode == "invalid") await config.UpdateAsync("developerCacheLocations", new DeveloperCacheLocations(NpmLogsRoot: "relative"), CancellationToken.None);
            if (mode == "excluded") await config.UpdateAsync("app", new { ExcludePaths = alias }, CancellationToken.None);
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
                (kind, token, locations) => kind == JunkKind.AppLogs ? CleanupService.ResolveApplicationLogTargets(local, locations, token) : []);
            await service.InitializeAsync(new FakeModuleContext { Config = config }, CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var items = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppLogs], []), new BrowserScanProgress(reports.Add), CancellationToken.None)) items.Add(item);
            Assert.Equal(Path.GetFullPath(Path.GetDirectoryName(windowsLog)!), Assert.Single(items).Target);
            var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.Equal(mode == "excluded" ? 0 : 1, final.UnreadableCount);
            if (mode == "invalid") Assert.Contains("开发工具缓存位置设置", Assert.Single(final.UnreadableSamples!));
            if (mode == "linked") Assert.Contains(Path.GetFullPath(alias), Assert.Single(final.UnreadableSamples!));
            Assert.Equal("outside retained", File.ReadAllText(retained));
            Assert.Equal("ordinary log", File.ReadAllText(windowsLog));
        }
        finally { Directory.Delete(alias, recursive: false); }
    }

    [Theory]
    [InlineData(false, "node", false)]
    [InlineData(false, "NPM.EXE", false)]
    [InlineData(true, "node", false)]
    [InlineData(true, "npx.exe", false)]
    [InlineData(true, "node", true)]
    public async Task NpmLogsAreSeparateManualTargetsWithRuntimeGuards(bool custom, string image, bool separateLogs)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var npm = custom ? ws.CreateDirectory("custom npm") : ws.CreateDirectory("local/npm-cache");
        var logRoot = separateLogs ? ws.CreateDirectory("independent logs") : Directory.CreateDirectory(Path.Combine(npm, "_logs")).FullName;
        var fallbackLog = separateLogs ? ws.CreateFile("custom npm/_logs/retained.log", "keep cache root logs") : null;
        var log = Path.Combine(logRoot, "debug.log");
        File.WriteAllText(log, "diagnostic log");
        var logDirectoryNote = Path.Combine(logRoot, "notes.txt");
        File.WriteAllText(logDirectoryNote, "keep log directory notes");
        var nestedLog = Path.Combine(Directory.CreateDirectory(Path.Combine(logRoot, "project")).FullName, "nested.log");
        File.WriteAllText(nestedLog, "keep nested content");
        var cache = Path.Combine(Directory.CreateDirectory(Path.Combine(npm, "_cacache")).FullName, "data");
        File.WriteAllText(cache, "keep download cache");
        var configFile = Path.Combine(npm, ".npmrc");
        File.WriteAllText(configFile, "keep settings");
        var project = ws.CreateFile("project/package.json", "keep project");
        var defaultLog = custom ? ws.CreateFile("local/npm-cache/_logs/old.log", "keep default logs") : null;
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "settings.json"));
        if (custom) await config.UpdateAsync("developerCacheLocations", new DeveloperCacheLocations(NpmRoot: npm,
            NpmLogsRoot: separateLogs ? logRoot : null), CancellationToken.None);
        var context = new FakeModuleContext { Config = config };
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, _, locations) => kind == JunkKind.AppLogs ? CleanupService.ResolveApplicationLogTargets(local, locations) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.AppLogs], [])));
        Assert.False(item.DefaultSelected);
        Assert.Contains("诊断日志", item.Description);
        Assert.Equal(Path.GetFullPath(log), item.Target);
        Assert.Equal(new FileInfo(log).Length, item.EstimatedSizeBytes);
        processes.Processes.Add(new(1, image, null));
        await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        processes.Processes.Clear();
        await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, image, null));
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.True(File.Exists(log));
        processes.Processes.Clear();
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(log));
        Assert.Equal("keep log directory notes", File.ReadAllText(logDirectoryNote));
        Assert.Equal("keep nested content", File.ReadAllText(nestedLog));
        Assert.Equal("keep download cache", File.ReadAllText(cache));
        Assert.Equal("keep settings", File.ReadAllText(configFile));
        Assert.Equal("keep project", File.ReadAllText(project));
        if (defaultLog is not null) Assert.Equal("keep default logs", File.ReadAllText(defaultLog));
        if (fallbackLog is not null) Assert.Equal("keep cache root logs", File.ReadAllText(fallbackLog));
    }

    [Fact]
    public async Task PrefetchStaysManualEvenWithHighSafetyAndOnlyExplicitTargetIsPurged()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("windows");
        var cache = ws.CreateFile("windows/Prefetch/sample.pf", "prefetch data");
        var retained = ws.CreateFile("windows/retained.txt", "keep outside selection");
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (kind, _) => kind == JunkKind.Prefetch ? CleanupService.ResolvePrefetchTargets(root) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.Prefetch], [])));
        Assert.Equal(SafetyLevel.High, item.Verdict.Level);
        Assert.True(item.CanClean);
        Assert.True(item.MeasurementComplete);
        Assert.False(item.DefaultSelected);
        Assert.Contains("手动选择", item.Description);
        Assert.Empty(context.Queue.Plans);
        Assert.Equal("prefetch data", File.ReadAllText(cache));
        await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(cache));
        Assert.Equal("keep outside selection", File.ReadAllText(retained));
    }

    [Fact]
    public async Task VivaldiConfiguredProfilesCleanOnlyCachesAndRequireStoppedBrowser()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("vivaldi/User Data");
        var garbage = new[] { "Default/Cache/data", "Profile 2/Cache/data", "ShaderCache/data" }
            .Select(path => ws.CreateFile("vivaldi/User Data/" + path, "cached data")).ToArray();
        var retained = new[] { "Default/Preferences", "Default/Bookmarks", "Default/Login Data", "Default/Cookies",
            "Profile 2/Preferences", "Profile 2/Bookmarks", "Profile 2/Login Data", "Profile 2/Local Storage/data", "Local State" }
            .Select(path => ws.CreateFile("vivaldi/User Data/" + path, "keep user data")).ToArray();
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "settings.json"));
        await config.UpdateAsync("browserLocations", BrowserLocationSettings.Parse("Vivaldi=" + root), CancellationToken.None);
        var context = new FakeModuleContext { Config = config };
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes);
        await service.InitializeAsync(context, CancellationToken.None);
        var items = await Scan(service, new JunkScope([], [new(JunkBrowser.Vivaldi, [JunkKind.BrowserCache])]));
        Assert.Equal(3, items.Count);
        Assert.All(items, item => { Assert.Equal(JunkBrowser.Vivaldi, item.Browser); Assert.True(item.DefaultSelected); });
        Assert.Equal(garbage.Sum(file => new FileInfo(file).Length), items.Sum(item => item.EstimatedSizeBytes));
        processes.Processes.Add(new(1, "VIVALDI.EXE", null));
        await Assert.ThrowsAsync<BrowserRunningException>(() => service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        processes.Processes.Clear();
        await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        Assert.All(plan.Actions, action => Assert.Contains("vivaldi.exe", action.RequiredStoppedProcessImages!));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, "vivaldi", null));
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(plan.Actions.First(), null, CancellationToken.None));
        processes.Processes.Clear();
        foreach (var action in plan.Actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(garbage, file => Assert.False(File.Exists(file)));
        Assert.All(retained, file => Assert.Equal("keep user data", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("MSIEXEC", false)]
    [InlineData("vs_installer.exe", false)]
    [InlineData("Setup.EXE", false)]
    [InlineData("MSIEXEC.EXE", true)]
    public async Task PackageCacheRequiresExplicitSelectionAndStoppedInstallers(string image, bool oldMetadata)
    {
        using var ws = new TempWorkspace();
        var programData = ws.CreateDirectory("programData");
        var cache = ws.CreateFile("programData/Package Cache/package/installer.msi", "cached package");
        var protectedFile = ws.CreateFile("windows/Installer/system.msi", "system installer");
        var processes = new FakeProcessQuery();
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, _) => kind == JunkKind.PackageCache ? CleanupService.ResolvePackageCacheTargets(programData) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.PackageCache], [])));
        Assert.False(item.DefaultSelected);
        Assert.Contains("修复或卸载", item.Description);
        Assert.Contains("msiexec.exe", item.RequiredStoppedProcessImages!);
        if (oldMetadata) item = item with { RequiredStoppedProcessImages = null };
        processes.Processes.Add(new(1, image, null));
        await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync([item], new(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        processes.Processes.Clear();
        await service.EnqueueCleanAsync([item], new(false), null, CancellationToken.None);
        var actions = Assert.Single(context.Queue.Plans).Actions;
        Assert.All(actions, action => Assert.Contains("msiexec.exe", action.RequiredStoppedProcessImages!));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, image, null));
        foreach (var action in actions)
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.Equal("cached package", File.ReadAllText(cache));
        processes.Processes.Clear();
        foreach (var action in actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(cache));
        Assert.Equal("system installer", File.ReadAllText(protectedFile));
    }

    [Theory]
    [InlineData("WPS", false)]
    [InlineData("et.exe", false)]
    [InlineData("WPP.EXE", false)]
    [InlineData("et.exe", true)]
    public async Task WpsDocumentBackupsAreRetainedAndOtherDataRequiresExplicitStoppedApps(string image, bool oldMetadata)
    {
        using var ws = new TempWorkspace();
        var roaming = ws.CreateDirectory("roaming");
        var cacheFiles = new[] { "wps/addons", "wps/download", "office6/log", "office6/wns" }
            .Select(path => ws.CreateFile("roaming/Kingsoft/" + path + "/data", "cache")).ToArray();
        var backupFile = ws.CreateFile("roaming/Kingsoft/office6/backup/unsaved.wps", "recoverable document");
        var settings = ws.CreateFile("roaming/Kingsoft/office6/settings.ini", "settings");
        var processes = new FakeProcessQuery();
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, _) => kind == JunkKind.WpsBackup ? CleanupService.ResolveWpsTargets(roaming) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var items = await Scan(service, new JunkScope([JunkKind.WpsBackup], []));
        Assert.Equal(5, items.Count);
        Assert.All(items, item => Assert.False(item.DefaultSelected));
        var backup = Assert.Single(items.Where(item => !item.CanClean));
        Assert.Contains("恢复未保存文件", backup.Description);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync([backup], new(false), null, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync(
            [backup with { Target = backupFile, CanClean = true, Kind = JunkKind.AppCache }], new(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        var caches = items.Where(item => item.CanClean).ToArray();
        Assert.All(caches, item => Assert.Contains("wps.exe", item.RequiredStoppedProcessImages!));
        if (oldMetadata) caches = caches.Select(item => item with { RequiredStoppedProcessImages = null }).ToArray();
        processes.Processes.Add(new(1, image, null));
        await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync(caches, new(false), null, CancellationToken.None));
        processes.Processes.Clear();
        await service.EnqueueCleanAsync(caches, new(false), null, CancellationToken.None);
        var actions = Assert.Single(context.Queue.Plans).Actions;
        Assert.All(actions, action => Assert.Contains("wps.exe", action.RequiredStoppedProcessImages!));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, image, null));
        foreach (var action in actions)
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.All(cacheFiles, file => Assert.True(File.Exists(file)));
        processes.Processes.Clear();
        foreach (var action in actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(cacheFiles, file => Assert.False(File.Exists(file)));
        Assert.Equal("recoverable document", File.ReadAllText(backupFile));
        Assert.Equal("settings", File.ReadAllText(settings));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExcludedBrowserRootOrCacheLinkDoesNotProduceFalseReadFailures(bool firefox, bool wholeRoot)
    {
        using var ws = new TempWorkspace();
        var browser = firefox ? JunkBrowser.Firefox : JunkBrowser.Chrome;
        var root = ws.CreateDirectory("browser");
        var external = ws.CreateDirectory("external");
        var cacheName = firefox ? "cache2" : "Cache";
        var marker = firefox ? "prefs.js" : "Preferences";
        var link = wholeRoot ? Path.Combine(ws.Root, "excluded-browser") : Path.Combine(root, cacheName);
        var retained = ws.CreateFile(wholeRoot ? "external/" + cacheName + "/data" : "external/data", "retained");
        File.WriteAllText(Path.Combine(wholeRoot ? external : root, marker), "profile");
        new LinkManager().CreateJunction(link, external);
        try
        {
            var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "settings.json"));
            await config.UpdateAsync("app", new { ExcludePaths = link }, CancellationToken.None);
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [browser] = wholeRoot ? link : root });
            await service.InitializeAsync(new FakeModuleContext { Config = config }, CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var found = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(browser, [JunkKind.BrowserCache])]),
                new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
            Assert.Empty(found);
            Assert.Equal(0, reports.Last().UnreadableCount);
            Assert.Equal("retained", File.ReadAllText(retained));
        }
        finally { Directory.Delete(link, recursive: false); }
    }

    [Theory]
    [InlineData("ini")]
    [InlineData("group")]
    [InlineData("profile")]
    public async Task FirefoxDiscoveryDoesNotReadExcludedConfigurationOrProfile(string mode)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        ws.CreateFile("browser/Profiles/default/prefs.js", "profile");
        var cache = ws.CreateFile("browser/Profiles/default/cache2/data", "cache");
        var ini = ws.CreateFile("browser/profiles.ini", mode == "ini" ? "[ProfileBroken\ninvalid" :
            "[Profile0]\nIsRelative=1\nPath=Profiles/default\nStoreID=groupA\n"
            + (mode == "profile" ? "[Profile1]\nIsRelative=1\nPath=Profiles/excluded\n" : ""));
        var database = ws.CreateFile("browser/Profile Groups/groupA.sqlite", "corrupt");
        var link = Path.Combine(root, "Profiles", "excluded");
        if (mode == "profile") new LinkManager().CreateJunction(link, ws.CreateDirectory("external"));
        try
        {
            var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "settings.json"));
            var excluded = mode switch { "ini" => ini, "group" => database, _ => link + Environment.NewLine + database };
            await config.UpdateAsync("app", new { ExcludePaths = excluded }, CancellationToken.None);
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
            await service.InitializeAsync(new FakeModuleContext { Config = config }, CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var found = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserCache])]),
                new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
            Assert.Equal(Path.GetFullPath(Path.GetDirectoryName(cache)!), Assert.Single(found).Target);
            Assert.Equal(0, reports.Last().UnreadableCount);
            Assert.Equal("corrupt", File.ReadAllText(database));
        }
        finally { if (mode == "profile") Directory.Delete(link, recursive: false); }
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("wal")]
    [InlineData("invalid-row")]
    [InlineData("corrupt")]
    [InlineData("locked")]
    public async Task FirefoxProfileGroupsFindAdditionalProfilesAndReportUnreadableStores(string mode)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        ws.CreateFile("browser/Profiles/default/prefs.js", "settings");
        ws.CreateFile("browser/Profiles/default/cache2/data", "cache");
        ws.CreateFile("external/prefs.js", "settings");
        var externalCache = ws.CreateFile("external/cache2/data", "more cache");
        var bookmarks = ws.CreateFile("external/places.sqlite", "bookmarks");
        ws.CreateFile("browser/profiles.ini", "[Profile0]\nIsRelative=1\nPath=Profiles/default\nStoreID=groupA");
        var database = Path.Combine(ws.CreateDirectory("browser/Profile Groups"), "groupA.sqlite");
        FirefoxHistoryInspectorTests.Fixture? fixture = null;
        try
        {
            if (mode == "corrupt") File.WriteAllText(database, "not a database");
            else
            {
                fixture = new FirefoxHistoryInspectorTests.Fixture(database);
                if (mode == "wal") fixture.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
                fixture.Execute("CREATE TABLE Profiles(id INTEGER PRIMARY KEY,path TEXT NOT NULL);"
                    + "INSERT INTO Profiles VALUES(1,'Profiles/default'),(2,'../external'),(3,'../external');"
                    + (mode == "invalid-row" ? "INSERT INTO Profiles VALUES(4,'../missing');" : ""));
                if (mode == "locked") fixture.Execute("BEGIN EXCLUSIVE;");
            }
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var found = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserCache])]),
                new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
            Assert.Equal(mode is "corrupt" or "locked" ? 1 : 2, found.Count);
            Assert.Equal(mode is "corrupt" or "invalid-row" or "locked" ? 1 : 0, reports.Last().UnreadableCount);
            if (mode is not ("corrupt" or "locked")) Assert.Contains(found, item => item.Target == Path.GetFullPath(Path.GetDirectoryName(externalCache)!));
            if (mode == "locked")
            {
                fixture!.Execute("ROLLBACK;");
                var retried = await Scan(service, new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserCache])]));
                Assert.Equal(2, retried.Count);
            }
            Assert.Equal("bookmarks", File.ReadAllText(bookmarks));
            Assert.True(File.Exists(database));
        }
        finally { fixture?.Dispose(); }
    }

    [Fact]
    public async Task RegisteredNonDefaultRelativeFirefoxProfileIsFoundWithoutBorrowingSystemCache()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var profile = ws.CreateDirectory("browser/Custom Profiles/work");
        ws.CreateFile("browser/Custom Profiles/work/prefs.js", "personal settings");
        ws.CreateFile("browser/Custom Profiles/work/cache2/data", "cache");
        ws.CreateFile("browser/Custom Profiles/work/places.sqlite", "bookmarks");
        ws.CreateFile("browser/profiles.ini", "[Profile0]\nIsRelative=1\nPath=Custom Profiles/work");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var found = await Scan(service, new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserCache])]));
        Assert.Equal(Path.GetFullPath(Path.Combine(profile, "cache2")), Assert.Single(found).Target);
        Assert.Equal(5, found[0].EstimatedSizeBytes);
        Assert.Equal("bookmarks", File.ReadAllText(Path.Combine(profile, "places.sqlite")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredExternalFirefoxProfileIsScannedOnceAndCacheCleanupPreservesPersonalData(bool damagedSection)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var profile = ws.CreateDirectory("external-profile");
        var retained = new[] { "prefs.js", "places.sqlite", "key4.db", "cert9.db", "logins.json" }
            .Select(name => ws.CreateFile("external-profile/" + name, "personal data")).ToArray();
        var cache = ws.CreateFile("external-profile/cache2/data", "cache");
        var ini = ws.CreateFile("browser/profiles.ini", $"[Profile0]\nName=External\nIsRelative=0\nPath={profile}\n"
            + (damagedSection ? "[ProfileBroken\nPath=not-a-valid-profile\n" : "")
            + $"[Profile1]\nIsRelative=0\nPath={profile}{Path.DirectorySeparatorChar}\n");
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
        await service.InitializeAsync(context, CancellationToken.None);
        var items = new List<JunkItem>();
        var reports = new List<SysMgr.Modules.ScanProgress>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserCache, JunkKind.BrowserHistory])]),
            new CaptureScanProgress(reports), CancellationToken.None)) items.Add(item);
        Assert.Equal(damagedSection ? 1 : 0, reports.Last().UnreadableCount);
        Assert.Equal(2, items.Count);
        var cacheItem = Assert.Single(items.Where(item => item.Kind == JunkKind.BrowserCache));
        Assert.Equal(Path.Combine(profile, "cache2"), cacheItem.Target);
        Assert.Equal(5, cacheItem.EstimatedSizeBytes);
        Assert.False(Assert.Single(items.Where(item => item.Kind == JunkKind.BrowserHistory)).CanClean);
        await service.EnqueueCleanAsync([cacheItem], new CleanOptions(false), null, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        foreach (var action in Assert.Single(context.Queue.Plans).Actions)
            await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(cache));
        Assert.All(retained, file => Assert.Equal("personal data", File.ReadAllText(file)));
        Assert.True(File.Exists(ini));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomNuGetLocationsReplaceDefaultsAndInvalidConfigurationSkipsToolCaches(bool invalid)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var profile = ws.CreateDirectory("profile");
        var roots = new[] { ws.CreateDirectory("custom/packages"), ws.CreateDirectory("custom/http"), ws.CreateDirectory("custom/plugins") };
        var garbage = roots.Select(root => { var file = Path.Combine(root, "artifact"); File.WriteAllText(file, "cache"); return file; }).ToArray();
        var ordinary = ws.CreateFile("ordinary/data", "ordinary cache");
        var kept = new[] { "profile/.nuget/packages/default", "local/NuGet/v3-cache/default", "local/NuGet/plugins-cache/default", "custom/NuGet.Config" }
            .Select(path => ws.CreateFile(path, "keep user content")).ToArray();
        var config = new StubConfig();
        await config.UpdateAsync("developerCacheLocations", new DeveloperCacheLocations(NuGetPackagesRoot: roots[0],
            NuGetHttpRoot: invalid ? "relative" : roots[1], NuGetPluginsRoot: roots[2]), CancellationToken.None);
        var context = new FakeModuleContext { Config = config };
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (kind, _, locations) => kind == JunkKind.NuGetCache ? CleanupService.ResolveNuGetCacheTargets(local, profile, locations)
                : [new(Path.GetDirectoryName(ordinary)!, "ordinary cache")]);
        await service.InitializeAsync(context, CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var found = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.NuGetCache, JunkKind.AppCache], []),
            new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
        Assert.Equal(invalid ? 1 : 4, found.Count);
        Assert.Equal(invalid ? 1 : 0, reports.Last().UnreadableCount);
        if (!invalid)
        {
            Assert.All(found.Where(item => item.Kind == JunkKind.NuGetCache), item =>
            { Assert.Contains("自定义位置", item.Description); Assert.False(item.DefaultSelected); });
            await service.EnqueueCleanAsync(found, new CleanOptions(false), null, CancellationToken.None);
            var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
            foreach (var action in Assert.Single(context.Queue.Plans).Actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
            Assert.All(garbage, file => Assert.False(File.Exists(file)));
        }
        else Assert.All(garbage, file => Assert.True(File.Exists(file)));
        Assert.All(kept, file => Assert.Equal("keep user content", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("dotnet", false)]
    [InlineData("NUGET.EXE", false)]
    [InlineData("MSBuild.exe", false)]
    [InlineData("devenv.exe", false)]
    [InlineData("dotnet", true)]
    [InlineData("NUGET.EXE", true)]
    [InlineData("MSBuild.exe", true)]
    [InlineData("devenv.exe", true)]
    public async Task NuGetCacheRulesCoverHttpAndPluginsAndPreserveConfiguration(string image, bool oldMetadata)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var profile = ws.CreateDirectory("profile");
        var garbage = new[] { "profile/.nuget/packages/sample/1.0/lib/package.dll", "local/NuGet/Cache/package.nupkg",
            "local/NuGet/v3-cache/source/list.dat", "local/NuGet/plugins-cache/plugin/cache.dat" }
            .Select(path => ws.CreateFile(path, "cached package")).ToArray();
        var protectedFiles = new[] { "profile/.nuget/NuGet/NuGet.Config", "local/NuGet/Config/source.config",
            "profile/project/packages.config", "profile/project/packages/local/package.dll" }
            .Select(path => ws.CreateFile(path, "keep user data")).ToArray();
        var processes = new FakeProcessQuery();
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, _) => kind == JunkKind.NuGetCache ? CleanupService.ResolveNuGetCacheTargets(local, profile) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var items = await Scan(service, new JunkScope([JunkKind.NuGetCache], []));
        Assert.Equal(4, items.Count);
        Assert.Equal(garbage.Sum(file => new FileInfo(file).Length), items.Sum(item => item.EstimatedSizeBytes));
        Assert.All(items, item => { Assert.False(item.DefaultSelected); Assert.True(item.MeasurementComplete); Assert.Contains("离线", item.Description); });
        if (oldMetadata) items = items.Select(item => item with { RequiredStoppedProcessImages = null }).ToList();
        processes.Processes.Add(new(1, image, null));
        await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        processes.Processes.Clear();
        await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        Assert.All(plan.Actions, action => Assert.Contains("dotnet.exe", action.RequiredStoppedProcessImages!));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, image, null));
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(plan.Actions.First(), null, CancellationToken.None));
        Assert.All(garbage, file => Assert.True(File.Exists(file)));
        processes.Processes.Clear();
        foreach (var action in plan.Actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(garbage, file => Assert.False(File.Exists(file)));
        Assert.All(protectedFiles, file => Assert.Equal("keep user data", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserMeasurementReportsProgressAndCancellationDoesNotEmitCompletion(bool cancel)
    {
        using var ws = new TempWorkspace();
        using var cancellation = new CancellationTokenSource();
        var browser = ws.CreateDirectory("browser");
        var preferences = ws.CreateFile("browser/Preferences", "keep settings");
        for (var i = 0; i < 64; i++) ws.CreateFile("browser/Cache/" + i, "data");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = browser });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var results = new List<JunkItem>();
        var progress = new BrowserScanProgress(report =>
        {
            reports.Add(report);
            if (cancel && report.Phase == SysMgr.Modules.ScanPhase.Sizing && report.ExaminedCount > 0) cancellation.Cancel();
        });
        async Task ScanAsync()
        {
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserCache])]),
                progress, cancellation.Token)) results.Add(item);
        }
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(ScanAsync);
            Assert.Empty(results);
            Assert.DoesNotContain(reports, report => report.Phase == SysMgr.Modules.ScanPhase.Done);
        }
        else
        {
            await ScanAsync();
            Assert.Equal(256, Assert.Single(results).EstimatedSizeBytes);
            Assert.Contains(reports, report => report.Phase == SysMgr.Modules.ScanPhase.Sizing
                && report.ExaminedCount == 64 && report.EstimatedFreeBytes == 256 && report.ScannedCount == 0);
            Assert.Equal(SysMgr.Modules.ScanPhase.Done, reports.Last().Phase);
        }
        Assert.Contains(reports, report => report.Phase == SysMgr.Modules.ScanPhase.Sizing && report.ExaminedCount > 0);
        Assert.Equal(64, Directory.GetFiles(Path.Combine(browser, "Cache")).Length);
        Assert.Equal("keep settings", File.ReadAllText(preferences));
    }

    private sealed class BrowserScanProgress(Action<SysMgr.Modules.ScanProgress> report) : IProgress<SysMgr.Modules.ScanProgress>
    {
        public void Report(SysMgr.Modules.ScanProgress value) => report(value);
    }

    [Fact]
    public async Task LargeCacheMeasurementReportsExaminedFilesBeforeResultIsEmitted()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("cache");
        for (var i = 0; i < 64; i++) ws.CreateFile("cache/" + i, "data");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _, _) => [new(root, "cache sample")]);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppCache], []), new CaptureScanProgress(reports), CancellationToken.None))
        {
            Assert.Equal(256, item.EstimatedSizeBytes);
            var sizing = reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Sizing).ToArray();
            Assert.NotEmpty(sizing);
            Assert.Equal(64, sizing.Last().ExaminedCount);
            Assert.Equal(256, sizing.Last().EstimatedFreeBytes);
            Assert.All(sizing, report => Assert.Equal(0, report.ScannedCount));
        }
        Assert.Equal(1, reports.Last().ScannedCount);
    }

    [Fact]
    public async Task DeveloperCacheFixtureMatchesExpectedDetectionAndPreservesNeighborData()
    {
        using var ws = new TempWorkspace();
        var garbage = new[] { "pip/http/data", "pip/http-v2/data", "pip/wheels/data", "npm/_cacache/data", "npm/_npx/data" }
            .Select(path => ws.CreateFile(path, "cached artifact")).ToArray();
        var protectedFiles = new[] { "pip/pip.ini", "pip/selfcheck/state", "npm/.npmrc", "npm/_logs/history", "project/.venv/package.py", "project/package.json" }
            .Select(path => ws.CreateFile(path, "keep user content")).ToArray();
        var config = new StubConfig();
        await config.UpdateAsync("developerCacheLocations", new DeveloperCacheLocations(Path.Combine(ws.Root, "pip"), Path.Combine(ws.Root, "npm")), CancellationToken.None);
        var context = new FakeModuleContext { Config = config };
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (_, _, locations) => CleanupService.ResolveApplicationCacheTargets(Path.Combine(ws.Root, "local"), Path.Combine(ws.Root, "roaming"), locations));
        await service.InitializeAsync(context, CancellationToken.None);
        var found = await Scan(service, new JunkScope([JunkKind.AppCache], []));
        Assert.Equal(5, found.Count);
        Assert.Equal(garbage.Sum(file => new FileInfo(file).Length), found.Sum(item => item.EstimatedSizeBytes));
        Assert.Equal(garbage.Select(Path.GetDirectoryName).OrderBy(path => path), found.Select(item => item.Target).OrderBy(path => path));
        Assert.All(found, item => { Assert.True(item.MeasurementComplete); Assert.False(item.DefaultSelected); });
        await service.EnqueueCleanAsync(found, new CleanOptions(false), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!, cleanupConfig: config);
        foreach (var action in plan.Actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(garbage, file => Assert.False(File.Exists(file)));
        Assert.All(protectedFiles, file => Assert.Equal("keep user content", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData(@"C:\")]
    [InlineData(@"\\server\share\")]
    public async Task InvalidSavedBrowserLocationDoesNotFallBackAndOtherBrowserStillScans(string invalidPath)
    {
        using var ws = new TempWorkspace();
        var chrome = ws.CreateDirectory("chrome");
        var edge = ws.CreateDirectory("edge");
        ws.CreateFile("chrome/Preferences", "{}");
        ws.CreateFile("edge/Preferences", "{}");
        var kept = ws.CreateFile("chrome/Cache/data", "keep fallback");
        ws.CreateFile("edge/Cache/data", "edge cache");
        var config = new StubConfig();
        Assert.Throws<ArgumentException>(() => BrowserLocationSettings.Parse("Chrome=" + invalidPath));
        Assert.Throws<ArgumentException>(() => new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = invalidPath }));
        await config.UpdateAsync("browserLocations", new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = invalidPath }, CancellationToken.None);
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = chrome, [JunkBrowser.Edge] = edge });
        await service.InitializeAsync(new FakeModuleContext { Config = config }, CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var found = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([], [
            new(JunkBrowser.Chrome, [JunkKind.BrowserCache]), new(JunkBrowser.Edge, [JunkKind.BrowserCache])]),
            new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
        Assert.Equal(JunkBrowser.Edge, Assert.Single(found).Browser);
        var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
        Assert.Equal(1, final.UnreadableCount);
        Assert.Contains("Chrome 位置设置", Assert.Single(final.UnreadableSamples!));
        Assert.Equal("keep fallback", File.ReadAllText(kept));
    }

    [Theory]
    [InlineData("inside")]
    [InlineData("ancestor")]
    [InlineData("prefix-sibling")]
    [InlineData("already-covered")]
    public async Task ExecutionRechecksProtectionAddedAfterPlanPreparation(string mode)
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var kept = ws.CreateFile("cache/keep/data", "keep");
        var garbage = ws.CreateFile("cache/garbage", "delete");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        if (mode == "already-covered") await config.UpdateAsync("app", new { ExcludePaths = Path.GetDirectoryName(kept) }, CancellationToken.None);
        var context = new FakeModuleContext { Config = config };
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _) => [new CleanupService.ScanTarget(cache, "sample cache")]);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.Temp], [])));
        await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
        var newlyProtected = mode == "ancestor" ? ws.Root : mode == "prefix-sibling" ? cache + "-other" : kept;
        await config.UpdateAsync("app", new { ExcludePaths = newlyProtected }, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(),
            null!, new FakeProcessQuery(), null!, cleanupConfig: config);
        if (mode is "inside" or "ancestor")
        {
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.Equal("delete", File.ReadAllText(garbage));
            Assert.Equal("keep", File.ReadAllText(kept));
        }
        else
        {
            await executor.ExecuteAsync(action, null, CancellationToken.None);
            Assert.False(File.Exists(garbage));
            if (mode == "already-covered") Assert.Equal("keep", File.ReadAllText(kept));
        }
    }

    [Theory]
    [InlineData("inside")]
    [InlineData("ancestor")]
    [InlineData("prefix-sibling")]
    public async Task NewRelevantExclusionDuringPreviewRequiresRescanBeforeSubmission(string mode)
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var file = ws.CreateFile("cache/data", "cache content");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        var context = new FakeModuleContext { Config = config };
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _) => [new CleanupService.ScanTarget(cache, "sample cache")]);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.Temp], [])));
        var newlyProtected = mode == "inside" ? file : mode == "ancestor" ? ws.Root : cache + "-other";
        context.TrustStub.PreviewHandler = async (_, token) =>
        {
            await config.UpdateAsync("app", new { ExcludePaths = newlyProtected }, token);
            return new SysMgr.Core.Trust.PreviewResult(true, [], null);
        };
        if (mode == "prefix-sibling")
        {
            await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
            Assert.Single(context.Queue.Plans);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync(
                [item], new CleanOptions(false), null, CancellationToken.None));
            Assert.Contains("重新扫描并预演", error.Message);
            Assert.Empty(context.Queue.Plans);
        }
        Assert.Single(context.TrustStub.PreviewPlans);
        Assert.Equal("cache content", File.ReadAllText(file));
    }

    [Fact]
    public async Task AsyncPreflightCannotChangeSubmittedTargetsExclusionsOrProcessGuards()
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var keep = ws.CreateFile("cache/keep", "keep");
        var garbage = ws.CreateFile("cache/garbage", "delete");
        var outside = ws.CreateFile("outside", "outside content");
        var exclusions = new List<string> { keep };
        var guards = new List<string> { "editor.exe" };
        var original = new JunkItem(Guid.NewGuid(), JunkKind.AppCache, null, cache,
            new SafetyVerdict(SafetyLevel.High, "test", []), 6, false, "sample",
            ScanExcludedPaths: exclusions, RequiredStoppedProcessImages: guards);
        var items = new List<JunkItem> { original };
        var processes = new MutatingProcessQuery(() =>
        {
            exclusions.Clear();
            guards.Clear();
            items.Clear();
            items.Add(original with { Target = outside });
        });
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes);
        await service.InitializeAsync(context, CancellationToken.None);
        await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
        Assert.Equal(cache, action.Target);
        Assert.Contains(keep, action.ExcludedPaths!);
        Assert.Contains("editor.exe", action.RequiredStoppedProcessImages!);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(garbage));
        Assert.Equal("keep", File.ReadAllText(keep));
        Assert.Equal("outside content", File.ReadAllText(outside));
    }

    private sealed class MutatingProcessQuery(Action mutate) : IProcessQuery
    {
        public IReadOnlyCollection<ProcessInfo> Enumerate() { mutate(); return []; }
        public void Kill(int processId, bool entireProcessTree) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewDescribesStreamMeasurementWithoutChangingPurgeScope(bool deep)
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var file = ws.CreateFile("cache/data", "data");
        File.WriteAllBytes(file + ":metadata", new byte[512]);
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _) => [new CleanupService.ScanTarget(cache, "isolated cache")]);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.Temp], [], deep)));
        await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(ActionKind.Purge, action.Kind);
        Assert.Equal(cache, action.Target);
        Assert.Equal(deep ? 516 : 4, action.SizeBytes);
        Assert.Contains(deep ? "文件逻辑大小（含备用流）" : "文件主数据大小（不含备用流）", plan.Description);
        Assert.Contains("不等同实际释放的磁盘空间", plan.Description);
        Assert.Equal("data", File.ReadAllText(file));
    }

    [Fact]
    public async Task CleanupDetectsStreamOnlyContentAndVerifiesRemainingWithSameSizeBasis()
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var file = ws.CreateFile("cache/data", "");
        File.WriteAllBytes(file + ":metadata", new byte[512]);
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _) => [new CleanupService.ScanTarget(cache, "isolated cache")]);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        Assert.Empty(await Scan(service, new JunkScope([JunkKind.Temp], [])));
        var item = Assert.Single(await Scan(service, new JunkScope([JunkKind.Temp], [], IncludeAlternateStreams: true)));
        Assert.True(item.IncludesAlternateStreams);
        Assert.Equal(0, await service.GetRemainingSizeAsync(item with { IncludesAlternateStreams = false }, CancellationToken.None));
        Assert.Equal(512, item.EstimatedSizeBytes);
        Assert.True(item.MeasurementComplete);
        Assert.Equal(512, await service.GetRemainingSizeAsync(item, CancellationToken.None));
        File.WriteAllBytes(file + ":metadata", new byte[128]);
        Assert.Equal(128, await service.GetRemainingSizeAsync(item, CancellationToken.None));
        File.Delete(file);
        Assert.Equal(0, await service.GetRemainingSizeAsync(item, CancellationToken.None));
    }

    [Fact]
    public async Task SavedDeveloperCacheRootsDriveScanAndCanReturnToDefaults()
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var roaming = ws.CreateDirectory("roaming");
        var pip = ws.CreateDirectory("custom pip");
        var npm = ws.CreateDirectory("custom npm");
        var cacheFiles = new[] { "custom pip/http/data", "custom pip/http-v2/data", "custom pip/wheels/data", "custom npm/_cacache/data", "custom npm/_npx/tool/data" }
            .Select(path => ws.CreateFile(path, "cache")).ToArray();
        var defaults = new[] { "local/pip/Cache/http/data", "local/npm-cache/_cacache/data" }.Select(path => ws.CreateFile(path, "keep")).ToArray();
        var project = ws.CreateFile("custom npm/project/package.json", "project");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        await config.UpdateAsync("developerCacheLocations", new DeveloperCacheLocations(" " + pip + "\\ ", npm), CancellationToken.None);
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (kind, _, locations) => kind == JunkKind.AppCache ? CleanupService.ResolveApplicationCacheTargets(local, roaming, locations) : []);
        var context = new FakeModuleContext { Config = config };
        await service.InitializeAsync(context, CancellationToken.None);
        var found = await Scan(service, new JunkScope([JunkKind.AppCache], []));
        Assert.Equal(5, found.Count);
        Assert.All(found, item => { Assert.False(item.DefaultSelected); Assert.NotEmpty(item.RequiredStoppedProcessImages!); });
        Assert.Equal(25, found.Sum(item => item.EstimatedSizeBytes));
        Assert.All(found, item => Assert.False(item.Target.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
        await service.EnqueueCleanAsync(found, new CleanOptions(false), null, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        foreach (var action in Assert.Single(context.Queue.Plans).Actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(cacheFiles, file => Assert.False(File.Exists(file)));
        Assert.All(defaults, file => Assert.Equal("keep", File.ReadAllText(file)));
        Assert.Equal("project", File.ReadAllText(project));
        await config.UpdateAsync("developerCacheLocations", new DeveloperCacheLocations(), CancellationToken.None);
        var defaultFound = await Scan(service, new JunkScope([JunkKind.AppCache], []));
        Assert.Equal(2, defaultFound.Count);
        Assert.All(defaultFound, item => Assert.StartsWith(local, item.Target));
    }

    [Theory]
    [InlineData("relative", "绝对路径")]
    [InlineData(@"C:\", "根目录")]
    [InlineData(@"\\server\share\", "根目录")]
    public async Task InvalidSavedDeveloperCacheLocationProducesCoverageWarning(string path, string expectedReason)
    {
        using var ws = new TempWorkspace();
        var readable = ws.CreateFile("readable/data", "ordinary cache");
        var fallback = ws.CreateFile("default-tool-cache/data", "keep fallback cache");
        var config = new StubConfig();
        await config.UpdateAsync("developerCacheLocations", new DeveloperCacheLocations(path), CancellationToken.None);
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _, _) => [new(Path.GetDirectoryName(readable)!, "readable sample"),
                new(Path.GetDirectoryName(fallback)!, "tool fallback", UsesDeveloperCacheLocations: true)]);
        await service.InitializeAsync(new FakeModuleContext { Config = config }, CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var found = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppCache], []), new CaptureScanProgress(reports), CancellationToken.None))
            found.Add(item);
        Assert.True(Assert.Single(found).MeasurementComplete);
        Assert.Equal("ordinary cache", File.ReadAllText(readable));
        Assert.Equal("keep fallback cache", File.ReadAllText(fallback));
        var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
        Assert.Equal(1, final.UnreadableCount);
        Assert.Contains(expectedReason, Assert.Single(final.UnreadableSamples!));
        reports.Clear();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([], []), new CaptureScanProgress(reports), CancellationToken.None))
            Assert.Fail("No sample targets expected");
        Assert.Equal(0, Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done)).UnreadableCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableDeveloperConfigurationKeepsOtherCacheScanAvailable(bool malformed)
    {
        using var ws = new TempWorkspace();
        var readable = ws.CreateFile("readable/data", "cache");
        var fallback = ws.CreateFile("fallback/data", "keep");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _, _) => [new(Path.GetDirectoryName(readable)!, "ordinary"),
                new(Path.GetDirectoryName(fallback)!, "tool", UsesDeveloperCacheLocations: true)]);
        await service.InitializeAsync(new FakeModuleContext { Config = new FailedDeveloperConfig(malformed) }, CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var items = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppCache], []), new CaptureScanProgress(reports), CancellationToken.None))
            items.Add(item);
        Assert.Equal(Path.GetDirectoryName(readable), Assert.Single(items).Target);
        var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
        Assert.Equal(1, final.UnreadableCount);
        Assert.Contains("开发工具缓存位置设置", Assert.Single(final.UnreadableSamples!));
        Assert.Equal("keep", File.ReadAllText(fallback));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserConfigurationReadFailureDoesNotStopSystemCacheScan(bool malformed)
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateFile("cache/data", "ordinary cache");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _) => [new(Path.GetDirectoryName(cache)!, "ordinary")]);
        await service.InitializeAsync(new FakeModuleContext { Config = new FailedDeveloperConfig(malformed, "browserLocations") }, CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var found = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppCache], [new(JunkBrowser.Chrome, [JunkKind.BrowserCache])]),
            new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
        Assert.Equal(Path.GetDirectoryName(cache), Assert.Single(found).Target);
        var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
        Assert.Equal(1, final.UnreadableCount);
        Assert.Contains("浏览器位置设置", Assert.Single(final.UnreadableSamples!));
        Assert.Equal("ordinary cache", File.ReadAllText(cache));
    }

    private sealed class FailedDeveloperConfig(bool malformed, string failedSection = "developerCacheLocations") : SysMgr.Core.Config.IConfigStore
    {
        public Task<T?> GetAsync<T>(string sectionKey, CancellationToken ct) => sectionKey == failedSection
            ? Task.FromException<T?>(malformed ? new System.Text.Json.JsonException("malformed sample") : new IOException("unreadable sample"))
            : Task.FromResult<T?>(default);
        public Task UpdateAsync<T>(string sectionKey, T value, CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAsync(string sectionKey, CancellationToken ct) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("EXCEL", false)]
    [InlineData("MSOSYNC.EXE", false)]
    [InlineData("OneDrive", true)]
    [InlineData("WINWORD.EXE", true)]
    public async Task OfficeCacheRequiresExplicitSelectionAndStoppedAppsWithoutIncludingRecoveryData(string image, bool oldMetadata)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var cacheFiles = new[] { "local/Microsoft/Office/16.0/OfficeFileCache/data", "local/Microsoft/Office/SolutionPackages/package" }
            .Select(path => ws.CreateFile(path, "cache")).ToArray();
        var protectedFiles = new[] { "local/Microsoft/Office/16.0/Document Recovery/unsaved", "local/Microsoft/Office/16bad/OfficeFileCache/data", "local/Microsoft/Office/Templates/document.dotx" }
            .Select(path => ws.CreateFile(path, "keep")).ToArray();
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, token) => kind == JunkKind.OfficeCache ? CleanupService.EnumerateOfficeCacheTargets(local, token) : []);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var items = await Scan(service, new JunkScope([JunkKind.OfficeCache], []));
        Assert.Equal(2, items.Count);
        Assert.All(items, item => Assert.False(item.DefaultSelected));
        Assert.All(items, item => Assert.Contains("EXCEL.EXE", item.RequiredStoppedProcessImages!));
        Assert.Contains(items, item => item.Description.Contains("关闭进程不代表已同步"));
        if (oldMetadata) items = items.Select(item => item with { RequiredStoppedProcessImages = null }).ToList();
        processes.Processes.Add(new(1, image, null));
        await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        processes.Processes.Clear();
        await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
        var actions = Assert.Single(context.Queue.Plans).Actions;
        Assert.All(actions, action => Assert.Contains("EXCEL.EXE", action.RequiredStoppedProcessImages!));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, image, null));
        foreach (var action in actions)
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.All(cacheFiles, file => Assert.True(File.Exists(file)));
        processes.Processes.Clear();
        foreach (var action in actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(cacheFiles, file => Assert.False(File.Exists(file)));
        Assert.All(protectedFiles, file => Assert.Equal("keep", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingCleanupPartitionsChildAndPreservesEveryRetainedPath(bool childFirst)
    {
        using var ws = new TempWorkspace();
        var parent = ws.CreateDirectory("cache");
        var child = Path.GetFullPath(ws.CreateDirectory("cache/child"));
        var parentGarbage = ws.CreateFile("cache/data", "1234");
        var childGarbage = ws.CreateFile("cache/child/data", "12345");
        var retained = ws.CreateFile("cache/child/keep", "keep");
        var sibling = ws.CreateFile("cache-other/keep", "sibling");
        var parentItem = new JunkItem(Guid.NewGuid(), JunkKind.AppCache, null, parent,
            new SafetyVerdict(SafetyLevel.High, "test", []), 1000, true, "parent", ScanExcludedPaths: [retained]);
        var childItem = parentItem with { ItemId = Guid.NewGuid(), Target = child,
            EstimatedSizeBytes = 100, ScanExcludedPaths = [], RequiredStoppedProcessImages = ["child.exe"] };
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        JunkItem[] batch = childFirst ? [childItem, parentItem] : [parentItem, childItem];
        Assert.Equal(4L, await service.GetRemainingSizeAsync(parentItem, batch, CancellationToken.None));
        Assert.Equal(5L, await service.GetRemainingSizeAsync(childItem, batch, CancellationToken.None));
        await service.EnqueueCleanAsync(batch,
            new CleanOptions(false), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        Assert.Equal(2, plan.Actions.Count);
        var parentAction = Assert.Single(plan.Actions.Where(action => action.Target == parent));
        var childAction = Assert.Single(plan.Actions.Where(action => action.Target == child));
        Assert.Contains(child, parentAction.ExcludedPaths!);
        Assert.Contains(retained, parentAction.ExcludedPaths!);
        Assert.Contains(retained, childAction.ExcludedPaths!);
        Assert.Contains("child.exe", childAction.RequiredStoppedProcessImages!);
        Assert.Equal(4L, parentAction.SizeBytes);
        Assert.Equal(5L, childAction.SizeBytes);
        Assert.Contains("9 字节", plan.Description);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        foreach (var action in plan.Actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(parentGarbage));
        Assert.False(File.Exists(childGarbage));
        Assert.Equal("keep", File.ReadAllText(retained));
        Assert.Equal("sibling", File.ReadAllText(sibling));
        Assert.Equal(0L, await service.GetRemainingSizeAsync(parentItem, batch, CancellationToken.None));
        Assert.Equal(0L, await service.GetRemainingSizeAsync(childItem, batch, CancellationToken.None));
    }

    [Fact]
    public async Task IncompleteCleanupMeasurementRemainsUnknownInPreview()
    {
        using var ws = new TempWorkspace();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var item = new JunkItem(Guid.NewGuid(), JunkKind.AppCache, null, ws.CreateDirectory("cache"),
            new SafetyVerdict(SafetyLevel.High, "test", []), 100, false, "partial", MeasurementComplete: false);
        await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        Assert.Null(Assert.Single(plan.Actions).SizeBytes);
        Assert.Contains("1 个目标大小未能完整确认", plan.Description);
        Assert.DoesNotContain("100 字节", plan.Description);
    }

    [Fact]
    public async Task DuplicateCleanupTargetsMergeExclusionsAndEveryExecutionGuard()
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var firstKeep = ws.CreateFile("cache/first", "keep first");
        var secondKeep = ws.CreateFile("cache/second", "keep second");
        var garbage = ws.CreateFile("cache/garbage", "delete");
        var first = new JunkItem(Guid.NewGuid(), JunkKind.WindowsUpdateCache, null, cache + Path.DirectorySeparatorChar,
            new SafetyVerdict(SafetyLevel.High, "test", []), 100, true, "sample",
            ScanExcludedPaths: [firstKeep], RequiredStoppedProcessImages: ["first.exe"]);
        var second = first with { ItemId = Guid.NewGuid(), Kind = JunkKind.DeliveryOptimization,
            Target = Path.Combine(cache, "."), EstimatedSizeBytes = 64, ScanExcludedPaths = [secondKeep], RequiredStoppedProcessImages = ["second.exe"] };
        var context = new FakeModuleContext();
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes);
        await service.InitializeAsync(context, CancellationToken.None);
        await service.EnqueueCleanAsync([first, second, first], new CleanOptions(false), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(cache, action.Target);
        Assert.Equal(6L, action.SizeBytes); // Both retained paths are removed from the preview estimate.
        Assert.Equal(2, action.ExcludedPaths!.Count);
        Assert.Contains(firstKeep, action.ExcludedPaths);
        Assert.Contains(secondKeep, action.ExcludedPaths);
        Assert.Equal(2, action.RequiredStoppedProcessImages!.Count);
        Assert.Contains("second.exe", action.RequiredStoppedProcessImages);
        Assert.Equal(3, action.RequiredStoppedServices!.Count);
        Assert.Contains("DoSvc", action.RequiredStoppedServices);
        Assert.Contains("1 个目标", plan.Description);
        Assert.Contains("6 字节", plan.Description);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(1, "second", null));
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.True(File.Exists(garbage));
        processes.Processes.Clear();
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(garbage));
        Assert.Equal("keep first", File.ReadAllText(firstKeep));
        Assert.Equal("keep second", File.ReadAllText(secondKeep));
    }

    [Fact]
    public async Task ScanNormalizesTrailingSeparatorsBeforeCountingTargets()
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        ws.CreateFile("cache/data", "1234");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (_, _) => [new(cache, "first"), new(cache + Path.DirectorySeparatorChar, "duplicate"), new(Path.Combine(cache, "."), "duplicate")]);
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var items = await Scan(service, new JunkScope([JunkKind.AppCache], []));
        Assert.Equal(4, Assert.Single(items).EstimatedSizeBytes);
    }

    [Theory]
    [InlineData("node")]
    [InlineData("NPM.EXE")]
    public async Task NodePackageCacheRulesScanAndCleanOnlyCachesWithRuntimeGuards(string image)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var roaming = ws.CreateDirectory("roaming");
        var artifacts = new[] { "local/npm-cache/_cacache/content-v2/entry", "local/npm-cache/_npx/sample/node_modules/tool/index.js" }
            .Select(path => ws.CreateFile(path, "cached artifact")).ToArray();
        var protectedFiles = new[] { "local/project/package.json", "local/project/node_modules/package/index.js",
            "roaming/npm/node_modules/global-tool/index.js", "local/npm-cache/_logs/debug.log", "local/npm-cache/config.json" }
            .Select(path => ws.CreateFile(path, "keep")).ToArray();
        var processes = new FakeProcessQuery();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, _) => kind == JunkKind.AppCache ? CleanupService.ResolveApplicationCacheTargets(local, roaming) : []);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var items = await Scan(service, new JunkScope([JunkKind.AppCache], []));
        Assert.Equal(2, items.Count);
        Assert.All(items, item =>
        {
            Assert.True(item.MeasurementComplete);
            Assert.False(item.DefaultSelected);
            Assert.Contains("离线", item.Description);
            Assert.Contains("node.exe", item.RequiredStoppedProcessImages!);
        });
        Assert.Equal(artifacts.Sum(file => new FileInfo(file).Length), items.Sum(item => item.EstimatedSizeBytes));
        processes.Processes.Add(new(1, image, null));
        await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        processes.Processes.Clear();
        await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
        var actions = Assert.Single(context.Queue.Plans).Actions;
        Assert.Equal(2, actions.Count);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, image, null));
        foreach (var action in actions)
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.All(artifacts, file => Assert.True(File.Exists(file)));
        processes.Processes.Clear();
        foreach (var action in actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(artifacts, file => Assert.False(File.Exists(file)));
        Assert.All(protectedFiles, file => Assert.Equal("keep", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("ancestor")]
    public async Task PurgePreservesLinkedContentAndReportsSkippedPaths(string mode)
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        var outside = ws.CreateFile("external/data", "outside content");
        var nestedOutside = ws.CreateFile("external/nested/data", "nested outside content");
        var cache = mode == "nested" ? ws.CreateDirectory("cache") : Path.Combine(ws.Root, "cache");
        var local = mode == "nested" ? ws.CreateFile("cache/local", "garbage") : null;
        var link = mode == "nested" ? Path.Combine(cache, "linked") : cache;
        new LinkManager().CreateJunction(link, external);
        try
        {
            var target = mode == "ancestor" ? Path.Combine(cache, "nested") : cache;
            var reports = new List<OperationProgress>();
            var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!,
                new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
            var action = new OperationAction(ActionKind.Purge, target, null, 0, null, null, null, null, null, null, null);
            await executor.ExecuteAsync(action, new CaptureOperationProgress(reports), CancellationToken.None);
            Assert.Equal("outside content", File.ReadAllText(outside));
            Assert.Equal("nested outside content", File.ReadAllText(nestedOutside));
            Assert.True(Directory.Exists(link));
            if (local is not null) Assert.False(File.Exists(local));
            Assert.Contains(reports, report => report.Warning is not null && report.Warning.Contains("未删除"));
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurgeDeletesOrdinaryGarbageButPreservesDirectoryAlternateStreams(bool nested)
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var protectedDirectory = nested ? ws.CreateDirectory("cache/child") : cache;
        var streamPath = protectedDirectory + ":payload";
        File.WriteAllText(streamPath, "directory content");
        var garbage = Path.Combine(protectedDirectory, "garbage");
        File.WriteAllText(garbage, "ordinary garbage");
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!,
            new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        var reports = new List<OperationProgress>();
        var action = new OperationAction(ActionKind.Purge, cache, null, 0, null, null, null, null, null, null, null);
        await executor.ExecuteAsync(action, new CaptureOperationProgress(reports), CancellationToken.None);
        Assert.False(File.Exists(garbage));
        Assert.True(Directory.Exists(protectedDirectory));
        Assert.Equal("directory content", File.ReadAllText(streamPath));
        var warning = Assert.Single(reports.Where(report => report.Warning is not null)).Warning!;
        Assert.Contains("目录包含未计量的备用数据流", warning);
        Assert.Contains(Path.GetFullPath(protectedDirectory), warning);
    }

    private sealed class CaptureOperationProgress(List<OperationProgress> reports) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => reports.Add(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedCacheIsIncompleteAndRemainingCheckDoesNotReportEmpty(bool rootLink)
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        var outside = ws.CreateFile("external/data", "outside content");
        var cache = rootLink ? Path.Combine(ws.Root, "cache") : ws.CreateDirectory("cache");
        if (!rootLink) ws.CreateFile("cache/local", "1234");
        var link = rootLink ? cache : Path.Combine(cache, "linked");
        new LinkManager().CreateJunction(link, external);
        try
        {
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
                (_, _) => [new(cache, "sample")]);
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var items = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppCache], []),
                new CaptureScanProgress(reports), CancellationToken.None)) items.Add(item);
            var found = Assert.Single(items);
            Assert.False(found.MeasurementComplete);
            Assert.False(found.DefaultSelected);
            Assert.Equal(rootLink ? 0L : 4L, found.EstimatedSizeBytes);
            Assert.Equal(1, reports.Single(p => p.Phase == SysMgr.Modules.ScanPhase.Done).UnreadableCount);
            await Assert.ThrowsAsync<IOException>(() => service.GetRemainingSizeAsync(found, CancellationToken.None));
            Assert.Equal("outside content", File.ReadAllText(outside));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task SystemCacheMeasurementFailureReportsCoverageAndKeepsReadableTargets()
    {
        using var ws = new TempWorkspace();
        var blocked = new DirectoryInfo(ws.CreateDirectory("blocked"));
        ws.CreateFile("blocked/cache", "blocked data");
        var readable = ws.CreateFile("readable/cache", "readable data");
        var original = blocked.GetAccessControl();
        var denied = blocked.GetAccessControl();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        denied.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny));
        blocked.SetAccessControl(denied);
        try
        {
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
                (_, _) => [new(blocked.FullName, "blocked"), new(Path.GetDirectoryName(readable)!, "readable")]);
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var items = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppCache], []),
                new CaptureScanProgress(reports), CancellationToken.None)) items.Add(item);
            var partial = Assert.Single(items.Where(item => item.Target == blocked.FullName));
            Assert.False(partial.MeasurementComplete);
            Assert.False(partial.DefaultSelected);
            var complete = Assert.Single(items.Where(item => item.Target == Path.GetDirectoryName(readable)));
            Assert.True(complete.MeasurementComplete);
            Assert.Equal(new FileInfo(readable).Length, complete.EstimatedSizeBytes);
            var final = Assert.Single(reports.Where(p => p.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.Equal(1, final.UnreadableCount);
            Assert.Contains(blocked.FullName, Assert.Single(final.UnreadableSamples!));
        }
        finally { blocked.SetAccessControl(original); }
    }

    [Theory]
    [InlineData("python")]
    [InlineData("PIP.EXE")]
    public async Task PipCacheCleanupPreservesEnvironmentsAndChecksProcessBeforeAndDuringExecution(string image)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var roaming = ws.CreateDirectory("roaming");
        var files = new[] { "http", "http-v2", "wheels" }
            .Select(cache => ws.CreateFile($"local/pip/Cache/{cache}/artifact", "cached package")).ToArray();
        var keep = new[] { "local/pip/pip.ini", "local/pip/Cache/selfcheck/state", "local/Programs/Python/Lib/site-packages/package.py", "local/project/.venv/Lib/site-packages/package.py" }
            .Select(path => ws.CreateFile(path, "keep")).ToArray();
        var targets = CleanupService.ResolveApplicationCacheTargets(local, roaming)
            .Where(target => target.Path.StartsWith(Path.Combine(local, "pip") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(3, targets.Length);
        Assert.All(targets, target => Assert.False(target.AllowDefaultSelection));
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new(1, image, null));
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes, null,
            (kind, _) => kind == JunkKind.AppCache ? CleanupService.ResolveApplicationCacheTargets(local, roaming) : []);
        await service.InitializeAsync(context, CancellationToken.None);
        var items = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([JunkKind.AppCache], []), null, CancellationToken.None)) items.Add(item);
        Assert.Equal(3, items.Count);
        Assert.All(items, item =>
        {
            Assert.True(item.MeasurementComplete);
            Assert.False(item.DefaultSelected);
            Assert.Contains("python.exe", item.RequiredStoppedProcessImages!);
        });
        Assert.Equal(files.Sum(file => new FileInfo(file).Length), items.Sum(item => item.EstimatedSizeBytes));
        await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        processes.Processes.Clear();
        await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
        var actions = Assert.Single(context.Queue.Plans).Actions;
        Assert.Equal(3, actions.Count);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(2, image, null));
        foreach (var action in actions)
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.All(files, file => Assert.True(File.Exists(file)));
        processes.Processes.Clear();
        foreach (var action in actions) await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.All(files, file => Assert.False(File.Exists(file)));
        Assert.All(keep, file => Assert.Equal("keep", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningApplicationRejectsWholeBatchBeforeAnyPurgeIsQueued(bool closeBrowsers)
    {
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new(1, "CODE.EXE", null));
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes);
        await service.InitializeAsync(context, CancellationToken.None);
        var app = new JunkItem(Guid.NewGuid(), JunkKind.AppCache, null, @"C:\sample\Cache",
            new SafetyVerdict(SafetyLevel.High, "test", []), 100, true, "test", RequiredStoppedProcessImages: ["Code.exe"]);
        var other = app with { ItemId = Guid.NewGuid(), Kind = JunkKind.Temp, RequiredStoppedProcessImages = null };
        var error = await Assert.ThrowsAsync<ApplicationRunningException>(() => service.EnqueueCleanAsync(
            [other, app], new CleanOptions(closeBrowsers), null, CancellationToken.None));
        Assert.Single(error.RunningApplications);
        Assert.Empty(context.Queue.Plans);
        Assert.Single(processes.Processes);
    }

    [Theory]
    [InlineData("Code", "Code.exe")]
    [InlineData("Code - Insiders", "Code - Insiders.exe")]
    public async Task EditorCacheRulesRequireClosedEditorAndPreserveSettingsAndBackups(string editor, string image)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var roaming = ws.CreateDirectory("roaming");
        var target = Assert.Single(CleanupService.ResolveApplicationCacheTargets(local, roaming)
            .Where(rule => rule.Path == Path.Combine(roaming, editor, "Cache")));
        Assert.Contains(image, target.RequiredStoppedProcessImages!);
        var cache = ws.CreateFile($"roaming/{editor}/Cache/data", "compiled cache");
        var protectedPaths = new[] { "User/settings.json", "Backups/unsaved", "extensions/extension", "Service Worker/CacheStorage/offline" }
            .Select(relative => ws.CreateFile($"roaming/{editor}/{relative}", "keep")).ToArray();
        var processes = new FakeProcessQuery();
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes);
        await service.InitializeAsync(context, CancellationToken.None);
        var item = new JunkItem(Guid.NewGuid(), JunkKind.AppCache, null, target.Path,
            new SafetyVerdict(SafetyLevel.High, "test", []), 14, true, target.Description,
            RequiredStoppedProcessImages: target.RequiredStoppedProcessImages);
        await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        processes.Processes.Add(new(1, Path.GetFileNameWithoutExtension(image), null));
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.True(File.Exists(cache));
        processes.Processes.Clear();
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(cache));
        foreach (var path in protectedPaths) Assert.Equal("keep", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserRestartAfterPreparationPreventsPurge(bool killInitiallyRunningBrowser)
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("cache/data", "keep while browser runs");
        var processes = new FakeProcessQuery();
        if (killInitiallyRunningBrowser) processes.Processes.Add(new(1, "chrome", null));
        var service = new CleanupService(new FakeRecycleBin(), processes);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        await service.EnqueueCleanAsync([BrowserItem(JunkBrowser.Chrome) with { Target = Path.GetDirectoryName(file)! }],
            new CleanOptions(killInitiallyRunningBrowser), null, CancellationToken.None);
        var plan = Assert.Single(context.Queue.Plans);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        foreach (var action in plan.Actions.Where(action => action.Kind == ActionKind.KillProcess))
            await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.Empty(processes.Processes);
        processes.Processes.Add(new(2, "CHROME", null));
        var purge = Assert.Single(plan.Actions.Where(action => action.Kind == ActionKind.Purge));
        Assert.Contains("chrome.exe", purge.RequiredStoppedProcessImages!);
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(purge, null, CancellationToken.None));
        Assert.Equal("keep while browser runs", File.ReadAllText(file));
        Assert.Contains(processes.Processes, process => process.Id == 2);
    }

    [Fact]
    public async Task GraphicsCacheTargetsIncludeCudaCacheButPreserveSiblingConfigurationAndProjects()
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var roaming = ws.CreateDirectory("roaming");
        var cuda = ws.CreateFile("roaming/NVIDIA/ComputeCache/kernel.bin", "compiled cache");
        var shader = ws.CreateFile("local/D3DSCache/shader.bin", "shader cache");
        var settings = ws.CreateFile("roaming/NVIDIA/settings.json", "user settings");
        var project = ws.CreateFile("roaming/NVIDIA/Projects/model.cu", "source code");
        var targets = CleanupService.ResolveApplicationCacheTargets(local, roaming);
        var selectedTargets = targets.Where(target => target.Path == Path.GetDirectoryName(Path.GetFullPath(cuda))
            || target.Path == Path.GetDirectoryName(Path.GetFullPath(shader))).ToArray();
        Assert.Equal(2, selectedTargets.Length);
        Assert.All(selectedTargets, target =>
        {
            Assert.False(target.AllowDefaultSelection);
            Assert.Contains("首次运行", target.Description);
        });
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        foreach (var target in targets)
            await executor.ExecuteAsync(new OperationAction(ActionKind.Purge, target.Path, null, null, null, null, null, null, null, null, null), null, CancellationToken.None);
        Assert.False(File.Exists(cuda));
        Assert.False(File.Exists(shader));
        Assert.Equal("user settings", File.ReadAllText(settings));
        Assert.Equal("source code", File.ReadAllText(project));
    }

    [Fact]
    public async Task FirefoxPasswordCleanupRemovesLoginBackupAndPreservesKeyAndCertificateDatabases()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("profile");
        ws.CreateFile("profile/prefs.js", "profile");
        var logins = ws.CreateFile("profile/logins.json", "login records sample");
        var backup = ws.CreateFile("profile/logins-backup.json", "backup records sample");
        var keys = ws.CreateFile("profile/key4.db", "key database sample");
        var certificates = ws.CreateFile("profile/cert9.db", "certificate database sample");
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
        await service.InitializeAsync(context, CancellationToken.None);
        var items = await Scan(service, new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserPasswords])]));
        Assert.Equal(2, items.Count);
        Assert.All(items, item => Assert.False(item.DefaultSelected));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync(
            [items[0] with { Target = keys }], new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        await service.EnqueueCleanAsync(items, new CleanOptions(false), null, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        foreach (var action in Assert.Single(context.Queue.Plans).Actions)
            await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(logins));
        Assert.False(File.Exists(backup));
        Assert.Equal("key database sample", File.ReadAllText(keys));
        Assert.Equal("certificate database sample", File.ReadAllText(certificates));
    }

    [Fact]
    public async Task UnreadableProfileKeepsOtherProfilesAndReportsExactCachePath()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var blocked = new DirectoryInfo(ws.CreateDirectory("browser/Profile 1/Cache"));
        ws.CreateFile("browser/Profile 1/Cache/data", "blocked cache");
        var readable = ws.CreateFile("browser/Profile 2/Cache/data", "readable cache");
        var original = blocked.GetAccessControl();
        var denied = blocked.GetAccessControl();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        denied.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny));
        blocked.SetAccessControl(denied);
        try
        {
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = root });
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var found = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserCache])]),
                new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
            Assert.Contains(found, item => item.Target == blocked.FullName && !item.MeasurementComplete && !item.DefaultSelected);
            Assert.Contains(found, item => item.Target == Path.GetDirectoryName(Path.GetFullPath(readable)) && item.MeasurementComplete);
            var final = Assert.Single(reports.Where(value => value.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.Equal(1, final.UnreadableCount);
            Assert.Contains(blocked.FullName, Assert.Single(final.UnreadableSamples!));
        }
        finally { blocked.SetAccessControl(original); }
    }

    private sealed class CaptureScanProgress(List<SysMgr.Modules.ScanProgress> values) : IProgress<SysMgr.Modules.ScanProgress>
    { public void Report(SysMgr.Modules.ScanProgress value) => values.Add(value); }

    [Fact]
    public async Task UnreadableBrowserReportsIncompleteCoverageAndContinuesOtherBrowser()
    {
        using var ws = new TempWorkspace();
        var blocked = new DirectoryInfo(ws.CreateDirectory("blocked"));
        var readable = ws.CreateDirectory("readable");
        ws.CreateFile("readable/Preferences", "{}");
        var cache = ws.CreateFile("readable/Cache/data", "cache");
        var original = blocked.GetAccessControl();
        var denied = blocked.GetAccessControl();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        denied.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny));
        blocked.SetAccessControl(denied);
        try
        {
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = blocked.FullName, [JunkBrowser.Edge] = readable });
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var found = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [
                new(JunkBrowser.Chrome, [JunkKind.BrowserCache]), new(JunkBrowser.Edge, [JunkKind.BrowserCache])]),
                new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
            Assert.Equal(JunkBrowser.Edge, Assert.Single(found).Browser);
            Assert.True(File.Exists(cache));
            var final = Assert.Single(reports.Where(value => value.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.Equal(1, final.UnreadableCount);
            Assert.Contains("Chrome", Assert.Single(final.UnreadableSamples!));
        }
        finally { blocked.SetAccessControl(original); }
    }

    [Fact]
    public async Task ApplicationCrashDumpTargetsPreserveOtherFilesAndNestedContent()
    {
        using var ws = new TempWorkspace();
        var system = ws.CreateDirectory("windows");
        var local = ws.CreateDirectory("local");
        var dump = ws.CreateFile("local/CrashDumps/app.exe.42.dmp", "dump");
        var notes = ws.CreateFile("local/CrashDumps/notes.txt", "keep notes");
        var nested = ws.CreateFile("local/CrashDumps/custom/keep.dmp", "keep custom");
        var targets = CleanupService.ResolveMemoryDumpTargets(system, local);
        var application = Assert.Single(targets.Where(target => target.Path.StartsWith(Path.GetFullPath(local))));
        Assert.Equal(Path.GetFullPath(dump), application.Path);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.Purge, application.Path, null, null, null, null, null, null, null, null, null), null, CancellationToken.None);
        Assert.False(File.Exists(dump));
        Assert.Equal("keep notes", File.ReadAllText(notes));
        Assert.Equal("keep custom", File.ReadAllText(nested));
    }

    [Fact]
    public async Task FirefoxHistoryDatabaseIsVisibleButCannotBeSubmittedForWholeFileDeletion()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("firefox");
        var places = ws.CreateFile("firefox/Profiles/sample/places.sqlite", "bookmarks and history sample");
        var context = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserHistory])])));
        Assert.False(item.CanClean);
        Assert.False(item.DefaultSelected);
        Assert.Contains("书签", item.Description);
        // Old results without the capability flag must also be rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnqueueCleanAsync([item with { CanClean = true }],
            new CleanOptions(false), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        Assert.Equal("bookmarks and history sample", File.ReadAllText(places));
    }

    [Fact]
    public async Task ChangedExclusionsDoNotInventFreedSpaceOrExpandOldScanDeletion()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        ws.CreateFile("browser/Preferences", "{}");
        var oldProtected = ws.CreateFile("browser/Cache/old.tmp", "old keep");
        var newlyProtected = ws.CreateFile("browser/Cache/new.tmp", "new keep");
        var removable = ws.CreateFile("browser/Cache/remove.tmp", "remove");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        await config.UpdateAsync("app", new { ExcludePaths = oldProtected }, CancellationToken.None);
        var context = new FakeModuleContext { Config = config };
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = root });
        await service.InitializeAsync(context, CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserCache])])));
        Assert.Equal(14, item.EstimatedSizeBytes);
        await config.UpdateAsync("app", new { ExcludePaths = newlyProtected }, CancellationToken.None);
        Assert.Equal(14, await service.GetRemainingSizeAsync(item, CancellationToken.None));
        await service.EnqueueCleanAsync([item], new CleanOptions(false), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
        Assert.Equal(6, action.SizeBytes);
        Assert.Contains("6 字节", Assert.Single(context.TrustStub.PreviewPlans).Description);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.Equal("old keep", File.ReadAllText(oldProtected));
        Assert.Equal("new keep", File.ReadAllText(newlyProtected));
        Assert.False(File.Exists(removable));
        Assert.Equal(8, await service.GetRemainingSizeAsync(item, CancellationToken.None));
    }

    [Theory]
    [InlineData("QQGuild")]
    [InlineData("MiniBrowser")]
    [InlineData("QQGameTempest")]
    public async Task ApplicationCacheTargetsPreserveOtherApplicationData(string application)
    {
        using var ws = new TempWorkspace();
        var local = ws.CreateDirectory("local");
        var roaming = ws.CreateDirectory("roaming");
        var app = "local/Tencent/" + application;
        var cache = ws.CreateFile(app + "/Cache/data", "cache");
        var gpu = ws.CreateFile(app + "/GPUCache/data", "graphics cache");
        var account = ws.CreateFile(app + "/account.db", "account data");
        var documents = ws.CreateFile(app + "/Documents/important.txt", "user document");
        var offline = ws.CreateFile(app + "/Service Worker/CacheStorage/data", "offline content");
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        foreach (var target in CleanupService.ResolveApplicationCacheTargets(local, roaming))
            await executor.ExecuteAsync(new OperationAction(ActionKind.Purge, target.Path, null, null, null, null, null, null, null, null, null), null, CancellationToken.None);
        Assert.False(File.Exists(cache));
        Assert.False(File.Exists(gpu));
        Assert.Equal("account data", File.ReadAllText(account));
        Assert.Equal("user document", File.ReadAllText(documents));
        Assert.Equal("offline content", File.ReadAllText(offline));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("ancestor")]
    [InlineData("cache")]
    public async Task BrowserScanDoesNotFollowLinkedRootsAncestorsOrCacheParents(string mode)
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        string alias;
        string root;
        if (mode == "cache")
        {
            root = ws.CreateDirectory("browser");
            ws.CreateDirectory("browser/Default");
            ws.CreateFile("external/data", "external cache");
            alias = Path.Combine(root, "Default", "Cache");
        }
        else
        {
            ws.CreateFile(mode == "ancestor" ? "external/browser/Default/Cache/data" : "external/Default/Cache/data", "external cache");
            alias = Path.Combine(ws.Root, "alias");
            root = mode == "ancestor" ? Path.Combine(alias, "browser") : alias;
        }
        new LinkManager().CreateJunction(alias, external);
        try
        {
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = root });
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var found = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserCache])]),
                new CaptureScanProgress(reports), CancellationToken.None)) found.Add(item);
            Assert.Empty(found);
            var final = Assert.Single(reports.Where(p => p.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.True(final.UnreadableCount > 0);
            Assert.Contains(final.UnreadableSamples!, sample => sample.Contains("链接"));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task ExplicitFirefoxProfileCanBeScannedDirectly()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("portable-profile");
        ws.CreateFile("portable-profile/prefs.js", "// sample profile");
        ws.CreateFile("portable-profile/cache2/data", "cache");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var item = Assert.Single(await Scan(service, new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserCache])])));
        Assert.Equal(Path.Combine(root, "cache2"), item.Target);
        Assert.Equal(5, item.EstimatedSizeBytes);
    }

    [Fact]
    public async Task CustomFirefoxRootDoesNotBorrowSystemCacheWithSameProfileName()
    {
        using var ws = new TempWorkspace();
        var name = "sysmgr-test-" + Guid.NewGuid().ToString("N");
        var root = ws.CreateDirectory("portable");
        ws.CreateDirectory("portable/Profiles/" + name);
        var systemSample = Path.Combine(_localAppData, "Mozilla", "Firefox", "Profiles", name);
        _createdRoots.Add(systemSample);
        Directory.CreateDirectory(Path.Combine(systemSample, "cache2"));
        File.WriteAllText(Path.Combine(systemSample, "cache2", "data"), "unrelated system cache");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Firefox] = root });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        Assert.Empty(await Scan(service, new JunkScope([], [new(JunkBrowser.Firefox, [JunkKind.BrowserCache])])));
        Assert.Equal("unrelated system cache", File.ReadAllText(Path.Combine(systemSample, "cache2", "data")));
    }

    [Fact]
    public async Task NamedProfilesAndSharedCachesAreFoundWithoutScanningUnrelatedData()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        ws.CreateFile("browser/Work account/Preferences", "{}");
        var cache = ws.CreateFile("browser/Work account/Cache/data", "profile cache");
        var shared = ws.CreateFile("browser/ShaderCache/data", "shared cache");
        var unrelated = ws.CreateFile("browser/Unrelated/Cache/data", "keep");
        var account = ws.CreateFile("browser/Work account/Login Data", "keep account");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = root });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var items = await Scan(service, new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserCache])]));
        Assert.Equal(2, items.Count);
        Assert.Equal(new FileInfo(cache).Length + new FileInfo(shared).Length, items.Sum(item => item.EstimatedSizeBytes));
        Assert.All(items, item => Assert.True(item.DefaultSelected));
        Assert.DoesNotContain(items, item => item.Target.Contains("Unrelated") || item.Target.EndsWith("Login Data"));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.Equal("keep account", File.ReadAllText(account));
    }

    [Fact]
    public async Task OfflineSiteDataRequiresItsOwnScopeAndRemainsUnselected()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        ws.CreateFile("browser/Default/Cache/data", "ordinary");
        var offline = ws.CreateFile("browser/Default/Service Worker/CacheStorage/site/data", "offline content");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = root });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var normal = await Scan(service, new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserCache])]));
        Assert.Equal(JunkKind.BrowserCache, Assert.Single(normal).Kind);
        Assert.DoesNotContain(normal, item => item.Target.Contains("CacheStorage"));
        var explicitItems = await Scan(service, new JunkScope([], [new(JunkBrowser.Chrome, [JunkKind.BrowserOfflineData])]));
        var item = Assert.Single(explicitItems);
        Assert.False(item.DefaultSelected);
        Assert.Equal(new FileInfo(offline).Length, item.EstimatedSizeBytes);
        Assert.Contains("离线", item.Description);
    }

    [Theory]
    [InlineData("chromium")]
    [InlineData("firefox-profile")]
    [InlineData("firefox-container")]
    public async Task LinkedProfileIsNotCountedAsOrdinaryBrowserDataAndReportsIncompleteCoverage(string mode)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var external = ws.CreateDirectory("external");
        ws.CreateFile("external/Preferences", "{}");
        ws.CreateFile("external/Cache/data", "external data");
        ws.CreateFile("external/cache2/data", "external firefox data");
        var browser = mode == "chromium" ? JunkBrowser.Chrome : JunkBrowser.Firefox;
        var alias = mode switch
        {
            "chromium" => Path.Combine(root, "Profile 99"),
            "firefox-profile" => Path.Combine(ws.CreateDirectory("browser/Profiles"), "linked-profile"),
            _ => Path.Combine(root, "Profiles")
        };
        new LinkManager().CreateJunction(alias, external);
        try
        {
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [browser] = root });
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var reports = new List<SysMgr.Modules.ScanProgress>();
            var items = new List<JunkItem>();
            await foreach (var item in service.ScanJunkAsync(new JunkScope([], [new(browser, [JunkKind.BrowserCache])]),
                new CaptureScanProgress(reports), CancellationToken.None)) items.Add(item);
            Assert.Empty(items);
            var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.Equal(1, final.UnreadableCount);
            Assert.Contains(Path.GetFullPath(alias), Assert.Single(final.UnreadableSamples!));
            Assert.Equal("external data", File.ReadAllText(Path.Combine(external, "Cache", "data")));
            Assert.Equal("external firefox data", File.ReadAllText(Path.Combine(external, "cache2", "data")));
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BrowserDirectoryProbeDistinguishesMissingFromFileConflict(bool firefoxContainer, bool conflict)
    {
        using var ws = new TempWorkspace();
        var root = firefoxContainer ? ws.CreateDirectory("browser") : Path.Combine(ws.Root, "browser");
        var probe = firefoxContainer ? Path.Combine(root, "Profiles") : root;
        if (conflict) File.WriteAllText(probe, "keep unexpected file");
        var browser = firefoxContainer ? JunkBrowser.Firefox : JunkBrowser.Chrome;
        var readable = ws.CreateDirectory("readable");
        ws.CreateFile("readable/Preferences", "{}");
        var cache = ws.CreateFile("readable/Cache/data", "cache");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [browser] = root, [JunkBrowser.Edge] = readable });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var reports = new List<SysMgr.Modules.ScanProgress>();
        var items = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(new JunkScope([], [
            new(browser, [JunkKind.BrowserCache]), new(JunkBrowser.Edge, [JunkKind.BrowserCache])]),
            new CaptureScanProgress(reports), CancellationToken.None)) items.Add(item);
        Assert.Equal(JunkBrowser.Edge, Assert.Single(items).Browser);
        Assert.Equal("cache", File.ReadAllText(cache));
        var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
        Assert.Equal(conflict ? 1 : 0, final.UnreadableCount);
        if (conflict)
        {
            Assert.Contains(probe, Assert.Single(final.UnreadableSamples!));
            Assert.Equal("keep unexpected file", File.ReadAllText(probe));
        }
        else Assert.Empty(final.UnreadableSamples!);
    }

    private readonly string _localAppData;
    private readonly string _appData;
    private readonly List<string> _createdRoots = new();

    public CleanupServiceTests()
    {
        _localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    }

    public void Dispose()
    {
        // 逆序删除测试创建的目录
        for (var i = _createdRoots.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(_createdRoots[i]))
                {
                    Directory.Delete(_createdRoots[i], true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task<List<JunkItem>> Scan(
        CleanupService service, JunkScope scope)
    {
        var items = new List<JunkItem>();
        await foreach (var item in service.ScanJunkAsync(scope, null, CancellationToken.None))
        {
            items.Add(item);
        }
        return items;
    }

    [Fact]
    public async Task UnreadableCacheRemainsVisibleAsIncompleteAndUnselected()
    {
        using var ws = new TempWorkspace();
        ws.CreateFile("browser/Preferences", "{}");
        var cache = ws.CreateDirectory("browser/Cache");
        ws.CreateFile("browser/Cache/data", "protected");
        var directory = new DirectoryInfo(cache);
        var original = FileSystemAclExtensions.GetAccessControl(directory);
        var originalSddl = original.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
        var originalProtection = original.AreAccessRulesProtected;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var restricted = new System.Security.AccessControl.DirectorySecurity();
        restricted.SetSecurityDescriptorSddlForm(originalSddl, System.Security.AccessControl.AccessControlSections.Access);
        restricted.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny));
        FileSystemAclExtensions.SetAccessControl(directory, restricted);
        try
        {
            var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
                new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = Path.Combine(ws.Root, "browser") });
            await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
            var scope = new JunkScope(Array.Empty<JunkKind>(), new[] { new JunkBrowserTarget(JunkBrowser.Chrome, new[] { JunkKind.BrowserCache }) });
            var item = Assert.Single(await Scan(service, scope));
            Assert.False(item.MeasurementComplete);
            Assert.False(item.DefaultSelected);
            Assert.Equal(0, item.EstimatedSizeBytes);
            Assert.Contains("计量不完整", item.Description);
            await Assert.ThrowsAsync<IOException>(() => service.GetRemainingSizeAsync(item, CancellationToken.None));
        }
        finally
        {
            var restore = new System.Security.AccessControl.DirectorySecurity();
            restore.SetSecurityDescriptorSddlForm(originalSddl, System.Security.AccessControl.AccessControlSections.Access);
            restore.SetAccessRuleProtection(originalProtection, true);
            FileSystemAclExtensions.SetAccessControl(directory, restore);
        }
        Assert.True(File.Exists(Path.Combine(cache, "data")));
    }
    [Fact]
    public async Task SavedExclusionAppliesToScanPlanExecutionAndRemainingSize()
    {
        using var ws = new TempWorkspace();
        ws.CreateFile("browser/Preferences", "{}");
        var browser = Path.Combine(ws.Root, "browser");
        var keep = ws.CreateFile("browser/Cache/keep.txt", "protected content");
        var junk = ws.CreateFile("browser/Cache/junk.txt", "junk");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        await config.UpdateAsync("app", new { ExcludePaths = keep }, CancellationToken.None);
        var ctx = new FakeModuleContext { Config = config };
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [JunkBrowser.Chrome] = browser });
        await service.InitializeAsync(ctx, CancellationToken.None);
        var scope = new JunkScope(Array.Empty<JunkKind>(), new[] { new JunkBrowserTarget(JunkBrowser.Chrome, new[] { JunkKind.BrowserCache }) });
        var item = Assert.Single(await Scan(service, scope));
        Assert.Equal(new FileInfo(junk).Length, item.EstimatedSizeBytes);
        await service.EnqueueCleanAsync(new[] { item }, new CleanOptions(false), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(ctx.Queue.Plans).Actions);
        Assert.Equal(Path.GetFullPath(keep), Assert.Single(action.ExcludedPaths!));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, new FakeProcessQuery(), null!);
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.Equal("protected content", File.ReadAllText(keep));
        Assert.False(File.Exists(junk));
        Assert.Equal(0, await service.GetRemainingSizeAsync(item, CancellationToken.None));
    }
    [Fact]
    public async Task PersistedBrowserLocationChangesApplyOnNextScan()
    {
        using var ws = new TempWorkspace();
        var first = ws.CreateDirectory("first");
        ws.CreateFile("first/Preferences", "{}");
        var firstCache = ws.CreateDirectory("first/Cache");
        ws.CreateFile("first/Cache/data", "first");
        var second = ws.CreateDirectory("second");
        ws.CreateFile("second/Preferences", "{}");
        var secondCache = ws.CreateDirectory("second/Cache");
        ws.CreateFile("second/Cache/data", "second");
        var configPath = Path.Combine(ws.Root, "config.json");
        var config = new SysMgr.Core.Config.JsonConfigStore(configPath);
        await config.UpdateAsync("browserLocations", BrowserLocationSettings.Parse($"Chrome={first}"), CancellationToken.None);
        var ctx = new FakeModuleContext { Config = new SysMgr.Core.Config.JsonConfigStore(configPath) };
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);
        var scope = new JunkScope(Array.Empty<JunkKind>(), new[] { new JunkBrowserTarget(JunkBrowser.Chrome, new[] { JunkKind.BrowserCache }) });
        Assert.Equal(Path.GetFullPath(firstCache), Assert.Single(await Scan(service, scope)).Target);
        await ctx.Config.UpdateAsync("browserLocations", BrowserLocationSettings.Parse($"Chrome={second}"), CancellationToken.None);
        Assert.Equal(Path.GetFullPath(secondCache), Assert.Single(await Scan(service, scope)).Target);
    }
    [Theory]
    [InlineData(JunkBrowser.Opera, false)]
    [InlineData(JunkBrowser.Chrome, true)]
    [InlineData(JunkBrowser.Vivaldi, true)]
    public async Task CustomBrowserRootFindsDirectProfileCacheWithoutSelectingPrivacyData(JunkBrowser browser, bool preferences)
    {
        using var ws = new TempWorkspace();
        if (preferences) ws.CreateFile("Preferences", "{}");
        var cache = ws.CreateDirectory("Cache");
        ws.CreateFile("Cache/data.bin", "cache");
        ws.CreateFile("Login Data", "password database");
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(),
            new Dictionary<JunkBrowser, string> { [browser] = ws.Root });
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var items = await Scan(service, new JunkScope(Array.Empty<JunkKind>(),
            new[] { new JunkBrowserTarget(browser, new[] { JunkKind.BrowserCache }) }));
        var item = Assert.Single(items);
        Assert.Equal(cache, item.Target);
        Assert.True(item.DefaultSelected);
        Assert.Equal("password database", File.ReadAllText(Path.Combine(ws.Root, "Login Data")));
    }
    [Fact]
    public async Task RemainingSizeHonorsPreCanceledToken()
    {
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetRemainingSizeAsync(BrowserItem(JunkBrowser.Chrome), cts.Token));
    }
    private static JunkItem BrowserItem(JunkBrowser browser, JunkKind kind = JunkKind.BrowserCache)
        => new(
            Guid.NewGuid(),
            kind,
            browser,
            "C:\\sut\\" + browser + "\\cache",
            new SafetyVerdict(SafetyLevel.High, "r", Array.Empty<string>()),
            100,
            DefaultSelected: true,
            "d");

    [Fact]
    public async Task Scan_TempTarget_ReportsSizeAndPath()
    {
        using var ws = new TempWorkspace();
        var tempDir = ws.CreateDirectory("temp");
        File.WriteAllText(Path.Combine(tempDir, "junk.tmp"), "junk-content");
        var ctx = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery(), null,
            (kind, _) => kind == JunkKind.Temp ? [new CleanupService.ScanTarget(tempDir, "测试临时目录")] : []);
        await service.InitializeAsync(ctx, CancellationToken.None);

        var scope = new JunkScope(new[] { JunkKind.Temp }, Array.Empty<JunkBrowserTarget>());
        var item = Assert.Single(await Scan(service, scope));

        Assert.Equal(JunkKind.Temp, item.Kind);
        Assert.Equal(tempDir, item.Target);
        Assert.True(item.EstimatedSizeBytes > 0);
    }

    [Fact]
    public async Task Scan_RepeatedRecycleBin_EmitsOnceHighAndDefaultSelected()
    {
        var recycleBin = new FakeRecycleBin { Size = 2048 };
        var ctx = new FakeModuleContext();
        var service = new CleanupService(recycleBin, new FakeProcessQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var scope = new JunkScope(new[] { JunkKind.RecycleBin, JunkKind.RecycleBin }, Array.Empty<JunkBrowserTarget>());
        var item = Assert.Single(await Scan(service, scope));

        Assert.Equal(SafetyLevel.High, item.Verdict.Level);
        Assert.True(item.DefaultSelected);
        Assert.Equal(2048, item.EstimatedSizeBytes);
    }

    [Fact]
    public async Task Scan_ChromeCache_FoundBrowserItemAndDefaultSelected()
    {
        // 使用冷门 Profile 编号，避免触碰真实 Chrome 配置
        var profileRoot = Path.Combine(
            _localAppData, "Google", "Chrome", "User Data", "Profile 77");
        var cacheDir = Path.Combine(profileRoot, "Cache");
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, "f.tmp"), "x");
        _createdRoots.Add(profileRoot);

        var ctx = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var scope = new JunkScope(
            Array.Empty<JunkKind>(),
            new[]
            {
                new JunkBrowserTarget(JunkBrowser.Chrome, new[] { JunkKind.BrowserCache })
            });
        var items = await Scan(service, scope);

        // 缓存子目录已扩展（Code Cache/DawnCache/ShaderCache 等），真实 Chrome 配置可能贡献多项；
        // 断言测试 Profile 的缓存被收录且全部为可默认勾选的浏览器缓存项
        Assert.NotEmpty(items);
        Assert.All(items, i => Assert.Equal(JunkBrowser.Chrome, i.Browser));
        Assert.All(items, i => Assert.Equal(JunkKind.BrowserCache, i.Kind));
        Assert.All(items, i => Assert.True(i.DefaultSelected));
        Assert.Contains(items, i => i.Target == cacheDir);
    }

    [Fact]
    public async Task Scan_FirefoxCache_Found()
    {
        var profileRoot = Path.Combine(
            _appData, "Mozilla", "Firefox", "Profiles", "winspace-custom-" + Guid.NewGuid().ToString("N"));
        var cacheDir = Path.Combine(profileRoot, "cache2");
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, "f.tmp"), "x");
        _createdRoots.Add(profileRoot);

        var ctx = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var scope = new JunkScope(
            Array.Empty<JunkKind>(),
            new[]
            {
                new JunkBrowserTarget(JunkBrowser.Firefox, new[] { JunkKind.BrowserCache })
            });
        var item = Assert.Single(await Scan(service, scope));

        Assert.Equal(JunkBrowser.Firefox, item.Browser);
        Assert.Equal(cacheDir, item.Target);
    }

    [Fact]
    public async Task Enqueue_BrowserRunningWithoutKill_Throws()
    {
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new ProcessInfo(1, "chrome", null));

        var ctx = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes);
        await service.InitializeAsync(ctx, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<BrowserRunningException>(
            () => service.EnqueueCleanAsync(
                new[] { BrowserItem(JunkBrowser.Chrome) },
                new CleanOptions(KillRunningBrowsers: false),
                null,
                CancellationToken.None));
        Assert.Contains("Chrome", ex.RunningBrowsers);
    }

    [Fact]
    public async Task Enqueue_BrowserRunningWithKill_AddsKillAction()
    {
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new ProcessInfo(1, "chrome", null));

        var ctx = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), processes);
        await service.InitializeAsync(ctx, CancellationToken.None);

        await service.EnqueueCleanAsync(
            new[] { BrowserItem(JunkBrowser.Chrome) },
            new CleanOptions(KillRunningBrowsers: true),
            null,
            CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.Equal(ActionKind.KillProcess, plan.Actions[0].Kind);
    }

    [Fact]
    public async Task Enqueue_RecycleBinItem_ActionTargetIsVirtualConstant()
    {
        var ctx = new FakeModuleContext();
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var item = new JunkItem(
            Guid.NewGuid(),
            JunkKind.RecycleBin,
            Browser: null,
            WindowsOperationExecutor.RecycleBinTarget,
            new SafetyVerdict(SafetyLevel.High, "r", Array.Empty<string>()),
            512,
            DefaultSelected: true,
            "回收站");

        await service.EnqueueCleanAsync(
            new[] { item },
            new CleanOptions(false),
            null,
            CancellationToken.None);

        var action = Assert.Single(ctx.Queue.Plans).Actions[^1];
        Assert.Equal(WindowsOperationExecutor.RecycleBinTarget, action.Target);
        Assert.Equal(ActionKind.Purge, action.Kind);
    }

    [Fact]
    public async Task Enqueue_EmptyItems_Throws()
    {
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        await Assert.ThrowsAsync<JunkItemsEmptyException>(
            () => service.EnqueueCleanAsync(
                Array.Empty<JunkItem>(),
                new CleanOptions(false),
                null,
                CancellationToken.None));
    }

    [Fact]
    public async Task Enqueue_PreviewCancelled_FalseAndSkipsQueue()
    {
        var ctx = new FakeModuleContext();
        ctx.TrustStub.Confirmed = false;
        var service = new CleanupService(new FakeRecycleBin(), new FakeProcessQuery());
        await service.InitializeAsync(ctx, CancellationToken.None);

        var result = await service.EnqueueCleanAsync(
            new[] { BrowserItem(JunkBrowser.Edge) },
            new CleanOptions(false),
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(ctx.Queue.Plans);
    }
}
