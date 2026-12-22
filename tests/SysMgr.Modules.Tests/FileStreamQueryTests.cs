using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using Xunit;
namespace SysMgr.Modules.Tests;
public sealed class FileStreamQueryTests
{
    [Fact]
    public void EnumeratesMainAndNamedStreams()
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("data.txt", "main");
        File.WriteAllText(file + ":metadata", "named content");
        var names = new FileStreamQuery().Enumerate(file);
        Assert.Contains("::$DATA", names);
        Assert.Contains(":metadata:$DATA", names);
        Assert.Equal(2, names.Count);
        Assert.Equal("named content", File.ReadAllText(file + ":metadata:$DATA"));
    }
    [Fact]
    public void MissingFileDoesNotLookLikeEmptyStreamSet()
    {
        using var ws = new TempWorkspace();
        Assert.Throws<IOException>(() => new FileStreamQuery().Enumerate(Path.Combine(ws.Root, "missing")));
    }
}
