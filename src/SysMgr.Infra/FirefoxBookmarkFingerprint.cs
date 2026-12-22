using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SysMgr.Infra;

public sealed record FirefoxBookmarkFingerprint(long SchemaVersion, string ContentDigest);

public static partial class FirefoxHistoryInspector
{
    /// <summary>在同一只读事务内核对书签全行、关键字、删除标记及引用页面的网址和 GUID。
    /// 用于独占工作副本的修改前后比较，不证明两个活跃数据库处于同一时刻。</summary>
    public static FirefoxBookmarkFingerprint CaptureBookmarkFingerprint(string databasePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(databasePath)) throw new ArgumentException("数据库必须为绝对路径", nameof(databasePath));
        var db = IntPtr.Zero;
        ProgressCallback progress = _ => ct.IsCancellationRequested ? 1 : 0;
        try
        {
            var opened = Open(Path.GetFullPath(databasePath), out db, 1 | 0x10000, IntPtr.Zero);
            if (opened != 0) throw Failure(db, opened, ct);
            Progress(db, 1000, progress, IntPtr.Zero);
            var timeout = BusyTimeout(db, 250);
            if (timeout != 0) throw Failure(db, timeout, ct);
            ExecuteBegin(db, ct);
            ValidateIntegrity(db, ct);
            ValidateBookmarkTree(db, ct);
            if (Scalar(db, "SELECT COUNT(*) FROM moz_bookmarks b WHERE b.fk IS NOT NULL AND NOT EXISTS (SELECT 1 FROM moz_places p WHERE p.id=b.fk)", ct) != 0
                || Scalar(db, "SELECT COUNT(*) FROM moz_keywords k WHERE NOT EXISTS (SELECT 1 FROM moz_places p WHERE p.id=k.place_id)", ct) != 0)
                throw new IOException("书签或关键字引用的页面缺失，停止处理");
            var version = Scalar(db, "PRAGMA user_version", ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var sql in new[]
            {
                "SELECT * FROM moz_bookmarks ORDER BY id",
                "SELECT * FROM moz_keywords ORDER BY id",
                "SELECT * FROM moz_bookmarks_deleted ORDER BY guid",
                "SELECT id,url,guid FROM moz_places p WHERE EXISTS (SELECT 1 FROM moz_bookmarks b WHERE b.fk=p.id) OR EXISTS (SELECT 1 FROM moz_keywords k WHERE k.place_id=p.id) ORDER BY id"
            }) HashRows(db, sql, hash, ct);
            ct.ThrowIfCancellationRequested();
            return new(version, Convert.ToHexString(hash.GetHashAndReset()));
        }
        finally
        {
            if (db != IntPtr.Zero) Close(db);
            GC.KeepAlive(progress);
        }
    }

    private static void ValidateBookmarkTree(IntPtr db, CancellationToken ct)
    {
        // 仅验证，不修复原有结构。UNION 按 id 去重，损坏环不会无限递归。
        var checks = new (string Sql, string Error)[]
        {
            ("SELECT COUNT(*) FROM moz_bookmarks WHERE parent=0 AND type=2 AND fk IS NULL AND position=0", "根目录不唯一或无效"),
            ("SELECT COUNT(*) FROM moz_bookmarks WHERE parent=0 AND NOT(type=2 AND fk IS NULL AND position=0)", "存在额外根节点"),
            ("SELECT COUNT(*) FROM moz_bookmarks WHERE typeof(id)<>'integer' OR id<=0 OR typeof(parent)<>'integer' OR parent<0 OR typeof(position)<>'integer' OR position<0 OR typeof(type)<>'integer' OR type NOT IN (1,2,3) OR typeof(guid)<>'text' OR length(guid)=0 OR (type=1 AND typeof(fk)<>'integer') OR (type IN (2,3) AND fk IS NOT NULL)", "节点字段无效"),
            ("SELECT COUNT(*) FROM (SELECT guid FROM moz_bookmarks GROUP BY guid HAVING COUNT(*)>1)", "节点 GUID 重复"),
            ("SELECT COUNT(*) FROM moz_bookmarks b WHERE b.parent<>0 AND NOT EXISTS(SELECT 1 FROM moz_bookmarks p WHERE p.id=b.parent AND p.type=2)", "父目录缺失或不是文件夹"),
            ("SELECT COUNT(*) FROM (SELECT parent FROM moz_bookmarks GROUP BY parent HAVING MIN(position)<>0 OR MAX(position)<>COUNT(*)-1 OR COUNT(DISTINCT position)<>COUNT(*))", "目录内顺序不连续或重复"),
            ("WITH RECURSIVE reachable(id) AS (SELECT id FROM moz_bookmarks WHERE parent=0 UNION SELECT b.id FROM moz_bookmarks b JOIN reachable r ON b.parent=r.id) SELECT COUNT(*) FROM moz_bookmarks WHERE id NOT IN (SELECT id FROM reachable)", "节点无法从根目录到达，可能存在循环引用")
        };
        for (var i = 0; i < checks.Length; i++)
        {
            var count = Scalar(db, checks[i].Sql, ct);
            if (count != (i == 0 ? 1 : 0)) throw new IOException($"书签树检查未通过：{checks[i].Error}");
        }
    }

    private static void HashRows(IntPtr db, string sql, IncrementalHash hash, CancellationToken ct)
    {
        var statement = IntPtr.Zero;
        var buffer = new byte[65536];
        void Number(long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
            hash.AppendData(buffer, 0, sizeof(long));
        }
        void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Number(bytes.Length);
            hash.AppendData(bytes);
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            var prepared = Prepare(db, sql, -1, out statement, IntPtr.Zero);
            if (prepared != 0) throw Failure(db, prepared, ct);
            if (ReadOnly(statement) == 0) throw new IOException("拒绝执行非只读检查语句");
            Text(sql);
            var columns = ColumnCount(statement);
            Number(columns);
            for (var i = 0; i < columns; i++) Text(Marshal.PtrToStringUTF8(ColumnName(statement, i)) ?? "");
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var stepped = Step(statement);
                if (stepped == 101) break;
                if (stepped != 100) throw Failure(db, stepped, ct);
                Number(100); // 行界限与类型、长度一起编码，区分 NULL/空串及字段拼接。
                for (var i = 0; i < columns; i++)
                {
                    var type = ColumnType(statement, i);
                    Number(type);
                    if (type == 5) continue;
                    if (type == 1) { Number(ColumnInt64(statement, i)); continue; }
                    if (type == 2) { Number(BitConverter.DoubleToInt64Bits(ColumnDouble(statement, i))); continue; }
                    var pointer = type == 3 ? ColumnText(statement, i) : ColumnBlob(statement, i);
                    var length = ColumnBytes(statement, i);
                    Number(length);
                    if (length > 0 && pointer == IntPtr.Zero) throw new IOException("无法读取书签字段");
                    for (var offset = 0; offset < length;)
                    {
                        ct.ThrowIfCancellationRequested();
                        var count = Math.Min(buffer.Length, length - offset);
                        Marshal.Copy(IntPtr.Add(pointer, offset), buffer, 0, count);
                        hash.AppendData(buffer, 0, count);
                        offset += count;
                    }
                }
            }
            Number(101);
        }
        finally { if (statement != IntPtr.Zero) FinalizeStatement(statement); }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_count", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnCount(IntPtr statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_name", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnName(IntPtr statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_type", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnType(IntPtr statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_double", CallingConvention = CallingConvention.Cdecl)]
    private static extern double ColumnDouble(IntPtr statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_blob", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnBlob(IntPtr statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnBytes(IntPtr statement, int column);
}
