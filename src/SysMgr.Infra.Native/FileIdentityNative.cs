using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace SysMgr.Infra.Native;

public static class FileIdentityNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { public byte DeleteFile; }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInformation(SafeFileHandle handle, int informationClass, out FileBasicInfo information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref FileDispositionInfo information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileIdInfo information, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    public static string? TryGetVolumeRoot(string path)
    {
        var existing = FindExistingAncestor(path);
        if (existing is null) return null;
        return TryGetVolumeRootForExistingPath(existing);
    }

    internal static string? FindExistingAncestor(string path)
    {
        var existing = Path.GetFullPath(path);
        while (true)
        {
            try { _ = File.GetAttributes(existing); break; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                var parent = Path.GetDirectoryName(existing.TrimEnd(Path.DirectorySeparatorChar));
                if (string.IsNullOrEmpty(parent) || !Path.IsPathFullyQualified(parent) || parent == existing) return null;
                existing = parent;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        return existing;
    }

    private static string? TryGetVolumeRootForExistingPath(string existing)
    {
        // Follow the leaf mount/link to identify the volume where data would actually reside.
        using var handle = CreateFileW(existing, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 1);
        if (length >= buffer.Capacity && length <= 32768)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 1);
        }
        if (length == 0 || length >= buffer.Capacity) return null;
        var final = buffer.ToString();
        var end = final.IndexOf('}');
        return final.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) && end > 0
            ? final[..(end + 1)] : null;
    }

    public static string GetIdentity(string path)
    {
        // Metadata-only access; backup semantics permits directory handles, open-reparse-point avoids following the leaf link.
        using var handle = CreateFileW(Path.GetFullPath(path), 0, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException("无法打开文件或目录以查询身份", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        return GetIdentity(handle);
    }

    private static string GetIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out var info, (uint)Marshal.SizeOf<FileIdInfo>()))
            throw new IOException("无法查询文件身份", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        if (info.Low == 0 && info.High == 0) throw new IOException("文件系统未返回有效文件身份");
        return $"{info.Volume:X16}:{info.High:X16}{info.Low:X16}";
    }

    /// <summary>Only delete the ordinary file opened and verified by this handle; false means identity/type/ancestry changed.</summary>
    public static bool DeleteFileIfIdentityMatches(string path, string expectedIdentity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // DELETE + FILE_READ_ATTRIBUTES, share reads only: do not permit concurrent writes/renames through new handles.
        var fullPath = Path.GetFullPath(path);
        using var handle = CreateFileW(fullPath, 0x00010080, 1, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("无法打开文件进行身份受限删除", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        if (!GetBasicInformation(handle, 0, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
            throw new IOException("无法核对删除句柄的文件类型", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        if (((FileAttributes)basic.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
            || GetIdentity(handle) != expectedIdentity) return false;
        for (var parent = new DirectoryInfo(fullPath).Parent; parent is not null; parent = parent.Parent)
        {
            ct.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(parent.FullName);
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        }
        ct.ThrowIfCancellationRequested();
        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>()))
            throw new IOException("无法标记已核对文件进行删除", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        return true;
    }
}
