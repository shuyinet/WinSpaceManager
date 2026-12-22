using SysMgr.Infra;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class ComponentStoreAnalyzerTests
{
    [Fact]
    public void AnalysisUsesOnlyReadOnlySystemCommand()
    {
        var start = ComponentStoreAnalyzer.CreateStartInfo();
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "dism.exe"), start.FileName);
        Assert.Equal(new[] { "/Online", "/Cleanup-Image", "/AnalyzeComponentStore" }, start.ArgumentList);
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.NotNull(start.StandardOutputEncoding);
    }

    [Fact]
    public async Task PreCanceledAnalysisNeverStartsProcess()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ComponentStoreAnalyzer.AnalyzeAsync(cts.Token));
    }
}
