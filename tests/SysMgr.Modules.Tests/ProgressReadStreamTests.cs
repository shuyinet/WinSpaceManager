using SysMgr.Modules.Internal;
using Xunit;
namespace SysMgr.Modules.Tests;
public sealed class ProgressReadStreamTests
{
    [Fact]
    public async Task CountsReadsWithoutChangingContentOrOwningSource()
    {
        var content = new byte[12345];
        Random.Shared.NextBytes(content);
        using var source = new MemoryStream(content);
        using var output = new MemoryStream();
        var reports = new List<long>();
        using (var tracked = new ProgressReadStream(source, reports.Add))
            await tracked.CopyToAsync(output, 1024);
        Assert.Equal(content, output.ToArray());
        Assert.Equal(content.Length, reports[^1]);
        Assert.True(reports.SequenceEqual(reports.OrderBy(value => value)));
        Assert.True(source.CanRead);
    }
    [Fact]
    public async Task CanceledReadDoesNotReportSuccessfulBytes()
    {
        using var source = new MemoryStream(new byte[100]);
        var reports = new List<long>();
        using var tracked = new ProgressReadStream(source, reports.Add);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await tracked.ReadAsync(new byte[10].AsMemory(), cts.Token));
        Assert.Empty(reports);
    }
}
