using SysMgr.Modules.Cleanup;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class FirefoxProfileRegistryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IniByteBudgetAcceptsBoundaryAndRejectsWholeOversizedRegistration(bool oversized)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var profile = ws.CreateDirectory("profile");
        File.WriteAllText(Path.Combine(profile, "prefs.js"), "retained");
        var prefix = $"[Profile0]\nIsRelative=0\nPath={profile}\nStoreID=work\n#";
        var bytes = System.Text.Encoding.UTF8.GetBytes(prefix);
        var content = new byte[1024 * 1024 + (oversized ? 1 : 0)];
        Array.Fill(content, (byte)'x');
        bytes.CopyTo(content, 0);
        File.WriteAllBytes(Path.Combine(root, "profiles.ini"), content);
        var failures = new List<Exception>();
        var stores = new List<string>();
        var found = FirefoxProfileRegistry.ReadProfiles(root, CancellationToken.None, (_, error) => failures.Add(error), stores.Add);
        if (oversized)
        {
            Assert.Empty(found);
            Assert.Empty(stores);
            Assert.Contains("读取上限", Assert.Single(failures).Message);
        }
        else
        {
            Assert.Equal(profile, Assert.Single(found).Path);
            Assert.Equal("work", Assert.Single(stores));
            Assert.Empty(failures);
        }
        Assert.Equal("retained", File.ReadAllText(Path.Combine(profile, "prefs.js")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundedSnapshotPreservesUnicodeBomAndLineEndings(bool utf16)
    {
        const string text = "[Profile0]\r\nPath=资料/火狐\rIsRelative=1\n";
        var encoding = utf16 ? System.Text.Encoding.Unicode : new System.Text.UTF8Encoding(true);
        using var stream = new MemoryStream(encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray());
        Assert.Equal(text, FirefoxProfileRegistry.ReadIniText(stream, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GrowingInputIsBoundedAndCancellationDuringReadPropagates(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new GrowingIniStream(cancel ? cancellation : null);
        if (cancel)
            Assert.ThrowsAny<OperationCanceledException>(() => FirefoxProfileRegistry.ReadIniText(stream, cancellation.Token));
        else
            Assert.Throws<IOException>(() => FirefoxProfileRegistry.ReadIniText(stream, cancellation.Token));
        Assert.Equal(cancel ? 8192 : 1024 * 1024 + 1, stream.BytesRead);
    }

    private sealed class GrowingIniStream(CancellationTokenSource? cancellation) : Stream
    {
        public int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0; // An initial metadata sample need not describe later reads.
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'x', offset, count);
            BytesRead += count;
            cancellation?.Cancel();
            return count;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateSectionNamesDoNotDiscoverAmbiguousPathsOrStores(bool identicalPath)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var first = ws.CreateDirectory("first");
        var second = identicalPath ? first : ws.CreateDirectory("second");
        var valid = ws.CreateDirectory("valid");
        foreach (var directory in new[] { first, second, valid }) File.WriteAllText(Path.Combine(directory, "prefs.js"), "profile");
        ws.CreateFile("browser/profiles.ini", $"[Profile0]\nIsRelative=0\nPath={first}\nStoreID=firstStore\n"
            + $"[profile0]\nIsRelative=0\nPath={second}\nStoreID=secondStore\n"
            + $"[Profile1]\nIsRelative=0\nPath={valid}\nStoreID=validStore\n");
        var failures = new List<string>();
        var stores = new List<string>();
        var found = FirefoxProfileRegistry.ReadProfiles(root, CancellationToken.None, (_, error) => failures.Add(error.Message), stores.Add);
        Assert.Equal(valid, Assert.Single(found).Path);
        Assert.Equal("validStore", Assert.Single(stores));
        Assert.Contains("重复配置节", Assert.Single(failures));
    }

    [Theory]
    [InlineData(@"Profiles\work", @"C:\browser\Profiles\work")]
    [InlineData(@"..\external", @"C:\external")]
    [InlineData(@"..\..\D:\profiles\work", @"D:\profiles\work")]
    [InlineData("../../D:/profiles/work", @"D:\profiles\work")]
    public void GroupPathsFollowFirefoxParentAndCrossVolumeEncoding(string stored, string expected)
        => Assert.Equal(expected, FirefoxProfileRegistry.ResolveGroupProfilePath(@"C:\browser", stored));

    [Theory]
    [InlineData(@"C:work")]
    [InlineData(@"\work")]
    [InlineData(@"..\..")]
    [InlineData(@"..\..\work")]
    [InlineData(@"..\..\..\D:\work")]
    [InlineData(@"D:\")]
    [InlineData(@"Profiles\bad:name")]
    public void InvalidGroupPathEncodingIsRejected(string stored)
    {
        var error = Record.Exception(() => FirefoxProfileRegistry.ResolveGroupProfilePath(@"C:\browser", stored));
        Assert.True(error is IOException or ArgumentException, $"Expected path validation failure, got {error?.GetType().Name ?? "success"}");
    }

    [Theory]
    [InlineData("first")]
    [InlineData("middle")]
    [InlineData("last")]
    [InlineData("invalid-key")]
    public void BrokenSectionDoesNotHideOtherValidProfilesOrLeakItsKeys(string mode)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var profiles = new[] { "first", "last", "unconfirmed" }.Select(name =>
        {
            var directory = ws.CreateDirectory(name);
            File.WriteAllText(Path.Combine(directory, "prefs.js"), "profile");
            return directory;
        }).ToArray();
        var first = $"[Profile0]\nIsRelative=0\nPath={profiles[0]}\n";
        var last = $"[Profile1]\nIsRelative=0\nPath={profiles[1]}\n";
        var broken = mode == "invalid-key" ? $"[Profile2]\ninvalid line\nIsRelative=0\nPath={profiles[2]}\n"
            : $"[Profile2\nIsRelative=0\nPath={profiles[2]}\n";
        ws.CreateFile("browser/profiles.ini", mode switch
        {
            "first" => broken + first + last,
            "last" => first + last + broken,
            _ => first + broken + last
        });
        var failures = new List<string>();
        var found = FirefoxProfileRegistry.ReadProfiles(root, CancellationToken.None, (file, _) => failures.Add(file));
        Assert.Equal(profiles.Take(2).Order(), found.Select(profile => profile.Path).Order());
        Assert.Equal(Path.Combine(root, "profiles.ini"), Assert.Single(failures));
    }

    [Fact]
    public void ConflictingCacheMappingsForSameProfileAreReported()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var profile = Path.GetFullPath(ws.CreateDirectory("browser/Profiles/work"));
        File.WriteAllText(Path.Combine(profile, "prefs.js"), "profile");
        ws.CreateFile("browser/profiles.ini", $"[Profile0]\nIsRelative=1\nPath=Profiles/work\n[Profile1]\nIsRelative=0\nPath={profile}");
        var failures = 0;
        var record = Assert.Single(FirefoxProfileRegistry.ReadProfiles(root, CancellationToken.None, (_, _) => failures++));
        Assert.Equal(1, failures);
        Assert.Equal(Path.Combine("Profiles", "work"), record.RelativePath);
    }

    [Theory]
    [InlineData("Profiles/work")]
    [InlineData("Custom Profiles/work")]
    [InlineData("Custom Profiles/./work")]
    public void RelativeRegistrationKeepsCorrespondingLocalCachePath(string relative)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var profile = Directory.CreateDirectory(Path.Combine(root, relative)).FullName;
        File.WriteAllText(Path.Combine(profile, "prefs.js"), "profile");
        ws.CreateFile("browser/profiles.ini", $"[Profile0]\nIsRelative=1\nPath={relative}");
        var record = Assert.Single(FirefoxProfileRegistry.ReadProfiles(root, CancellationToken.None, (_, error) => throw error));
        Assert.Equal(Path.GetFullPath(profile), record.Path);
        var local = Path.Combine(ws.Root, "local-store");
        Assert.Equal(Path.Combine(local, Path.GetRelativePath(root, profile), "cache2"), record.LocalCachePath(local, true));
        Assert.Equal(Path.Combine(profile, "cache2"), record.LocalCachePath(local, false));
        Assert.Equal(Path.Combine(profile, "cache2"), new FirefoxProfileRegistry.Registration(profile, null).LocalCachePath(local, true));
    }

    [Theory]
    [InlineData("missing-mode")]
    [InlineData("invalid-mode")]
    [InlineData("relative-escape")]
    [InlineData("drive-relative")]
    [InlineData("volume-root")]
    [InlineData("missing-marker")]
    [InlineData("duplicate-key")]
    [InlineData("broken-section")]
    public void InvalidRegistrationReportsCoverageFailure(string mode)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var profile = ws.CreateDirectory("external");
        if (mode != "missing-marker") ws.CreateFile("external/prefs.js", "profile");
        var content = mode switch
        {
            "missing-mode" => $"[Profile0]\nPath={profile}",
            "invalid-mode" => $"[Profile0]\nIsRelative=2\nPath={profile}",
            "relative-escape" => "[Profile0]\nIsRelative=1\nPath=../external",
            "drive-relative" => "[Profile0]\nIsRelative=1\nPath=C:profile",
            "volume-root" => $"[Profile0]\nIsRelative=0\nPath={Path.GetPathRoot(profile)}",
            "duplicate-key" => $"[Profile0]\nIsRelative=0\nPath={profile}\nPath={profile}",
            "broken-section" => $"[Profile0\nIsRelative=0\nPath={profile}",
            _ => $"[Profile0]\nIsRelative=0\nPath={profile}"
        };
        ws.CreateFile("browser/profiles.ini", content);
        var errors = new List<string>();
        Assert.Empty(FirefoxProfileRegistry.ReadProfiles(root, CancellationToken.None, (path, _) => errors.Add(path)));
        Assert.Equal(Path.Combine(root, "profiles.ini"), Assert.Single(errors));
    }

    [Fact]
    public void LinkedExternalProfileIsNotTraversedAndCancellationIsHonored()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("browser");
        var external = ws.CreateDirectory("external");
        var alias = Path.Combine(ws.Root, "alias");
        ws.CreateFile("external/prefs.js", "retained");
        ws.CreateFile("browser/profiles.ini", $"[Profile0]\nIsRelative=0\nPath={alias}");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, external);
        try
        {
            var failures = 0;
            Assert.Empty(FirefoxProfileRegistry.ReadProfiles(root, CancellationToken.None, (_, _) => failures++));
            Assert.Equal(1, failures);
            Assert.Equal("retained", File.ReadAllText(Path.Combine(external, "prefs.js")));
            Assert.ThrowsAny<OperationCanceledException>(() => FirefoxProfileRegistry.ReadProfiles(root,
                new CancellationToken(true), (_, _) => Assert.Fail("Cancellation is not a coverage failure")));
        }
        finally { Directory.Delete(alias, recursive: false); }
    }
}
