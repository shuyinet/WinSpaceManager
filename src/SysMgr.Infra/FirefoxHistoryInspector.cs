using System.Runtime.InteropServices;

namespace SysMgr.Infra;

public sealed record FirefoxHistorySummary(long SchemaVersion, long VisitCount, long BookmarkCount,
    long PageCount, long ReferencedPageCount);

/// <summary>在一个只读事务中检查 Places 数据库；不创建缺失数据库，不执行清理。</summary>
public static partial class FirefoxHistoryInspector
{
    public static FirefoxHistorySummary Inspect(string databasePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(databasePath)) throw new ArgumentException("数据库必须为绝对路径", nameof(databasePath));
        var db = IntPtr.Zero;
        ProgressCallback progress = _ => ct.IsCancellationRequested ? 1 : 0;
        try
        {
            var opened = Open(Path.GetFullPath(databasePath), out db, 0x00000001 | 0x00010000, IntPtr.Zero);
            if (opened != 0) throw Failure(db, opened, ct);
            Progress(db, 1000, progress, IntPtr.Zero);
            var timeout = BusyTimeout(db, 250);
            if (timeout != 0) throw Failure(db, timeout, ct);
            ExecuteBegin(db, ct);
            ValidateIntegrity(db, ct);
            var result = new FirefoxHistorySummary(
                Scalar(db, "PRAGMA user_version", ct),
                Scalar(db, "SELECT COUNT(*) FROM moz_historyvisits", ct),
                Scalar(db, "SELECT COUNT(*) FROM moz_bookmarks WHERE type = 1", ct),
                Scalar(db, "SELECT COUNT(*) FROM moz_places", ct),
                Scalar(db, "SELECT COUNT(*) FROM moz_places WHERE foreign_count > 0", ct));
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (db != IntPtr.Zero) Close(db);
            GC.KeepAlive(progress);
        }
    }

    private static void ValidateIntegrity(IntPtr db, CancellationToken ct)
    {
        // integrity_check 不包含外键检查；两者均在与计数相同的只读事务内执行。
        ValidateCheck(db, "PRAGMA main.integrity_check(1)", expectOk: true, ct);
        ValidateCheck(db, "PRAGMA main.foreign_key_check", expectOk: false, ct);
    }

    private static void ValidateCheck(IntPtr db, string sql, bool expectOk, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var statement = IntPtr.Zero;
        try
        {
            var prepared = Prepare(db, sql, -1, out statement, IntPtr.Zero);
            if (prepared != 0) throw Failure(db, prepared, ct);
            if (ReadOnly(statement) == 0) throw new IOException("拒绝执行非只读检查语句");
            var stepped = Step(statement);
            ct.ThrowIfCancellationRequested();
            if (expectOk)
            {
                if (stepped != 100) throw Failure(db, stepped, ct);
                if (!string.Equals(Marshal.PtrToStringUTF8(ColumnText(statement, 0)), "ok", StringComparison.Ordinal))
                    throw new IOException("Firefox 数据库完整性检查未通过，停止处理");
                stepped = Step(statement);
            }
            else if (stepped == 100)
                throw new IOException("Firefox 数据库存在无效外键引用，停止处理");
            if (stepped != 101) throw Failure(db, stepped, ct);
            ct.ThrowIfCancellationRequested();
        }
        finally { if (statement != IntPtr.Zero) FinalizeStatement(statement); }
    }

    private static long Scalar(IntPtr db, string sql, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var statement = IntPtr.Zero;
        try
        {
            var prepared = Prepare(db, sql, -1, out statement, IntPtr.Zero);
            if (prepared != 0) throw Failure(db, prepared, ct);
            if (ReadOnly(statement) == 0) throw new IOException("拒绝执行非只读检查语句");
            var stepped = Step(statement);
            if (stepped != 100) throw Failure(db, stepped, ct);
            return ColumnInt64(statement, 0);
        }
        finally { if (statement != IntPtr.Zero) FinalizeStatement(statement); }
    }

    private static void ExecuteBegin(IntPtr db, CancellationToken ct)
    {
        var statement = IntPtr.Zero;
        try
        {
            var prepared = Prepare(db, "BEGIN", -1, out statement, IntPtr.Zero);
            if (prepared != 0) throw Failure(db, prepared, ct);
            var stepped = Step(statement);
            if (stepped != 101) throw Failure(db, stepped, ct);
        }
        finally { if (statement != IntPtr.Zero) FinalizeStatement(statement); }
    }

    private static IOException Failure(IntPtr db, int code, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var detail = db == IntPtr.Zero ? "无法打开数据库" : Marshal.PtrToStringUTF8(ErrorMessage(db));
        return new IOException($"Firefox 数据库操作失败（SQLite {code}）：{detail}");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProgressCallback(IntPtr state);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Close(IntPtr db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Step(IntPtr statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FinalizeStatement(IntPtr statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_stmt_readonly", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReadOnly(IntPtr statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern long ColumnInt64(IntPtr statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnText(IntPtr statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ErrorMessage(IntPtr db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BusyTimeout(IntPtr db, int milliseconds);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_progress_handler", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Progress(IntPtr db, int operations, ProgressCallback callback, IntPtr state);
}
