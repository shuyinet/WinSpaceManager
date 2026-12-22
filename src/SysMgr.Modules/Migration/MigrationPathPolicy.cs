namespace SysMgr.Modules.Migration;

public static class MigrationPathPolicy
{
    public static string ValidateSpaceRecoveryDestination(IEnumerable<string> sources, string destination)
        => ValidateSpaceRecoveryDestination(sources, destination, null, CancellationToken.None);

    public static Task<string> ValidateSpaceRecoveryDestinationAsync(IEnumerable<string> sources, string destination, CancellationToken ct)
    {
        var paths = sources.ToArray();
        return Task.Run(() => ValidateSpaceRecoveryDestination(paths, destination,
            SysMgr.Infra.Native.FileIdentityNative.TryGetVolumeRoot, ct), ct);
    }

    internal static string ValidateSpaceRecoveryDestination(IEnumerable<string> sources, string destination,
        Func<string, string?>? volumeRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathFullyQualified(destination.Trim()))
            throw new ArgumentException("搬家目标必须为绝对路径");
        var full = Path.GetFullPath(destination.Trim());
        var paths = sources.ToArray();
        if (paths.Length == 0) throw new ArgumentException("请先选择要搬家的项目");
        ct.ThrowIfCancellationRequested();
        var destinationVolume = volumeRoot?.Invoke(full);
        ct.ThrowIfCancellationRequested();
        foreach (var source in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(source)) throw new ArgumentException("源位置必须为绝对路径");
            var sourceVolume = volumeRoot?.Invoke(source);
            ct.ThrowIfCancellationRequested();
            var sameVolume = sourceVolume is not null && destinationVolume is not null
                ? string.Equals(sourceVolume, destinationVolume, StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetPathRoot(Path.GetFullPath(source)), Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase);
            if (sameVolume)
                throw new ArgumentException("请选择其他磁盘，同一磁盘内移动不能释放该盘空间");
        }
        ct.ThrowIfCancellationRequested();
        return full;
    }

    public static bool ContainsDirectoryLink(string path)
        => SysMgr.Modules.Internal.FileUtilities.ContainsDirectoryLink(path);

    public static bool IsProtectedSource(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar);
        return IsSharedRoot(path) || full.Equals(windows, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSharedRoot(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(full, Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return true;
        var folders = new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonProgramFiles,
            Environment.SpecialFolder.CommonProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.UserProfile };
        return folders.Select(Environment.GetFolderPath).Where(root => !string.IsNullOrWhiteSpace(root))
            .Any(root => string.Equals(full, Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
    }
}
