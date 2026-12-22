using System.Runtime.InteropServices;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Modules.Cleanup;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class RecycleBinMeasurementTests
{
    private static JunkItem Item() => new(Guid.NewGuid(), JunkKind.RecycleBin, null, "$RecycleBin",
        new SafetyVerdict(SafetyLevel.High, "test", []), 100, true, "test");

    [Fact]
    public async Task RemainingQueryDoesNotBlockCallerAndDiscardsResultAfterCancellation()
    {
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource<Task<long>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new CleanupService(new QueryBin(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test query not released");
            return 42;
        }), new FakeProcessQuery());
        var caller = new Thread(() =>
        {
            try { returned.TrySetResult(service.GetRemainingSizeAsync(Item(), cancellation.Token)); }
            catch (Exception ex) { returned.TrySetException(ex); }
        }) { IsBackground = true };
        caller.Start();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var query = await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(query.IsCompleted);
            cancellation.Cancel();
            Assert.False(query.IsCompleted); // 等待系统调用退出，不遗留后台查询。
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await query.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { release.Set(); caller.Join(TimeSpan.FromSeconds(3)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryFailureIsReportedAsIncompleteScanAndRemainingCannotBeVerified(bool negative)
    {
        var service = new CleanupService(new QueryBin(() => negative ? -1 : throw new COMException("Shell failed")), new FakeProcessQuery());
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);
        var reports = new CaptureProgress();
        var count = 0;
        await foreach (var _ in service.ScanJunkAsync(new JunkScope([JunkKind.RecycleBin], []), reports, CancellationToken.None)) count++;
        Assert.Equal(0, count);
        var final = Assert.Single(reports.Values.Where(p => p.Phase == ScanPhase.Done));
        Assert.Equal(1, final.UnreadableCount);
        Assert.NotEmpty(final.UnreadableSamples!);
        await Assert.ThrowsAsync<IOException>(() => service.GetRemainingSizeAsync(Item(), CancellationToken.None));
    }

    [Fact]
    public async Task PreCanceledQueryNeverCallsShell()
    {
        var called = false;
        var service = new CleanupService(new QueryBin(() => { called = true; return 0; }), new FakeProcessQuery());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetRemainingSizeAsync(Item(), cancellation.Token));
        Assert.False(called);
    }

    private sealed class QueryBin(Func<long> query) : IRecycleBin
    {
        public long GetTotalSizeBytes() => query();
        public void Empty() => throw new NotSupportedException();
    }

    private sealed class CaptureProgress : IProgress<ScanProgress>
    {
        public List<ScanProgress> Values { get; } = [];
        public void Report(ScanProgress value) => Values.Add(value);
    }
}
