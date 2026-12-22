using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class FirefoxProfileStoreReaderTests
{
    [Theory]
    [InlineData(10000)]
    [InlineData(10001)]
    public void RowLimitDoesNotPublishTruncatedProfileList(int count)
    {
        using var ws = new TempWorkspace();
        var database = Path.Combine(ws.Root, "group.sqlite");
        using (var fixture = new FirefoxHistoryInspectorTests.Fixture(database))
            fixture.Execute("CREATE TABLE Profiles(path TEXT); WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<"
                + count + ") INSERT INTO Profiles SELECT 'Profiles/'||x FROM n;");
        var before = File.ReadAllBytes(database);
        if (count == 10000)
            Assert.Equal(count, FirefoxHistoryInspector.ReadProfileStorePaths(database, CancellationToken.None).Count);
        else
            Assert.Throws<IOException>(() => FirefoxHistoryInspector.ReadProfileStorePaths(database, CancellationToken.None));
        Assert.Equal(before, File.ReadAllBytes(database));
    }

    [Theory]
    [InlineData(32767)]
    [InlineData(32768)]
    public void PathLengthLimitDoesNotTruncateReturnedPath(int length)
    {
        using var ws = new TempWorkspace();
        var database = Path.Combine(ws.Root, "group.sqlite");
        var stored = new string('字', length);
        using (var fixture = new FirefoxHistoryInspectorTests.Fixture(database))
            fixture.Execute("CREATE TABLE Profiles(path TEXT); INSERT INTO Profiles VALUES('" + stored + "');");
        var before = File.ReadAllBytes(database);
        if (length == 32767)
            Assert.Equal(stored, Assert.Single(FirefoxHistoryInspector.ReadProfileStorePaths(database, CancellationToken.None)));
        else
            Assert.Throws<IOException>(() => FirefoxHistoryInspector.ReadProfileStorePaths(database, CancellationToken.None));
        Assert.Equal(before, File.ReadAllBytes(database));
    }

    [Fact]
    public void ExclusiveWriterFailureCanBeRetriedAfterRollback()
    {
        using var ws = new TempWorkspace();
        var database = Path.Combine(ws.Root, "group.sqlite");
        using var fixture = new FirefoxHistoryInspectorTests.Fixture(database);
        fixture.Execute("CREATE TABLE Profiles(path TEXT); INSERT INTO Profiles VALUES('Profiles/retained');");
        fixture.Execute("BEGIN EXCLUSIVE; INSERT INTO Profiles VALUES('Profiles/uncommitted');");
        try
        {
            Assert.Throws<IOException>(() => FirefoxHistoryInspector.ReadProfileStorePaths(database, CancellationToken.None));
        }
        finally { fixture.Execute("ROLLBACK;"); }
        Assert.Equal(new[] { "Profiles/retained" }, FirefoxHistoryInspector.ReadProfileStorePaths(database, CancellationToken.None));
    }

    [Theory]
    [InlineData("-wal", false)]
    [InlineData("-shm", false)]
    [InlineData("-journal", false)]
    [InlineData("-wal", true)]
    [InlineData("-shm", true)]
    [InlineData("-journal", true)]
    public void AuxiliaryDirectoryOrJunctionIsRejectedBeforeDatabaseQuery(string suffix, bool junction)
    {
        using var ws = new TempWorkspace();
        var database = Path.Combine(ws.Root, "group.sqlite");
        using (var fixture = new FirefoxHistoryInspectorTests.Fixture(database))
            fixture.Execute("CREATE TABLE Profiles(path TEXT); INSERT INTO Profiles VALUES('Profiles/work');");
        var before = File.ReadAllBytes(database);
        var retained = ws.CreateFile("external/retained", "user data");
        var auxiliary = database + suffix;
        if (junction) new LinkManager().CreateJunction(auxiliary, Path.GetDirectoryName(retained)!);
        else Directory.CreateDirectory(auxiliary);
        try
        {
            var error = Assert.ThrowsAny<IOException>(() => FirefoxHistoryInspector.ReadProfileStorePaths(database, CancellationToken.None));
            Assert.Contains(auxiliary, error.Message);
            Assert.Equal(before, File.ReadAllBytes(database));
            Assert.Equal("user data", File.ReadAllText(retained));
        }
        finally { Directory.Delete(auxiliary, recursive: false); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsCommittedProfilePathsWithoutChangingDatabaseOrWal(bool wal)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.CreateDirectory("中文配置组"), "group.sqlite");
        using var fixture = new FirefoxHistoryInspectorTests.Fixture(path);
        if (wal) fixture.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        fixture.Execute("CREATE TABLE Profiles(id INTEGER PRIMARY KEY, path TEXT NOT NULL);"
            + "INSERT INTO Profiles VALUES(1,'Profiles/Work'),(2,'自定义/个人');");
        byte[] Read(string file)
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            return copy.ToArray();
        }
        var before = Read(path);
        var walBefore = wal ? Read(path + "-wal") : null;
        Assert.Equal(new[] { "Profiles/Work", "自定义/个人" }, FirefoxHistoryInspector.ReadProfileStorePaths(path, CancellationToken.None));
        Assert.Equal(before, Read(path));
        if (wal) Assert.Equal(walBefore, Read(path + "-wal"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("schema")]
    [InlineData("invalid-path")]
    [InlineData("embedded-null")]
    public void InvalidOrMissingStoreIsNotRewrittenOrCreated(string mode)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "group.sqlite");
        if (mode != "missing")
        {
            using var fixture = new FirefoxHistoryInspectorTests.Fixture(path);
            fixture.Execute(mode switch
            {
                "schema" => "CREATE TABLE unrelated(id INTEGER);",
                "embedded-null" => "CREATE TABLE Profiles(path TEXT); INSERT INTO Profiles VALUES('Profiles/work'||char(0)||'hidden');",
                _ => "CREATE TABLE Profiles(path TEXT); INSERT INTO Profiles VALUES(NULL);"
            });
        }
        var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        Assert.ThrowsAny<IOException>(() => FirefoxHistoryInspector.ReadProfileStorePaths(path, CancellationToken.None));
        if (before is null) Assert.False(File.Exists(path)); else Assert.Equal(before, File.ReadAllBytes(path));
        Assert.ThrowsAny<OperationCanceledException>(() => FirefoxHistoryInspector.ReadProfileStorePaths(path, new CancellationToken(true)));
    }
}
