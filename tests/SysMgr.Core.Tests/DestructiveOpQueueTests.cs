using SysMgr.Core.Logging;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Core.Tests.Fakes;
using Xunit;

namespace SysMgr.Core.Tests;

public sealed class DestructiveOpQueueTests
{
    [Fact]
    public async Task WaitingPlanKeepsReadOnlySnapshotOfActionsAndNestedConditions()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var executions = 0;
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: _ =>
        {
            if (Interlocked.Increment(ref executions) != 1) return;
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test gate timeout");
        }));
        var first = h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge)), null, CancellationToken.None);
        Task<OperationResult>? second = null;
        var excluded = new List<string> { @"C:\cache\keep" };
        var services = new List<string> { "service" };
        var processes = new List<string> { "editor.exe" };
        var original = Action(ActionKind.Purge) with { Target = @"C:\cache", ExcludedPaths = excluded,
            RequiredStoppedServices = services, RequiredStoppedProcessImages = processes };
        var actions = new List<OperationAction> { original };
        var plan = Plan() with { Actions = actions };
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = h.Queue.EnqueueAsync(plan, null, CancellationToken.None);
            excluded.Clear(); services.Clear(); processes.Clear();
            actions.Clear(); actions.Add(original with { Target = @"C:\different" });
            var stored = h.Queue.Find(plan.PlanId)!;
            Assert.Throws<NotSupportedException>(() => ((IList<OperationAction>)stored.Actions).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<string>)stored.Actions[0].ExcludedPaths!).Clear());
        }
        finally { release.Set(); }
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(10))).Success);
        Assert.True((await second!.WaitAsync(TimeSpan.FromSeconds(10))).Success);
        var executed = h.Executor.ExecutedActions[1];
        Assert.Equal(@"C:\cache", executed.Target);
        Assert.Equal(@"C:\cache\keep", Assert.Single(executed.ExcludedPaths!));
        Assert.Equal("service", Assert.Single(executed.RequiredStoppedServices!));
        Assert.Equal("editor.exe", Assert.Single(executed.RequiredStoppedProcessImages!));
        Assert.Equal(executed, Assert.Single(h.Queue.Find(plan.PlanId)!.Actions));
    }

    [Fact]
    public async Task PreconditionRejectionDoesNotReportIrreversibleChanges()
    {
        using var h = CreateHarness(new FakeOperationExecutor(failAt: 0,
            exception: new OperationPreconditionFailedException("Browser still running")));
        var file = h.Workspace.CreateFile("untouched.tmp", "preserved");
        var result = await h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge) with { Target = file }), null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.False(result.RequiresManualRecovery);
        Assert.Empty(result.Warnings!);
        Assert.Equal("preserved", File.ReadAllText(file));
        Assert.Contains("Browser still running", result.Error);
    }

    private sealed class InlineProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    { public void Report(OperationProgress value) => report(value); }

    [Fact]
    public async Task CancellationAtRestoreStartedNotificationDoesNotInterruptRecovery()
    {
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: action => File.Delete(action.Target!)));
        var source = h.Workspace.CreateFile("restore.txt", "original");
        var plan = Plan(true, Action() with { Target = source });
        Assert.True((await h.Queue.EnqueueAsync(plan, null, CancellationToken.None)).Success);
        Assert.False(File.Exists(source));
        using var cancellation = new CancellationTokenSource();
        var result = await h.Queue.RestoreAsync(plan.PlanId, new InlineProgress(progress =>
        {
            if (progress.Stage == OperationStage.RollingBack) cancellation.Cancel();
        }), cancellation.Token);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.True(result.Success);
        Assert.Equal("original", File.ReadAllText(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalRestoreWaitsForActiveExecutionAndCanBeCanceledWhileWaiting(bool cancelRestore)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: action =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test gate timeout");
            File.Delete(action.Target!);
        }));
        var file = h.Workspace.CreateFile("restore-source.txt", "original sample");
        var plan = Plan(true, Action() with { Target = file });
        var operation = h.Queue.EnqueueAsync(plan, null, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        Task<RollbackResult>? restore = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            restore = h.Queue.RestoreAsync(plan.PlanId, cancellation.Token);
            Assert.False(restore.IsCompleted);
            if (cancelRestore)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore.WaitAsync(TimeSpan.FromSeconds(2)));
            }
        }
        finally { release.Set(); }
        Assert.True((await operation.WaitAsync(TimeSpan.FromSeconds(10))).Success);
        if (cancelRestore) Assert.False(File.Exists(file));
        else
        {
            Assert.True((await restore!.WaitAsync(TimeSpan.FromSeconds(10))).Success);
            Assert.Equal("original sample", File.ReadAllText(file));
        }
        var history = new List<RollbackEntry>();
        await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Equal(cancelRestore ? SnapshotStatus.Committed : SnapshotStatus.RolledBack, Assert.Single(history).Status);
    }

    [Fact]
    public async Task FailedPurgeReportsThatDeletedDataCannotBeRestored()
    {
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: action =>
        {
            File.Delete(action.Target!);
            throw new IOException("Stopped after partial cleanup");
        }));
        var file = h.Workspace.CreateFile("cache.tmp", "temporary sample");
        var result = await h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge) with { Target = file }), null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.False(File.Exists(file));
        Assert.True(result.RequiresManualRecovery);
        Assert.Contains("无备份", result.Error);
        Assert.Contains("不能由自动回滚还原", result.Error);
        var history = new List<RollbackEntry>();
        await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Equal(SnapshotStatus.RolledBackWithLimitations, Assert.Single(history).Status);
    }

    [Fact]
    public async Task CompletedPlanCacheIsBoundedWithoutRemovingDiskHistory()
    {
        using var h = CreateHarness();
        var plans = Enumerable.Range(0, 66).Select(_ => Plan(true)).ToArray();
        foreach (var plan in plans)
            Assert.True((await h.Queue.EnqueueAsync(plan, null, CancellationToken.None)).Success);
        Assert.Null(h.Queue.Find(plans[0].PlanId));
        Assert.Null(h.Queue.Find(plans[1].PlanId));
        foreach (var plan in plans.Skip(2)) AssertPlanSnapshot(plan, h.Queue.Find(plan.PlanId));
        var history = new List<RollbackEntry>();
        await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Equal(66, history.Count);
    }

    [Fact]
    public async Task ActivePlanCannotBeSubmittedTwice()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: _ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test gate timeout");
        }));
        var plan = Plan(true, Action(ActionKind.Purge));
        var first = h.Queue.EnqueueAsync(plan, null, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<InvalidOperationException>(() => h.Queue.EnqueueAsync(plan, null, CancellationToken.None));
            AssertPlanSnapshot(plan, h.Queue.Find(plan.PlanId));
        }
        finally { release.Set(); }
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(10))).Success);
        Assert.Single(h.Executor.ExecutedActions);
    }

    private sealed class ThrowingProgress : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => throw new InvalidOperationException("Display observer unavailable");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialWarningReachesResultAndLogWithoutWorkingProgressSubscriber(bool observerFails)
    {
        using var h = CreateHarness(new FakeOperationExecutor { Warning = "sample locked file retained" });
        var result = await h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge)), observerFails ? new ThrowingProgress() : null, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("sample locked file retained", Assert.Single(result.Warnings!));
        var log = File.ReadAllText(Path.Combine(h.Workspace.Root, "history.jsonl"));
        Assert.Contains("Partial", log);
        Assert.Contains("sample locked file retained", log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrokenProgressCannotPreventCommitOrRollback(bool executionFails)
    {
        using var h = CreateHarness(executionFails ? new FakeOperationExecutor(failAt: 0) : new FakeOperationExecutor());
        var result = await h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge)), new ThrowingProgress(), CancellationToken.None);
        Assert.Equal(!executionFails, result.Success);
        var history = new List<RollbackEntry>();
        await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Equal(executionFails ? SnapshotStatus.RolledBackWithLimitations : SnapshotStatus.Committed, Assert.Single(history).Status);
        if (executionFails) Assert.Equal(result.PlanId, result.RollbackOpId);
    }

    private static OperationAction Action(ActionKind kind = ActionKind.DeleteFile) => new(
        kind, @"C:\foo", null, 10, null, null, null, null, null, null, null);

    private static OperationPlan Plan(
        bool confirmed = true,
        params OperationAction[] actions) => new(
        Guid.NewGuid(), "cleanup", "FR-CLEAN-01", "测试",
        SafetyLevel.High, actions, PreviewRequired: true, UserConfirmed: confirmed);

    private sealed record Harness(
        DestructiveOpQueue Queue,
        FileRollbackEngine Engine,
        FakeOperationExecutor Executor,
        OperationLogger Logger,
        TempWorkspace Workspace) : IDisposable
    {
        public void Dispose()
        {
            Workspace.Dispose();
        }
    }

    private static Harness CreateHarness(FakeOperationExecutor? executor = null)
    {
        var ws = new TempWorkspace();
        var logger = new OperationLogger(Path.Combine(ws.Root, "history.jsonl"));
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var exec = executor ?? new FakeOperationExecutor();
        var queue = new DestructiveOpQueue(engine, exec, logger);
        return new Harness(queue, engine, exec, logger, ws);
    }

    [Fact]
    public async Task ReturnedRollbackConflictReachesResultLogAndHistory()
    {
        using var h = CreateHarness(new FakeOperationExecutor(failAt: 0, beforeExecute: action => File.WriteAllText(action.Target!, "new data")));
        var target = h.Workspace.CreateFile("conflict.txt", "keep existing");
        var action = new OperationAction(ActionKind.DeleteFile, target, null, 0, null, null, null, null, null, null, null);
        var result = await h.Queue.EnqueueAsync(Plan(true, action), null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains(target, result.Error);
        Assert.Contains("回滚失败", result.Error);
        Assert.True(result.RequiresManualRecovery);
        Assert.Equal("new data", File.ReadAllText(target));
        var history = new List<RollbackEntry>();
        await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Equal(SnapshotStatus.FailedNeedsManual, Assert.Single(history).Status);
        var log = File.ReadAllText(Path.Combine(h.Workspace.Root, "history.jsonl"));
        Assert.Contains("Rollback", log);
        Assert.Contains("Failed", log);
    }
    [Fact]
    public async Task 全部动作成功按序执行并提交()
    {
        using var h = CreateHarness();
        var progress = new List<OperationProgress>();

        var result = await h.Queue.EnqueueAsync(
            Plan(true, Action(), Action(ActionKind.DeleteRegistry)),
            new Progress<OperationProgress>(progress.Add),
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, h.Executor.ExecutedActions.Count);
        Assert.Equal(ActionKind.DeleteFile, h.Executor.ExecutedActions[0].Kind);
        Assert.Equal(ActionKind.DeleteRegistry, h.Executor.ExecutedActions[1].Kind);
        Assert.Contains(progress, p => p.Stage == OperationStage.Done);

        // 快照已提交
        var entries = new List<RollbackEntry>();
        await foreach (var e in h.Engine.EnumerateHistoryAsync(CancellationToken.None))
        {
            entries.Add(e);
        }
        Assert.Equal(SnapshotStatus.Committed, entries.Single().Status);
    }

    [Fact]
    public async Task 未确认的计划拒绝入队()
    {
        using var h = CreateHarness();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Queue.EnqueueAsync(Plan(confirmed: false, Action()), null, CancellationToken.None));

        Assert.Empty(h.Executor.ExecutedActions);
    }

    [Fact]
    public async Task 动作失败触发回滚并返回失败结果()
    {
        // 第 2 个动作失败
        var executor = new FakeOperationExecutor(failAt: 1);
        using var h = CreateHarness(executor);

        var target = Path.Combine(h.Workspace.Root, "victim.txt");
        File.WriteAllText(target, "x");

        var result = await h.Queue.EnqueueAsync(
            Plan(true,
                 Action(),
                 new OperationAction(ActionKind.DeleteFile, target, null, 1, null,
                                     null, null, null, null, null, null)),
            null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.NotNull(result.RollbackOpId);
        Assert.Equal(result.PlanId, result.RollbackOpId);
    }

    [Fact]
    public async Task 开始前取消不生成快照()
    {
        var executor = new FakeOperationExecutor();
        using var h = CreateHarness(executor);
        var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await h.Queue.EnqueueAsync(Plan(true, Action()), null, cts.Token);

        Assert.False(result.Success);
        Assert.Empty(h.Executor.ExecutedActions);
        Assert.Null(result.RollbackOpId);
        var history = new List<RollbackEntry>();
        await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Empty(history);
    }

    [Fact]
    public async Task WaitingCancellationReturnsBeforePreviousTaskFinishesAndSkipsSnapshot()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var firstAction = Action(ActionKind.Purge) with { Target = @"C:\first-sample" };
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: action =>
        {
            if (action.Target != firstAction.Target) return;
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test gate timeout");
        }));
        var first = h.Queue.EnqueueAsync(Plan(true, firstAction), null, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var cancellation = new CancellationTokenSource();
            var second = h.Queue.EnqueueAsync(Plan(true, Action()), null, cancellation.Token);
            cancellation.Cancel();
            var result = await second.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(first.IsCompleted);
            release.Set();
            Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(10))).Success);
            Assert.False(result.Success);
            Assert.Null(result.RollbackOpId);
            Assert.Single(h.Executor.ExecutedActions);
            var history = new List<RollbackEntry>();
            await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
            Assert.Single(history);
            var subsequent = await h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge)), null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(subsequent.Success);
            Assert.Equal(2, h.Executor.ExecutedActions.Count);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task StartedCancellationDoesNotReturnUntilExecutionAndRollbackFinish()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: _ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test gate timeout");
        }));
        var task = h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge), Action(ActionKind.Purge)), null, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            Assert.False(task.IsCompleted);
            release.Set();
            var result = await task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(result.Success);
            Assert.Equal(result.PlanId, result.RollbackOpId);
            var history = new List<RollbackEntry>();
            await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
            Assert.Equal(SnapshotStatus.RolledBackWithLimitations, Assert.Single(history).Status);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task CancellationAfterExecutionBeginsStillRollsBack()
    {
        using var cancellation = new CancellationTokenSource();
        using var h = CreateHarness(new FakeOperationExecutor(beforeExecute: _ => cancellation.Cancel()));
        var result = await h.Queue.EnqueueAsync(Plan(true, Action(ActionKind.Purge), Action(ActionKind.Purge)), null, cancellation.Token);
        Assert.False(result.Success);
        Assert.Equal(result.PlanId, result.RollbackOpId);
        Assert.Single(h.Executor.ExecutedActions);
        var history = new List<RollbackEntry>();
        await foreach (var entry in h.Engine.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Equal(SnapshotStatus.RolledBackWithLimitations, Assert.Single(history).Status);
    }

    [Fact]
    public async Task Find回溯已入队计划()
    {
        using var h = CreateHarness();
        var plan = Plan(true, Action());

        await h.Queue.EnqueueAsync(plan, null, CancellationToken.None);

        AssertPlanSnapshot(plan, h.Queue.Find(plan.PlanId));
    }

    private static void AssertPlanSnapshot(OperationPlan expected, OperationPlan? actual)
    {
        Assert.NotNull(actual);
        Assert.NotSame(expected, actual);
        Assert.Equal(expected with { Actions = actual.Actions }, actual);
        Assert.Equal(expected.Actions.ToArray(), actual.Actions.ToArray());
    }
}
