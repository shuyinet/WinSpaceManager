using System.IO;

namespace SysMgr.App.ViewModels;

internal static class MigrationDestinationDefaults
{
    public static string Build(string sourceRoot, string folderName)
    {
        try
        {
            var candidates = new List<(string Root, long AvailableBytes)>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                        candidates.Add((drive.RootDirectory.FullName, drive.AvailableFreeSpace));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return Choose(sourceRoot, candidates, SysMgr.Infra.Native.FileIdentityNative.TryGetVolumeRoot, folderName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    public static string Choose(string sourceRoot, IEnumerable<(string Root, long AvailableBytes)> candidates,
        Func<string, string?> volumeRoot, string folderName)
    {
        var sourceVolume = volumeRoot(sourceRoot);
        if (sourceVolume is null) return string.Empty;
        foreach (var candidate in candidates.Where(candidate => candidate.AvailableBytes > 0)
                     .OrderByDescending(candidate => candidate.AvailableBytes).ThenBy(candidate => candidate.Root, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var volume = volumeRoot(candidate.Root);
                if (volume is not null && !string.Equals(volume, sourceVolume, StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(candidate.Root, folderName);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return string.Empty;
    }
}
