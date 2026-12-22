using System.Runtime.InteropServices;

namespace SysMgr.Infra.Native;

public static class DirectoryCreationNative
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    public static void CreateNew(string path)
    {
        if (CreateDirectoryW(Path.GetFullPath(path), IntPtr.Zero)) return;
        var error = Marshal.GetLastWin32Error();
        throw new IOException($"无法新建目标目录（位置可能已被占用）：{path}", new System.ComponentModel.Win32Exception(error));
    }
}
