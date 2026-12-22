using SysMgr.Infra.Native;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class DiskSpaceQueryTests
{
    [Fact]
    public void MissingDestinationQueriesParentWithoutCreatingAnything()
    {
        using var ws = new TempWorkspace();
        var destination = Path.Combine(ws.Root, "missing", "target");
        Assert.True(DiskSpaceNative.GetAvailableBytes(destination) >= 0);
        Assert.True(DiskSpaceNative.GetAllocationUnitBytes(destination) > 0);
        Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
    }

    [Fact]
    public void FileAncestorIsRejectedInsteadOfQueryingDriveRoot()
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("occupied", "keep");
        Assert.Throws<IOException>(() => DiskSpaceNative.GetAvailableBytes(Path.Combine(file, "target")));
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public void DirectoryAliasCanBeQueriedWithoutCreatingDestination()
    {
        using var ws = new TempWorkspace();
        var actual = ws.CreateDirectory("actual");
        var alias = Path.Combine(ws.Root, "alias");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, actual);
        try
        {
            Assert.True(DiskSpaceNative.GetAvailableBytes(Path.Combine(alias, "missing")) >= 0);
            Assert.Empty(Directory.GetFileSystemEntries(actual));
        }
        finally { Directory.Delete(alias); }
    }
}
