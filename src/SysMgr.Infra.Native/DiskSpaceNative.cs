using System.Runtime.InteropServices;

namespace SysMgr.Infra.Native;

public static class DiskSpaceNative
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    public static long GetAllocationUnitBytes(string destination)
    {
        var directory = ResolveDirectory(destination);
        var root = FileIdentityNative.TryGetVolumeRoot(directory) ?? Path.GetPathRoot(directory)!;
        if (!Path.EndsInDirectorySeparator(root)) root += Path.DirectorySeparatorChar;
        if (!GetDiskFreeSpaceW(root, out var sectors, out var bytes, out _, out _))
            throw new IOException("无法查询目标卷分配单元", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        var unit = checked((long)sectors * bytes);
        if (unit <= 0) throw new IOException("目标卷返回无效分配单元");
        return unit;
    }

    public static long GetAvailableBytes(string destination)
        => GetCapacity(destination).AvailableBytes;

    /// <summary>同一次系统查询返回总容量及当前调用者可用空间。</summary>
    public static (long TotalBytes, long AvailableBytes) GetCapacity(string destination)
    {
        var directory = ResolveDirectory(destination);
        if (!GetDiskFreeSpaceExW(directory, out var available, out var total, out _))
            throw new IOException("无法查询目标所在卷的可用空间", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        if (available > long.MaxValue || total > long.MaxValue) throw new IOException("目标卷容量超出支持范围");
        return ((long)total, (long)available);
    }

    private static string ResolveDirectory(string destination)
    {
        if (!Path.IsPathFullyQualified(destination)) throw new ArgumentException("目标必须为绝对路径", nameof(destination));
        var existing = FileIdentityNative.FindExistingAncestor(destination)
            ?? throw new IOException("无法找到可读取的目标目录或父目录");
        if (!File.GetAttributes(existing).HasFlag(FileAttributes.Directory))
            throw new IOException("目标路径或其祖先已被文件占用");
        return Path.EndsInDirectorySeparator(existing) ? existing : existing + Path.DirectorySeparatorChar;
    }
}
