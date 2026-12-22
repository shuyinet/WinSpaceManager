using SysMgr.Modules.Internal;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class AsyncEnumerationTests
{
    [Fact]
    public async Task FirstBatchDoesNotMaterializeWholeSourceAndEarlyExitDisposesIterator()
    {
        var read = 0;
        var disposed = false;
        IEnumerable<int> Source()
        {
            try { for (var i = 0; i < 1000; i++) { read++; yield return i; } }
            finally { disposed = true; }
        }
        await foreach (var batch in AsyncEnumeration.ReadBatchesAsync(() => Source().GetEnumerator(), 128, _ => Assert.Fail("Unexpected failure"), CancellationToken.None))
        {
            Assert.Equal(128, batch.Length);
            Assert.Equal(128, read);
            break;
        }
        Assert.True(disposed);
    }

    [Fact]
    public async Task CancellationBetweenBatchesStopsReadingAndDisposesIterator()
    {
        using var cancellation = new CancellationTokenSource();
        var read = 0;
        var disposed = false;
        IEnumerable<int> Source()
        {
            try { for (var i = 0; i < 1000; i++) { read++; yield return i; } }
            finally { disposed = true; }
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var batch in AsyncEnumeration.ReadBatchesAsync(() => Source().GetEnumerator(), 128, _ => Assert.Fail("Unexpected failure"), cancellation.Token))
                cancellation.Cancel();
        });
        Assert.Equal(128, read);
        Assert.True(disposed);
    }

    [Fact]
    public async Task MidBatchReadFailureReportsErrorAndKeepsAlreadyReadItems()
    {
        IEnumerable<int> Source() { yield return 1; yield return 2; throw new IOException("sample read failure"); }
        var errors = new List<Exception>();
        var items = new List<int>();
        await foreach (var batch in AsyncEnumeration.ReadBatchesAsync(() => Source().GetEnumerator(), 128, errors.Add, CancellationToken.None))
            items.AddRange(batch);
        Assert.Equal(new[] { 1, 2 }, items);
        Assert.Single(errors);
    }
}
