using System.ComponentModel;
using System.Diagnostics;
using SysMgr.Core.SystemAccess;

namespace SysMgr.Infra;

/// <summary>
/// 进程查询实现（IProcessQuery 端口）。
/// </summary>
public sealed class ProcessQueryFacade : IProcessQuery
{
    /// <inheritdoc />
    public IReadOnlyCollection<ProcessInfo> Enumerate()
    {
        var result = new List<ProcessInfo>();
        foreach (var process in Process.GetProcesses())
            using (process)
            {
                int id;
                string name;
                try { id = process.Id; name = process.ProcessName; }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { continue; }
                string? path = null;
                try
                {
                    path = process.MainModule?.FileName;
                }
                catch (Win32Exception)
                {
                    // 系统进程无权限读取模块
                }
                catch (InvalidOperationException)
                {
                    // 枚举期间进程已退出
                }
                result.Add(new ProcessInfo(id, name, path));
            }
        return result;
    }

    /// <inheritdoc />
    public void Kill(int processId, bool entireProcessTree)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processId);
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return; }
        using (process)
        {
            try { process.Kill(entireProcessTree); }
            catch (InvalidOperationException) when (process.HasExited) { return; }
            if (!process.WaitForExit(5000)) throw new IOException($"进程 {processId} 尚未退出，已停止后续操作");
        }
    }
}
