using System.Runtime.InteropServices;
using SysMgr.Core.SystemAccess;

namespace SysMgr.Infra;

public static partial class FirefoxHistoryInspector
{
    /// <summary>查询配置组登记路径；仅以只读方式打开现有数据库，不创建或迁移数据库。</summary>
    public static IReadOnlyList<string> ReadProfileStorePaths(string databasePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckProfileStorePaths(databasePath);
        var db = IntPtr.Zero;
        var statement = IntPtr.Zero;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        ProgressCallback progress = _ => ct.IsCancellationRequested || timer.Elapsed > TimeSpan.FromSeconds(10) ? 1 : 0;
        try
        {
            var opened = Open(Path.GetFullPath(databasePath), out db, 1 | 0x10000, IntPtr.Zero);
            if (opened != 0) throw Failure(db, opened, ct);
            Progress(db, 1000, progress, IntPtr.Zero);
            var timeout = BusyTimeout(db, 250);
            if (timeout != 0) throw Failure(db, timeout, ct);
            ExecuteBegin(db, ct);
            ValidateIntegrity(db, ct);
            var prepared = Prepare(db, "SELECT path, length(path), instr(path,char(0)) FROM Profiles LIMIT 10001", -1, out statement, IntPtr.Zero);
            if (prepared != 0) throw Failure(db, prepared, ct);
            if (ReadOnly(statement) == 0) throw new IOException("配置组查询不是只读语句");
            var result = new List<string>();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var stepped = Step(statement);
                if (stepped == 101) break;
                if (stepped != 100) throw Failure(db, stepped, ct);
                if (result.Count >= 10000 || ColumnInt64(statement, 1) is <= 0 or > 32767 || ColumnInt64(statement, 2) != 0)
                    throw new IOException("配置组路径数量或长度超出读取范围");
                result.Add(Marshal.PtrToStringUTF8(ColumnText(statement, 0)) ?? throw new IOException("配置组包含无效路径"));
            }
            CheckProfileStorePaths(databasePath);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (statement != IntPtr.Zero) FinalizeStatement(statement);
            if (db != IntPtr.Zero) Close(db);
            GC.KeepAlive(progress);
        }
    }

    private static void CheckProfileStorePaths(string databasePath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var path = databasePath + suffix;
            FileSystemLinkGuard.EnsureNoLinks(path, requireExists: suffix.Length == 0);
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                    throw new IOException($"配置组数据库文件位置被目录占用：{path}");
            }
            catch (Exception error) when (suffix.Length > 0 && error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }
}
