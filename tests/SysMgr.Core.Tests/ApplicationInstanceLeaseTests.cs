using SysMgr.Core.Operations;
using SysMgr.Core.Tests.Fakes;
using Xunit;

namespace SysMgr.Core.Tests;

public sealed class ApplicationInstanceLeaseTests
{
    [Fact]
    public void SameDirectoryRejectsSecondOwnerAndAllowsReacquisitionAfterRelease()
    {
        using var ws = new TempWorkspace();
        using (var first = ApplicationInstanceLease.TryAcquire(ws.Root))
        {
            Assert.NotNull(first);
            Assert.Null(ApplicationInstanceLease.TryAcquire(ws.Root));
            Assert.Equal(Environment.ProcessId, ApplicationInstanceLease.ReadOwnerProcessId(ws.Root));
        }
        Assert.False(File.Exists(Path.Combine(ws.Root, "application.instance.lock")));
        using var next = ApplicationInstanceLease.TryAcquire(ws.Root);
        Assert.NotNull(next);
    }

    [Fact]
    public void StaleUnlockedFileDoesNotPreventStartupAndSeparateDirectoriesAreIndependent()
    {
        using var ws = new TempWorkspace();
        File.WriteAllText(Path.Combine(ws.Root, "application.instance.lock"), "stale sample");
        using var first = ApplicationInstanceLease.TryAcquire(ws.Root);
        using var other = ApplicationInstanceLease.TryAcquire(ws.CreateDirectory("separate"));
        Assert.NotNull(first);
        Assert.NotNull(other);
    }
}
