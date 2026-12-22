using SysMgr.Modules.Migration;
using Xunit;
namespace SysMgr.Modules.Tests;
public sealed class MigrationPathPolicyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CancellationBeforeOrDuringVolumeQueryRejectsLateResult(int cancelAtQuery)
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        if (cancelAtQuery == 0) cancellation.Cancel();
        string? Resolve(string path)
        {
            calls++;
            if (calls == cancelAtQuery) cancellation.Cancel();
            return path.StartsWith("D:", StringComparison.OrdinalIgnoreCase) ? "destination-volume" : "source-volume";
        }
        var error = Assert.Throws<OperationCanceledException>(() => MigrationPathPolicy.ValidateSpaceRecoveryDestination(
            [@"C:\first", @"C:\second"], @"D:\target", Resolve, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(cancelAtQuery, calls);
    }

    [Fact]
    public void ResolvedVolumesDetectAliasesAndAllowDifferentMountedVolumes()
    {
        Assert.Throws<ArgumentException>(() => MigrationPathPolicy.ValidateSpaceRecoveryDestination(
            [@"C:\source"], @"D:\alias", _ => "volume-a", CancellationToken.None));
        Assert.Equal(@"C:\mounted\target", MigrationPathPolicy.ValidateSpaceRecoveryDestination(
            [@"C:\source"], @"C:\mounted\target", path => path.Contains("mounted") ? "volume-b" : "volume-a", CancellationToken.None));
    }

    [Fact]
    public void VolumeQueryResolvesMissingDescendantsAndDirectoryAlias()
    {
        using var ws = new Fakes.TempWorkspace();
        var actual = ws.CreateDirectory("actual");
        var alias = Path.Combine(ws.Root, "alias");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, actual);
        try
        {
            var volume = SysMgr.Infra.Native.FileIdentityNative.TryGetVolumeRoot(actual);
            Assert.NotNull(volume);
            Assert.Equal(volume, SysMgr.Infra.Native.FileIdentityNative.TryGetVolumeRoot(Path.Combine(actual, "missing", "target")));
            Assert.Equal(volume, SysMgr.Infra.Native.FileIdentityNative.TryGetVolumeRoot(alias));
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData(@"C:\destination")]
    [InlineData(@"c:\destination")]
    [InlineData(@"relative\destination")]
    [InlineData("")]
    public void SpaceRecoveryRejectsSameVolumeOrNonabsoluteDestination(string destination)
        => Assert.Throws<ArgumentException>(() => MigrationPathPolicy.ValidateSpaceRecoveryDestination([@"C:\sample.txt"], destination));

    [Fact]
    public void SpaceRecoveryChecksEverySelectedSourceVolume()
    {
        Assert.Throws<ArgumentException>(() => MigrationPathPolicy.ValidateSpaceRecoveryDestination([@"C:\one", @"D:\two"], @"D:\target"));
        Assert.Equal(@"D:\target", MigrationPathPolicy.ValidateSpaceRecoveryDestination([@"C:\one"], @" D:\target "));
        Assert.Throws<ArgumentException>(() => MigrationPathPolicy.ValidateSpaceRecoveryDestination([], @"D:\target"));
    }

    [Fact]
    public void SharedRootsAreNotIndividualApplicationFolders()
    {
        Assert.True(MigrationPathPolicy.IsSharedRoot(Path.GetPathRoot(Environment.SystemDirectory)!));
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.True(MigrationPathPolicy.IsSharedRoot(programs));
        Assert.False(MigrationPathPolicy.IsSharedRoot(Path.Combine(programs, "ExampleApp")));
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(MigrationPathPolicy.IsSharedRoot(profile));
        Assert.True(MigrationPathPolicy.IsProtectedSource(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "NonexistentEmptyFolder")));
        Assert.False(MigrationPathPolicy.IsProtectedSource(Path.Combine(programs, "ExampleApp")));
    }
}
