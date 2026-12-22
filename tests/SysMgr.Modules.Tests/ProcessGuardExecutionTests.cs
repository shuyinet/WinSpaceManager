using SysMgr.Core.Operations;
using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class ProcessGuardExecutionTests
{
    [Theory]
    [InlineData("chrome.exe")]
    [InlineData("CHROME")]
    [InlineData("chrome")]
    public async Task ExplicitCloseUsesWholeImageNameWithOptionalExeSuffix(string image)
    {
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new(1, "chrome", null));
        processes.Processes.Add(new(2, "chrome.proxy", null));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, null!, null!, processes, null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.KillProcess, image, null, null, null, null, null, null, null, null, null), null, CancellationToken.None);
        Assert.Equal(1, Assert.Single(processes.Killed).Id);
        Assert.Equal(2, Assert.Single(processes.Processes).Id);
    }

    [Fact]
    public async Task ExplicitCloseByDirectoryPreservesPrefixSiblingApplication()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("app");
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new(1, "worker", Path.Combine(root, "worker.exe")));
        processes.Processes.Add(new(2, "helper", Path.Combine(root, "bin", "helper.exe")));
        processes.Processes.Add(new(3, "unrelated", Path.Combine(ws.Root, "app-other", "worker.exe")));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, null!, null!, processes, null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.KillProcess, root, null, null, null, null, null, null, null, null, null), null, CancellationToken.None);
        Assert.Equal(2, processes.Killed.Count);
        Assert.Equal(3, Assert.Single(processes.Processes).Id);
    }

    [Theory]
    [InlineData("CHROME", true)]
    [InlineData("chrome.exe", true)]
    [InlineData("chrome.proxy", false)]
    [InlineData("unrelated", false)]
    public async Task RequiredStoppedProcessUsesWholeCaseInsensitiveImageName(string name, bool blocked)
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("cache.tmp", "sample");
        var processes = new FakeProcessQuery();
        processes.Processes.Add(new(1, name, null));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), new FakeServiceQuery(), null!, new FakeRecycleBin(), null!, processes, null!);
        var action = new OperationAction(ActionKind.Purge, file, null, null, null, null, null, null, null, null, null,
            RequiredStoppedProcessImages: ["chrome.exe"]);
        if (blocked)
        {
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.Equal("sample", File.ReadAllText(file));
        }
        else
        {
            await executor.ExecuteAsync(action, null, CancellationToken.None);
            Assert.False(File.Exists(file));
        }
        Assert.Empty(processes.Killed);
    }
}
