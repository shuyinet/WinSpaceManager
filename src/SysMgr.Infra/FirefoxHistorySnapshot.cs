using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SysMgr.Infra;

public static partial class FirefoxHistoryInspector
{
    /// <summary>
    /// 创建包含已提交 WAL 数据的一致性副本。目标必须不存在，且位于调用方独占的工作目录。
    /// 失败时保留未完成副本供调用方清理；不得将其用于发布或恢复。
    /// 此同步方法应在后台线程调用。
    /// </summary>
    public static FirefoxHistorySummary CreateConsistentCopy(string sourcePath, string destinationPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(sourcePath) || !Path.IsPathFullyQualified(destinationPath))
            throw new ArgumentException("数据库和工作副本必须使用绝对路径");
        sourcePath = Path.GetFullPath(sourcePath);
        destinationPath = Path.GetFullPath(destinationPath);
        if (string.Equals(sourcePath, destinationPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("工作副本不能覆盖源数据库");
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (File.Exists(destinationPath + suffix) || Directory.Exists(destinationPath + suffix))
                throw new IOException("工作副本位置已被占用");

        var source = IntPtr.Zero;
        var destination = IntPtr.Zero;
        var backup = IntPtr.Zero;
        try
        {
            var opened = Open(sourcePath, out source, 1 | 0x10000, IntPtr.Zero);
            if (opened != 0) throw Failure(source, opened, ct);
            ct.ThrowIfCancellationRequested();
            // CreateNew 原子拒绝已有主文件；保留句柄，阻止处理期间被替换或删除。
            using var owner = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            try
            {
                opened = Open(destinationPath, out destination, 2 | 0x10000, IntPtr.Zero);
                if (opened != 0) throw Failure(destination, opened, ct);
                backup = BackupInit(destination, "main", source, "main");
                if (backup == IntPtr.Zero) throw Failure(destination, ErrorCode(destination), ct);
                var elapsed = Stopwatch.StartNew();
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (elapsed.Elapsed > TimeSpan.FromSeconds(30))
                        throw new IOException("数据库副本创建超时，请关闭 Firefox 后重试");
                    var result = BackupStep(backup, 128);
                    if (result == 101) break;
                    if (result == 0) continue;
                    if (result is not (5 or 6)) throw Failure(destination, result, ct);
                    if (ct.WaitHandle.WaitOne(10)) ct.ThrowIfCancellationRequested();
                }
                var finished = BackupFinish(backup);
                backup = IntPtr.Zero;
                if (finished != 0) throw Failure(destination, finished, ct);
            }
            finally
            {
                if (backup != IntPtr.Zero) { BackupFinish(backup); backup = IntPtr.Zero; }
                if (destination != IntPtr.Zero) { Close(destination); destination = IntPtr.Zero; }
            }
            owner.Flush(true);
            return Inspect(destinationPath, ct);
        }
        finally
        {
            if (source != IntPtr.Zero) Close(source);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_init", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr BackupInit(IntPtr destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string destinationName,
        IntPtr source, [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BackupStep(IntPtr backup, int pages);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_finish", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BackupFinish(IntPtr backup);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_errcode", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ErrorCode(IntPtr db);
}
