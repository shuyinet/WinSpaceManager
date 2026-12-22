namespace SysMgr.Core.SystemAccess;

/// <summary>在操作边界检查目标及现有祖先；不提供原子路径锁定。</summary>
public static class FileSystemLinkGuard
{
    public static void EnsureNoLinks(string path, bool requireExists = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new IOException("文件操作需要绝对路径");
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"路径包含文件系统链接：{path}");
        }
        catch (FileNotFoundException) when (!requireExists) { }
        catch (DirectoryNotFoundException) when (!requireExists) { }
        for (var directory = new DirectoryInfo(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"路径的祖先包含目录链接：{path}");
    }
}
