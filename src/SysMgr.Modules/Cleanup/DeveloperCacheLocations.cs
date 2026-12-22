namespace SysMgr.Modules.Cleanup;

public sealed record DeveloperCacheLocations(string? PipRoot = null, string? NpmRoot = null,
    string? NuGetPackagesRoot = null, string? NuGetHttpRoot = null, string? NuGetPluginsRoot = null, string? NpmLogsRoot = null)
{
    public DeveloperCacheLocations Normalize() => new(NormalizePath(PipRoot, "pip"), NormalizePath(NpmRoot, "npm"),
        NormalizePath(NuGetPackagesRoot, "NuGet 全局包"), NormalizePath(NuGetHttpRoot, "NuGet HTTP"),
        NormalizePath(NuGetPluginsRoot, "NuGet 插件"), NormalizePath(NpmLogsRoot, "npm 日志"));

    public static string? NormalizePath(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = value.Trim();
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException($"{name} 缓存目录必须为绝对路径");
        var fullPath = Path.GetFullPath(path);
        var comparisonPath = fullPath;
        if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            comparisonPath = Path.GetFullPath(@"\\" + fullPath[8..]);
        else if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) && fullPath.Length >= 7 && fullPath[5] == ':')
            comparisonPath = Path.GetFullPath(fullPath[4..]);
        else if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException($"{name} 缓存目录需要常规磁盘或网络共享路径");
        if (string.Equals(Path.TrimEndingDirectorySeparator(comparisonPath),
            Path.TrimEndingDirectorySeparator(Path.GetPathRoot(comparisonPath)!), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{name} 缓存目录不能是磁盘或共享根目录，请选择实际缓存文件夹");
        var protectedFolders = new[]
        {
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.CommonDocuments,
            Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System, Environment.SpecialFolder.SystemX86,
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86
        };
        foreach (var folder in protectedFolders)
        {
            var root = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (Internal.FileUtilities.IsNormalizedPathUnder(Path.GetFullPath(root), comparisonPath))
                throw new ArgumentException($"{name} 缓存目录不能覆盖系统或个人数据保护范围，请选择具体缓存文件夹");
        }
        return Path.TrimEndingDirectorySeparator(fullPath);
    }
}
