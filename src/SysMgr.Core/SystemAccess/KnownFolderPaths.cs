namespace SysMgr.Core.SystemAccess;

/// <summary>比较保存路径设置，不访问文件系统或展开环境变量。</summary>
public static class KnownFolderPaths
{
    public static bool AreEquivalent(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)
            || !Path.IsPathFullyQualified(first) || !Path.IsPathFullyQualified(second)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
