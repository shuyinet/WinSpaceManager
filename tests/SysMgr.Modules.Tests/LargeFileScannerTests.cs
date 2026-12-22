using SysMgr.Modules.Migration;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class LargeFileScannerTests : IDisposable
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FileSymbolicLinksReportUnscannedScopeUnlessExcluded(bool broken, bool excluded)
    {
        using var ws = new Fakes.TempWorkspace();
        var scan = ws.CreateDirectory("scan");
        var readable = ws.CreateFile("scan/readable.zip", "readable");
        var outside = Path.Combine(ws.Root, "outside.zip");
        if (!broken) File.WriteAllText(outside, "outside retained");
        var alias = Path.Combine(scan, "linked.zip");
        File.CreateSymbolicLink(alias, outside);
        try
        {
            var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "settings.json"));
            await config.UpdateAsync("app", new { ExcludePaths = excluded ? alias : "" }, CancellationToken.None);
            var service = new SysMgr.Modules.CSlim.CSlimService(new Fakes.FakeRegistry(), new Fakes.FakeKnownFolder());
            await service.InitializeAsync(new Fakes.FakeModuleContext { Config = config }, CancellationToken.None);
            var results = new List<SysMgr.Modules.CSlim.LargeFileItem>();
            var reports = new List<SysMgr.Modules.ScanProgress>();
            await foreach (var item in service.FindLargeFilesAsync(scan, 1, new InlineScanProgress(reports.Add), CancellationToken.None)) results.Add(item);
            Assert.Equal(Path.GetFullPath(readable), Assert.Single(results).Path);
            var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.Equal(excluded ? 0 : 1, final.UnreadableCount);
            if (!excluded) Assert.Contains(alias, Assert.Single(final.UnreadableSamples!));
            var listed = await new LargeFileScanner().ScanWithReportAsync(scan, 1, null, CancellationToken.None, excluded ? [alias] : []);
            Assert.Equal(Path.GetFullPath(readable), Assert.Single(listed.Entries).Path);
            Assert.Equal(excluded ? 0 : 1, listed.UnreadableCount);
            if (!excluded) Assert.Contains(alias, Assert.Single(listed.Samples));
            if (broken) Assert.False(File.Exists(outside));
            else Assert.Equal("outside retained", File.ReadAllText(outside));
            Assert.True(File.GetAttributes(alias).HasFlag(FileAttributes.ReparsePoint));
        }
        finally { File.Delete(alias); }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("file")]
    [InlineData("root")]
    public async Task SavedExclusionsSkipOnlyTheirPathBoundary(string mode)
    {
        using var ws = new Fakes.TempWorkspace();
        var root = ws.CreateDirectory("scan");
        var retained = ws.CreateFile("scan/private/data.zip", "private");
        var neighbor = ws.CreateFile("scan/private-other/data.zip", "neighbor");
        var exclusion = mode switch { "root" => root, "file" => retained, _ => Path.GetDirectoryName(retained)! };
        var report = await new LargeFileScanner().ScanWithReportAsync(root, 1, null, CancellationToken.None, [exclusion]);
        if (mode == "root") Assert.Empty(report.Entries);
        else Assert.Equal(Path.GetFullPath(neighbor), Assert.Single(report.Entries).Path);
        Assert.Equal(0, report.UnreadableCount);
        Assert.Equal("private", File.ReadAllText(retained));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootOrAncestorReplacedAtProgressDoesNotReturnSuccessfulResults(bool ancestor)
    {
        using var ws = new Fakes.TempWorkspace();
        var source = ws.CreateDirectory("scan");
        var scan = ancestor ? ws.CreateDirectory("scan/nested") : source;
        var external = ws.CreateDirectory("external");
        var externalScan = ancestor ? ws.CreateDirectory("external/nested") : external;
        var held = Path.Combine(ws.Root, "original-scan");
        for (var i = 0; i < 201; i++)
        {
            File.WriteAllText(Path.Combine(scan, i + ".zip"), "data");
            File.WriteAllText(Path.Combine(externalScan, i + ".zip"), "outside data");
        }
        var replaced = false;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => new LargeFileScanner().ScanWithReportAsync(scan, 1,
                new ImmediateProgress(count =>
                {
                    // Windows keeps an ancestor locked while the nested enumerator is open.
                    if (count != (ancestor ? 201 : 200) || replaced) return;
                    Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(source)));
                    Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(held)));
                    Directory.Move(source, held);
                    new SysMgr.Infra.LinkManager().CreateJunction(source, external);
                    replaced = true;
                }), CancellationToken.None));
            Assert.True(replaced);
            Assert.Equal(201, Directory.GetFiles(ancestor ? Path.Combine(held, "nested") : held).Length);
            Assert.Equal("outside data", File.ReadAllText(Path.Combine(externalScan, "200.zip")));
        }
        finally { if (replaced) Directory.Delete(source, recursive: false); }
    }

    [Fact]
    public async Task ProgressIsMonotonicAndFinalCountIsReportedOnce()
    {
        for (var index = 0; index < 400; index++)
            File.WriteAllText(Path.Combine(_root, $"sample-{index}.zip"), "data");
        var reports = new List<int>();
        var report = await new LargeFileScanner().ScanWithReportAsync(_root, 1,
            new ImmediateProgress(reports.Add), CancellationToken.None);
        Assert.Equal(400, report.Entries.Count);
        Assert.Equal(200, reports[0]);
        Assert.Equal(400, reports[^1]);
        Assert.Equal(1, reports.Count(count => count == 400));
        Assert.True(reports.Zip(reports.Skip(1)).All(pair => pair.First < pair.Second));
    }

    [Fact]
    public async Task FinalProgressCancellationDoesNotReturnSuccessfulResults()
    {
        File.WriteAllText(Path.Combine(_root, "sample.zip"), "data");
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LargeFileScanner().ScanWithReportAsync(
            _root, 1, new ImmediateProgress(_ => cancellation.Cancel()), cancellation.Token));
    }

    [Fact]
    public async Task EqualSizedResultsHaveStablePathOrder()
    {
        foreach (var name in new[] { "z.zip", "b.zip", "a.zip" })
            File.WriteAllText(Path.Combine(_root, name), "data");
        var report = await new LargeFileScanner().ScanWithReportAsync(_root, 1, null, CancellationToken.None);
        Assert.Equal(new[] { "a.zip", "b.zip", "z.zip" }, report.Entries.Select(entry => entry.Name));
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Recovery")]
    [InlineData("Program Files")]
    public async Task NestedUserDirectoryWithSystemNameIsStillScanned(string name)
    {
        var policyDirectory = Path.Combine(_root, name);
        var userDirectory = Path.Combine(_root, "documents", name);
        Directory.CreateDirectory(policyDirectory);
        Directory.CreateDirectory(userDirectory);
        File.WriteAllText(Path.Combine(policyDirectory, "excluded.zip"), "excluded");
        var included = Path.Combine(userDirectory, "user.zip");
        File.WriteAllText(included, "user data");
        var report = await new LargeFileScanner().ScanWithReportAsync(_root, 1, null, CancellationToken.None);
        Assert.Equal(included, Assert.Single(report.Entries).Path);
        Assert.Equal(0, report.UnreadableCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedDirectoryEnumerationFindsNestedFileAndSkipsLinkedChild(bool excluded)
    {
        var scan = Path.Combine(_root, "scan");
        Directory.CreateDirectory(Path.Combine(scan, "nested"));
        File.WriteAllText(Path.Combine(scan, "nested", "data.zip"), "sample");
        var external = Path.Combine(_root, "external");
        Directory.CreateDirectory(external);
        var outside = Path.Combine(external, "private.zip");
        File.WriteAllText(outside, "outside sample");
        var alias = Path.Combine(scan, "linked");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, external);
        try
        {
            var service = new SysMgr.Modules.CSlim.CSlimService(new Fakes.FakeRegistry(), new Fakes.FakeKnownFolder());
            var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(_root, "settings.json"));
            await config.UpdateAsync("app", new { ExcludePaths = excluded ? alias : "" }, CancellationToken.None);
            await service.InitializeAsync(new Fakes.FakeModuleContext { Config = config }, CancellationToken.None);
            var results = new List<SysMgr.Modules.CSlim.LargeFileItem>();
            var reports = new List<SysMgr.Modules.ScanProgress>();
            await foreach (var item in service.FindLargeFilesAsync(scan, 1, new InlineScanProgress(reports.Add), CancellationToken.None)) results.Add(item);
            Assert.Equal("data.zip", Path.GetFileName(Assert.Single(results).Path));
            var final = Assert.Single(reports.Where(report => report.Phase == SysMgr.Modules.ScanPhase.Done));
            Assert.Equal(excluded ? 0 : 1, final.UnreadableCount);
            if (excluded) Assert.Empty(final.UnreadableSamples!);
            else Assert.Contains(alias, Assert.Single(final.UnreadableSamples!));
            var report = await new LargeFileScanner().ScanWithReportAsync(scan, 1, null, CancellationToken.None, excluded ? [alias] : []);
            Assert.Equal("data.zip", Assert.Single(report.Entries).Name);
            Assert.Equal(excluded ? 0 : 1, report.UnreadableCount);
            if (excluded) Assert.Empty(report.Samples);
            else Assert.Contains(alias, Assert.Single(report.Samples));
            Assert.Equal("outside sample", File.ReadAllText(outside));
        }
        finally { Directory.Delete(alias, recursive: false); }
    }

    private sealed class InlineScanProgress(Action<SysMgr.Modules.ScanProgress> report) : IProgress<SysMgr.Modules.ScanProgress>
    {
        public void Report(SysMgr.Modules.ScanProgress value) => report(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableLocationReportsRootFailureOrPartialCoverage(bool child)
    {
        var root = Path.Combine(_root, "denied");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "data.zip"), "sample");
        var directory = new DirectoryInfo(root);
        var original = System.IO.FileSystemAclExtensions.GetAccessControl(directory);
        var sddl = original.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
        var denied = System.IO.FileSystemAclExtensions.GetAccessControl(directory);
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        denied.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny));
        System.IO.FileSystemAclExtensions.SetAccessControl(directory, denied);
        try
        {
            if (child)
            {
                File.WriteAllText(Path.Combine(_root, "readable.zip"), "readable sample");
                var report = await new LargeFileScanner().ScanWithReportAsync(_root, 1, null, CancellationToken.None);
                Assert.Equal("readable.zip", Assert.Single(report.Entries).Name);
                Assert.Equal(1, report.UnreadableCount);
                Assert.Contains(root, Assert.Single(report.Samples));
                var reports = new List<SysMgr.Modules.ScanProgress>();
                var streamService = new SysMgr.Modules.CSlim.CSlimService(new Fakes.FakeRegistry(), new Fakes.FakeKnownFolder());
                var streamed = new List<SysMgr.Modules.CSlim.LargeFileItem>();
                await foreach (var item in streamService.FindLargeFilesAsync(_root, 1, new InlineScanProgress(reports.Add), CancellationToken.None))
                    streamed.Add(item);
                Assert.Equal("readable.zip", Path.GetFileName(Assert.Single(streamed).Path));
                var final = Assert.Single(reports.Where(value => value.Phase == SysMgr.Modules.ScanPhase.Done));
                Assert.True(final.UnreadableCount > 0);
                Assert.Contains(final.UnreadableSamples!, sample => sample.Contains(root));
                Assert.True(final.UnreadableSamples!.Count <= 10);
                return;
            }
            await Assert.ThrowsAsync<IOException>(() => new LargeFileScanner().ScanAsync(root, 1, null, CancellationToken.None));
            var service = new SysMgr.Modules.CSlim.CSlimService(new Fakes.FakeRegistry(), new Fakes.FakeKnownFolder());
            await Assert.ThrowsAsync<IOException>(async () =>
            {
                await foreach (var item in service.FindLargeFilesAsync(root, 1, null, CancellationToken.None)) { }
            });
        }
        finally
        {
            var restore = new System.Security.AccessControl.DirectorySecurity();
            restore.SetSecurityDescriptorSddlForm(sddl, System.Security.AccessControl.AccessControlSections.Access);
            restore.SetAccessRuleProtection(original.AreAccessRulesProtected, true);
            System.IO.FileSystemAclExtensions.SetAccessControl(directory, restore);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidRootDoesNotMasqueradeAsEmptyScan(bool isFile)
    {
        var root = Path.Combine(_root, "invalid-root");
        if (isFile) File.WriteAllText(root, "file instead of directory");
        var scanner = new LargeFileScanner();
        var service = new SysMgr.Modules.CSlim.CSlimService(new Fakes.FakeRegistry(), new Fakes.FakeKnownFolder());
        async Task DrainService()
        {
            await foreach (var item in service.FindLargeFilesAsync(root, 1, null, CancellationToken.None)) { }
        }
        if (isFile)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => scanner.ScanAsync(root, 1, null, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(DrainService);
            Assert.Equal("file instead of directory", File.ReadAllText(root));
        }
        else
        {
            await Assert.ThrowsAnyAsync<IOException>(() => scanner.ScanAsync(root, 1, null, CancellationToken.None));
            await Assert.ThrowsAnyAsync<IOException>(DrainService);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScanRejectsLinkedRootOrAncestor(bool ancestor)
    {
        var real = Path.Combine(_root, "real");
        var nested = Path.Combine(real, "nested");
        Directory.CreateDirectory(nested);
        var data = Path.Combine(nested, "data.zip");
        File.WriteAllText(data, "external sample");
        var alias = Path.Combine(_root, "alias");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, ancestor ? real : nested);
        var scanRoot = ancestor ? Path.Combine(alias, "nested") : alias;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => new LargeFileScanner().ScanAsync(scanRoot, 1, null, CancellationToken.None));
            var service = new SysMgr.Modules.CSlim.CSlimService(new Fakes.FakeRegistry(), new Fakes.FakeKnownFolder());
            await Assert.ThrowsAsync<IOException>(async () =>
            {
                await foreach (var item in service.FindLargeFilesAsync(scanRoot, 1, null, CancellationToken.None)) { }
            });
            Assert.Equal("external sample", File.ReadAllText(data));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task ScanRejectsRelativeRoot()
        => await Assert.ThrowsAsync<ArgumentException>(() => new LargeFileScanner().ScanAsync("relative-folder", 1, null, CancellationToken.None));

    private sealed class ImmediateProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    [Fact]
    public async Task FlatDirectoryScanStopsWhenProgressRequestsCancellation()
    {
        for (var i = 0; i < 1000; i++) File.WriteAllBytes(Path.Combine(_root, $"sample-{i}.zip"), [1]);
        using var cancellation = new CancellationTokenSource();
        var reported = 0;
        var progress = new ImmediateProgress(value => { reported = value; cancellation.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new LargeFileScanner().ScanAsync(_root, 1, progress, cancellation.Token));
        Assert.Equal(200, reported);
        Assert.Equal(1000, Directory.GetFiles(_root).Length);
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "WinSpaceScanner-" + Guid.NewGuid());

    public LargeFileScannerTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ScanFiltersProtectedPathsAndOrdersBySize()
    {
        File.WriteAllBytes(Path.Combine(_root, "small.zip"), new byte[4]);
        File.WriteAllBytes(Path.Combine(_root, "large.mp4"), new byte[32]);
        File.WriteAllBytes(Path.Combine(_root, "medium.zip"), new byte[16]);
        File.WriteAllBytes(Path.Combine(_root, "unknown.xyz"), new byte[64]);
        Directory.CreateDirectory(Path.Combine(_root, "Windows"));
        File.WriteAllBytes(Path.Combine(_root, "Windows", "system.zip"), new byte[128]);
        var results = await new LargeFileScanner().ScanAsync(_root, 8, null, CancellationToken.None);
        Assert.Equal(new[] { "unknown.xyz", "large.mp4", "medium.zip" }, results.Select(x => x.Name));
        Assert.Equal(LargeFileCategory.Other, results[0].Category);
    }

    [Fact]
    public async Task LargeFilesWithoutRecognizedExtensionRemainDiscoverable()
    {
        File.WriteAllBytes(Path.Combine(_root, "database.sqlite"), new byte[20]);
        File.WriteAllBytes(Path.Combine(_root, "no-extension"), new byte[30]);
        var results = await new LargeFileScanner().ScanAsync(_root, 10, null, CancellationToken.None);
        Assert.Equal(new[] { "no-extension", "database.sqlite" }, results.Select(item => item.Name));
        Assert.All(results, item => Assert.Equal(LargeFileCategory.Other, item.Category));
    }

    [Fact]
    public async Task ScanHonorsCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new LargeFileScanner().ScanAsync(_root, 1, null, cts.Token));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
