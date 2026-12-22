using SysMgr.Core.Operations;
using Xunit;

namespace SysMgr.Core.Tests;

public sealed class ApplicationSessionLeaseTests
{
    [Fact]
    public void SameSessionNameRejectsAnotherOwnerThreadAndReleasesCleanly()
    {
        var name = @"Local\sysmgr-session-test-" + Guid.NewGuid().ToString("N");
        var first = ApplicationSessionLease.TryAcquire(name);
        Assert.NotNull(first);
        try
        {
            var acquired = false;
            Exception? error = null;
            var contender = new Thread(() =>
            {
                try { using var other = ApplicationSessionLease.TryAcquire(name); acquired = other is not null; }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            contender.Start();
            Assert.True(contender.Join(TimeSpan.FromSeconds(10)));
            Assert.Null(error);
            Assert.False(acquired);
        }
        finally { first.Dispose(); }
        using var next = ApplicationSessionLease.TryAcquire(name);
        Assert.NotNull(next);
    }

    [Fact]
    public void IndependentSessionNamesDoNotBlockEachOther()
    {
        var prefix = @"Local\sysmgr-session-test-" + Guid.NewGuid().ToString("N");
        using var first = ApplicationSessionLease.TryAcquire(prefix + "-a");
        using var second = ApplicationSessionLease.TryAcquire(prefix + "-b");
        Assert.NotNull(first);
        Assert.NotNull(second);
    }
}
