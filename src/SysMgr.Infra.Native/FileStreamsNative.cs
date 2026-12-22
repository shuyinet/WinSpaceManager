using System.Runtime.InteropServices;
namespace SysMgr.Infra.Native;
public static class FileStreamsNative
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstStreamW(string path, int level, out StreamData data, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStreamW(IntPtr handle, out StreamData data);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);

    public static IReadOnlyList<string> Enumerate(string path)
    {
        var handle = FindFirstStreamW(Path.GetFullPath(path), 0, out var data, 0);
        if (handle == new IntPtr(-1))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 38) return Array.Empty<string>();
            if (error == 87 && File.Exists(path)) return new[] { "::$DATA" };
            throw new IOException("无法枚举文件数据流", new System.ComponentModel.Win32Exception(error));
        }
        try
        {
            var names = new List<string> { data.Name };
            while (FindNextStreamW(handle, out data)) names.Add(data.Name);
            var error = Marshal.GetLastWin32Error();
            if (error != 38) throw new IOException("文件数据流枚举未完成", new System.ComponentModel.Win32Exception(error));
            return names;
        }
        finally { FindClose(handle); }
    }

    /// <summary>主数据流和命名数据流的逻辑字节总数，不打开各个数据流读取内容。</summary>
    public static long GetTotalSize(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var handle = FindFirstStreamW(Path.GetFullPath(path), 0, out var data, 0);
        if (handle == new IntPtr(-1))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 38) return 0;
            if (error == 87 && File.Exists(path)) return new FileInfo(path).Length;
            throw new IOException("无法计量文件数据流", new System.ComponentModel.Win32Exception(error));
        }
        try
        {
            long total = 0;
            do
            {
                ct.ThrowIfCancellationRequested();
                total = checked(total + data.Size);
            } while (FindNextStreamW(handle, out data));
            var error = Marshal.GetLastWin32Error();
            if (error != 38) throw new IOException("文件数据流计量未完成", new System.ComponentModel.Win32Exception(error));
            ct.ThrowIfCancellationRequested();
            return total;
        }
        finally { FindClose(handle); }
    }
}
