using SysMgr.Core.Operations;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class KnownFolderConflictTests
{
    private static readonly Guid Folder = Guid.NewGuid();
    private const string Original = @"C:\profile\Documents";
    private const string Destination = @"D:\Documents";
    private static OperationAction Action() => new(ActionKind.RedirectKnownFolder, null, null, null, null,
        Folder.ToString(), null, Original, Destination, null, null);

    [Theory]
    [InlineData(null)]
    [InlineData(@"E:\user-choice")]
    public async Task ExecutorPreservesChangedOrUnavailableCurrentPath(string? current)
    {
        var folders = new FakeKnownFolder();
        if (current is not null) folders.Paths[Folder] = current;
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!,
            new FakeRecycleBin(), null!, new FakeProcessQuery(), folders);
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(Action(), null, CancellationToken.None));
        Assert.Empty(folders.Redirected);
        Assert.Equal(current, folders.GetPath(Folder));
    }

    [Fact]
    public async Task ExecutorAcceptsEquivalentPathAndRejectsMissingOriginal()
    {
        var folders = new FakeKnownFolder();
        folders.Paths[Folder] = @"c:\profile\folder\..\Documents\";
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!,
            new FakeRecycleBin(), null!, new FakeProcessQuery(), folders);
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(Action() with { OriginalValue = null }, null, CancellationToken.None));
        await executor.ExecuteAsync(Action(), null, CancellationToken.None);
        Assert.Equal(Destination, folders.GetPath(Folder));
        Assert.Single(folders.Redirected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PersistedRollbackOnlyRestoresItsOwnSetting(int state)
    {
        using var ws = new TempWorkspace();
        var folders = new FakeKnownFolder();
        folders.Paths[Folder] = Original;
        var engine = new FileRollbackEngine(ws.Root, new FakeRegistry(), folders);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "save location", SafetyLevel.Medium, [Action()], false, true);
        var snapshot = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        var current = state == 0 ? Destination : state == 1 ? Original : @"E:\later-user-choice";
        folders.Paths[Folder] = current;
        await engine.RecordActionCompletedAsync(snapshot, 0, Action(), CancellationToken.None);
        var restarted = new FileRollbackEngine(ws.Root, new FakeRegistry(), folders);
        var result = await restarted.RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(state != 2, result.Success);
        Assert.Equal(state == 2 ? current : Original, folders.GetPath(Folder));
        Assert.Equal(state == 0 ? 1 : 0, folders.Redirected.Count);
        if (state == 2)
        {
            Assert.NotEmpty(result.Conflicts);
            Assert.True(File.Exists(result.FailureReportPath));
        }
    }

    [Fact]
    public async Task RollbackWithoutCompletionReceiptPreservesEvenThePlannedDestination()
    {
        using var ws = new TempWorkspace();
        var folders = new FakeKnownFolder();
        folders.Paths[Folder] = Original;
        var engine = new FileRollbackEngine(ws.Root, new FakeRegistry(), folders);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "save location", SafetyLevel.Medium, [Action()], false, true);
        await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        // 可能是外部改写，也可能是改写后、完成记录落盘前退出，不能仅凭路径值推断归属。
        folders.Paths[Folder] = Destination;
        var result = await engine.RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Empty(folders.Redirected);
        Assert.Equal(Destination, folders.GetPath(Folder));
        Assert.Contains(result.Conflicts, message => message.Contains("完成记录"));
    }
}
