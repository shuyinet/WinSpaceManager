using System.Runtime.InteropServices;
using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class FirefoxHistoryInspectorTests
{
    private static Fixture CreateBookmarkFixture(string path)
    {
        var fixture = new Fixture(path);
        fixture.Execute("PRAGMA user_version=77; CREATE TABLE moz_places(id INTEGER PRIMARY KEY, url TEXT, guid TEXT, foreign_count INTEGER);"
            + "CREATE TABLE moz_historyvisits(id INTEGER PRIMARY KEY, place_id INTEGER);"
            + "CREATE TABLE moz_bookmarks(id INTEGER PRIMARY KEY, type INTEGER, fk INTEGER, parent INTEGER, position INTEGER, title TEXT, guid TEXT, syncChangeCounter INTEGER, extra BLOB, score REAL);"
            + "CREATE TABLE moz_keywords(id INTEGER PRIMARY KEY, keyword TEXT, place_id INTEGER, post_data TEXT);"
            + "CREATE TABLE moz_bookmarks_deleted(guid TEXT PRIMARY KEY, dateRemoved INTEGER);"
            + "INSERT INTO moz_places VALUES(1,'https://example.com/书签','page1',1),(2,'https://example.com/history','page2',0);"
            + "INSERT INTO moz_bookmarks VALUES(1,2,NULL,0,0,'根目录','root',0,NULL,0.5),(2,1,1,1,0,'中文标题','bookmark',1,zeroblob(70000),1.5);"
            + "INSERT INTO moz_keywords VALUES(1,'search',1,NULL);"
            + "INSERT INTO moz_bookmarks_deleted VALUES('deleted',123);"
            + "INSERT INTO moz_historyvisits VALUES(1,1),(2,2);");
        return fixture;
    }

    [Theory]
    [InlineData("UPDATE moz_bookmarks SET title='改名' WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET title='中文标题'||char(0)||'后缀' WHERE id=2")]
    [InlineData("INSERT INTO moz_bookmarks(id,type,parent,position,guid) VALUES(3,2,1,0,'folder'); UPDATE moz_bookmarks SET parent=3 WHERE id=2")]
    [InlineData("INSERT INTO moz_bookmarks(id,type,parent,position,guid) VALUES(3,3,1,0,'separator'); UPDATE moz_bookmarks SET position=1 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET syncChangeCounter=2 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET extra=zeroblob(70001) WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET score=1.6 WHERE id=2")]
    [InlineData("UPDATE moz_places SET url='https://changed.example' WHERE id=1")]
    [InlineData("UPDATE moz_places SET guid='changed' WHERE id=1")]
    [InlineData("UPDATE moz_keywords SET post_data='' WHERE id=1")]
    [InlineData("UPDATE moz_keywords SET keyword='changed' WHERE id=1")]
    [InlineData("UPDATE moz_bookmarks_deleted SET dateRemoved=124")]
    [InlineData("ALTER TABLE moz_bookmarks ADD COLUMN new_data TEXT")]
    public void BookmarkFingerprintDetectsContentChangesWithUnchangedBookmarkCount(string mutation)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        using var fixture = CreateBookmarkFixture(path);
        var before = FirefoxHistoryInspector.CaptureBookmarkFingerprint(path, CancellationToken.None);
        fixture.Execute(mutation);
        var after = FirefoxHistoryInspector.CaptureBookmarkFingerprint(path, CancellationToken.None);
        Assert.NotEqual(before, after);
    }

    [Theory]
    [InlineData("UPDATE moz_bookmarks SET parent=999 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET parent=2 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET parent=0 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET parent=0,position=1 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET position=9 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET position=-1 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET position=NULL WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET type=4 WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET guid='root' WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET fk=NULL WHERE id=2")]
    [InlineData("UPDATE moz_bookmarks SET fk=1 WHERE id=1")]
    [InlineData("INSERT INTO moz_bookmarks(id,type,parent,position,guid) VALUES(3,3,1,0,'separator')")]
    [InlineData("INSERT INTO moz_bookmarks(id,type,parent,position,guid) VALUES(3,2,4,0,'folder3'),(4,2,3,0,'folder4')")]
    [InlineData("UPDATE moz_bookmarks SET parent=1 WHERE id=1")]
    public void BookmarkFingerprintRejectsInvalidTreeWithoutWriting(string mutation)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        using var fixture = CreateBookmarkFixture(path);
        fixture.Execute(mutation);
        var original = ReadShared(path);
        var error = Assert.Throws<IOException>(() => FirefoxHistoryInspector.CaptureBookmarkFingerprint(path, CancellationToken.None));
        Assert.Contains("书签树", error.Message);
        Assert.Equal(original, ReadShared(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BookmarkFingerprintIsReadOnlyAndIgnoresUnreferencedHistoryChanges(bool wal)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        using var fixture = CreateBookmarkFixture(path);
        if (wal) fixture.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE moz_bookmarks SET title='WAL 中的书签' WHERE id=2;");
        var original = ReadShared(path);
        var originalWal = wal ? ReadShared(path + "-wal") : null;
        var before = FirefoxHistoryInspector.CaptureBookmarkFingerprint(path, CancellationToken.None);
        Assert.Equal(original, ReadShared(path));
        if (wal) Assert.Equal(originalWal, ReadShared(path + "-wal"));
        var copy = Path.Combine(ws.Root, "copy.sqlite");
        FirefoxHistoryInspector.CreateConsistentCopy(path, copy, CancellationToken.None);
        Assert.Equal(before, FirefoxHistoryInspector.CaptureBookmarkFingerprint(copy, CancellationToken.None));
        fixture.Execute("DELETE FROM moz_historyvisits; DELETE FROM moz_places WHERE id=2;");
        Assert.Equal(before, FirefoxHistoryInspector.CaptureBookmarkFingerprint(path, CancellationToken.None));
    }

    [Theory]
    [InlineData("UPDATE moz_bookmarks SET fk=999 WHERE id=2")]
    [InlineData("UPDATE moz_keywords SET place_id=999 WHERE id=1")]
    public void BookmarkFingerprintRejectsMissingPageReferencesWithoutDeclaredForeignKeys(string mutation)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        using var fixture = CreateBookmarkFixture(path);
        fixture.Execute(mutation);
        Assert.Throws<IOException>(() => FirefoxHistoryInspector.CaptureBookmarkFingerprint(path, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InspectionRejectsInvalidDatabaseEvenWhenCountsAreReadable(bool foreignKey)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        using var fixture = new Fixture(path);
        fixture.Execute("CREATE TABLE moz_places(id INTEGER PRIMARY KEY, foreign_count INTEGER);"
            + "CREATE TABLE moz_historyvisits(id INTEGER PRIMARY KEY, place_id INTEGER);"
            + "CREATE TABLE moz_bookmarks(id INTEGER PRIMARY KEY, type INTEGER, fk INTEGER);");
        fixture.Execute(foreignKey
            ? "PRAGMA foreign_keys=OFF; CREATE TABLE reference_test(value INTEGER REFERENCES moz_places(id)); INSERT INTO reference_test VALUES(999);"
            : "CREATE TABLE check_test(value INTEGER); INSERT INTO check_test VALUES(NULL); PRAGMA writable_schema=ON;"
              + "UPDATE sqlite_master SET sql='CREATE TABLE check_test(value INTEGER NOT NULL)' WHERE name='check_test';");
        var original = ReadShared(path);
        var error = Assert.Throws<IOException>(() => FirefoxHistoryInspector.Inspect(path, CancellationToken.None));
        Assert.Contains(foreignKey ? "外键" : "完整性", error.Message);
        Assert.Throws<IOException>(() => FirefoxHistoryInspector.CreateConsistentCopy(path,
            Path.Combine(ws.Root, "invalid-copy.sqlite"), CancellationToken.None));
        Assert.Equal(original, ReadShared(path));
    }

    [Fact]
    public async Task CancellationWhileSourceIsLockedReleasesCopyHandles()
    {
        using var ws = new TempWorkspace();
        var source = Path.Combine(ws.Root, "source.sqlite");
        var destination = Path.Combine(ws.Root, "copy.sqlite");
        using var fixture = new Fixture(source);
        fixture.Execute("CREATE TABLE sample(id INTEGER); BEGIN EXCLUSIVE;");
        using var cancellation = new CancellationTokenSource();
        var copying = Task.Run(() => FirefoxHistoryInspector.CreateConsistentCopy(source, destination, cancellation.Token));
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!File.Exists(destination) && !copying.IsCompleted && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.True(File.Exists(destination), "复制未进入目标文件创建阶段");
            Assert.False(copying.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await copying.WaitAsync(TimeSpan.FromSeconds(5)));
            using var exclusive = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            cancellation.Cancel();
            fixture.Execute("ROLLBACK;");
            try { await copying.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void CorruptDatabaseIsRejectedWithoutChangingBytes()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        var bytes = new byte[4096];
        bytes[0] = 127;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<IOException>(() => FirefoxHistoryInspector.Inspect(path, CancellationToken.None));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConsistentCopyIncludesCommittedWalAndDoesNotModifySource(bool wal)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        var destination = Path.Combine(ws.Root, "工作副本.sqlite");
        using var fixture = new Fixture(path);
        if (wal) fixture.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        fixture.Execute("PRAGMA user_version=77; CREATE TABLE moz_places(id INTEGER PRIMARY KEY, foreign_count INTEGER);"
            + "CREATE TABLE moz_historyvisits(id INTEGER PRIMARY KEY, place_id INTEGER);"
            + "CREATE TABLE moz_bookmarks(id INTEGER PRIMARY KEY, type INTEGER, fk INTEGER);"
            + "INSERT INTO moz_places VALUES(1,1),(2,0); INSERT INTO moz_bookmarks VALUES(1,1,1),(2,2,NULL);"
            + "INSERT INTO moz_historyvisits VALUES(1,1),(2,2),(3,2);");
        var original = ReadShared(path);
        var originalWal = wal ? ReadShared(path + "-wal") : null;
        Assert.Equal(new FirefoxHistorySummary(77, 3, 1, 2, 1),
            FirefoxHistoryInspector.CreateConsistentCopy(path, destination, CancellationToken.None));
        var standalone = Path.Combine(ws.Root, "standalone.sqlite");
        File.Copy(destination, standalone);
        Assert.Equal(new FirefoxHistorySummary(77, 3, 1, 2, 1), FirefoxHistoryInspector.Inspect(standalone, CancellationToken.None));
        Assert.Equal(original, ReadShared(path));
        if (wal) Assert.Equal(originalWal, ReadShared(path + "-wal"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void CopyRefusesOccupiedDestination(string suffix)
    {
        using var ws = new TempWorkspace();
        var source = Path.Combine(ws.Root, "source.sqlite");
        var destination = Path.Combine(ws.Root, "copy.sqlite");
        File.WriteAllText(destination + suffix, "preserve");
        Assert.Throws<IOException>(() => FirefoxHistoryInspector.CreateConsistentCopy(source, destination, CancellationToken.None));
        Assert.Equal("preserve", File.ReadAllText(destination + suffix));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void CopyMissingSourceDoesNotCreateDestination()
    {
        using var ws = new TempWorkspace();
        var source = Path.Combine(ws.Root, "missing.sqlite");
        var destination = Path.Combine(ws.Root, "copy.sqlite");
        Assert.Throws<IOException>(() => FirefoxHistoryInspector.CreateConsistentCopy(source, destination, CancellationToken.None));
        Assert.False(File.Exists(source));
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void PreCanceledCopyCreatesNothing()
    {
        using var ws = new TempWorkspace();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var destination = Path.Combine(ws.Root, "copy.sqlite");
        Assert.ThrowsAny<OperationCanceledException>(() => FirefoxHistoryInspector.CreateConsistentCopy(
            Path.Combine(ws.Root, "source.sqlite"), destination, cancellation.Token));
        Assert.False(File.Exists(destination));
    }

    private static byte[] ReadShared(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InspectionCountsVisitsAndBookmarksWithoutChangingDatabase(bool wal)
    {
        using var ws = new TempWorkspace();
        var directory = ws.CreateDirectory("中文档案");
        var path = Path.Combine(directory, "places.sqlite");
        using var fixture = new Fixture(path);
        if (wal) fixture.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        fixture.Execute("PRAGMA user_version=77; CREATE TABLE moz_places(id INTEGER PRIMARY KEY, foreign_count INTEGER);"
            + "CREATE TABLE moz_historyvisits(id INTEGER PRIMARY KEY, place_id INTEGER);"
            + "CREATE TABLE moz_bookmarks(id INTEGER PRIMARY KEY, type INTEGER, fk INTEGER);"
            + "INSERT INTO moz_places VALUES(1,1),(2,0); INSERT INTO moz_bookmarks VALUES(1,1,1),(2,2,NULL);"
            + "INSERT INTO moz_historyvisits VALUES(1,1),(2,2),(3,2);");
        var original = ReadShared(path);
        var originalWal = wal ? ReadShared(path + "-wal") : null;
        var result = FirefoxHistoryInspector.Inspect(path, CancellationToken.None);
        Assert.Equal(new FirefoxHistorySummary(77, 3, 1, 2, 1), result);
        Assert.Equal(original, ReadShared(path));
        if (wal) Assert.Equal(originalWal, ReadShared(path + "-wal"));
    }

    [Fact]
    public void MissingDatabaseIsNotCreated()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        Assert.Throws<IOException>(() => FirefoxHistoryInspector.Inspect(path, CancellationToken.None));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void UnsupportedSchemaFailsAndLeavesBytesUnchanged()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        using var fixture = new Fixture(path);
        fixture.Execute("CREATE TABLE unrelated(id INTEGER);");
        var original = ReadShared(path);
        Assert.Throws<IOException>(() => FirefoxHistoryInspector.Inspect(path, CancellationToken.None));
        Assert.Equal(original, ReadShared(path));
    }

    [Fact]
    public void PreCanceledInspectionDoesNotOpenOrCreateDatabase()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "places.sqlite");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => FirefoxHistoryInspector.Inspect(path, cancellation.Token));
        Assert.False(File.Exists(path));
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly IntPtr _db;
        public Fixture(string path)
        {
            if (Open(path, out _db, 2 | 4, IntPtr.Zero) != 0) throw new IOException("Fixture open failed");
        }
        public void Execute(string sql)
        {
            if (Exec(_db, sql, IntPtr.Zero, IntPtr.Zero, out var error) == 0) return;
            var message = Marshal.PtrToStringUTF8(error);
            if (error != IntPtr.Zero) Free(error);
            throw new IOException(message);
        }
        public void Dispose() => Close(_db);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
        private static extern int Exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr state, out IntPtr error);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        private static extern int Close(IntPtr db);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Free(IntPtr value);
    }
}
