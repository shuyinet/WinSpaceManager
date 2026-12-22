using SysMgr.Core.Operations;
using SysMgr.Core.SystemAccess;
using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using Xunit;
namespace SysMgr.Modules.Tests;
public sealed class SystemCacheExecutionTests
{
    [Fact]
    public async Task StreamingPurgePreservesLinkedChildAndItsExternalContents()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("cache");
        var externalFile = ws.CreateFile("external/keep.txt", "keep");
        var removable = ws.CreateFile("cache/remove.tmp", "delete");
        var alias = Path.Combine(root, "linked");
        new LinkManager().CreateJunction(alias, Path.GetDirectoryName(externalFile)!);
        try
        {
            var reports = new List<SysMgr.Core.Queue.OperationProgress>();
            var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, null!, null!);
            await executor.ExecuteAsync(new OperationAction(ActionKind.Purge, root, null, null, null, null, null, null, null, null, null),
                new InlineProgress(reports), CancellationToken.None);
            Assert.False(File.Exists(removable));
            Assert.Equal("keep", File.ReadAllText(externalFile));
            Assert.True(Directory.Exists(alias));
            Assert.Contains(reports, report => report.Warning is not null && report.Warning.Contains(alias));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task StreamingPurgeCleansMixedEntriesAndPreservesExcludedSubtree()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("cache");
        var excluded = ws.CreateFile("cache/keep/settings.json", "keep");
        for (var i = 0; i < 600; i++)
        {
            ws.CreateFile($"cache/file-{i}.tmp", "delete");
            ws.CreateFile($"cache/nested-{i % 7}/file-{i}.tmp", "delete");
        }
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, null!, null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.Purge, root, null, null, null, null, null, null, null, null, null,
            ExcludedPaths: [Path.GetDirectoryName(excluded)!]), new InlineProgress(reports), CancellationToken.None);
        Assert.Equal(Path.GetFullPath(excluded), Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories)));
        Assert.Equal("keep", File.ReadAllText(excluded));
        Assert.DoesNotContain(reports, report => report.Warning is not null);
        Assert.Single(Directory.GetDirectories(root));
    }

    private sealed class InlineProgress(List<SysMgr.Core.Queue.OperationProgress> results) : IProgress<SysMgr.Core.Queue.OperationProgress>
    {
        public void Report(SysMgr.Core.Queue.OperationProgress value) => results.Add(value);
    }

    [Fact]
    public async Task LockedFileIsReportedWhileOtherFilesAreCleaned()
    {
        using var ws = new TempWorkspace();
        var locked = ws.CreateFile("cache/locked.tmp", "keep locked");
        var removable = ws.CreateFile("cache/removable.tmp", "delete this");
        using var handle = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, null!, null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.Purge, Path.GetDirectoryName(locked), null, null, null, null, null, null, null, null, null),
            new InlineProgress(reports), CancellationToken.None);
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(removable));
        var report = Assert.Single(reports.Where(report => report.Warning is not null));
        Assert.Contains(Path.GetFullPath(locked), report.Warning);
        Assert.Contains("1 个项目", report.Warning);
    }

    [Fact]
    public async Task IntentionalExclusionDoesNotBecomeFailureWarning()
    {
        using var ws = new TempWorkspace();
        var excluded = ws.CreateFile("cache/excluded.tmp", "keep");
        var removable = ws.CreateFile("cache/removable.tmp", "delete");
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, null!, null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.Purge, Path.GetDirectoryName(excluded), null, null, null, null, null, null, null, null, null,
            ExcludedPaths: [excluded]), new InlineProgress(reports), CancellationToken.None);
        Assert.True(File.Exists(excluded));
        Assert.False(File.Exists(removable));
        Assert.DoesNotContain(reports, report => report.Warning is not null);
    }

    [Theory]
    [InlineData(ServiceState.Running)]
    [InlineData(ServiceState.Other)]
    [InlineData(ServiceState.Stopped)]
    public async Task ServiceStateIsCheckedImmediatelyBeforeDeletion(ServiceState state)
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("cache.tmp", "keep unless stopped");
        var services = new FakeServiceQuery();
        services.Services.Add(new ServiceInfo("wuauserv", "Windows Update", null, state));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), services, null!, new FakeRecycleBin(), null!, null!, null!);
        var action = new OperationAction(ActionKind.Purge, file, null, null, null, null, null, null, null, null, null,
            RequiredStoppedServices: new[] { "WUAUSERV" });
        if (state == ServiceState.Stopped)
        {
            await executor.ExecuteAsync(action, null, CancellationToken.None);
            Assert.False(File.Exists(file));
        }
        else
        {
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.Equal("keep unless stopped", File.ReadAllText(file));
        }
        Assert.Empty(services.Stopped);
    }
}
