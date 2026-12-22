namespace SysMgr.Modules.Internal;

/// <summary>
/// 模块层共享文件系统工具。各模块的目录大小估算/超时降级口径集中在此，避免重复实现。
/// </summary>
internal static class FileUtilities
{
    public static bool ContainsDirectoryLink(string path)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        return false;
    }

    /// <summary>展开环境变量并取完整路径；路径非法时返回原值。</summary>
    public static string Normalize(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        try
        {
            return Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return expanded;
        }
    }

    /// <summary>文件或目录大小；不存在返回 0。</summary>
    public static long TryGetSize(string path)
        => Measure(path, timeout: null, out _);

    public static long TryGetSize(string path, CancellationToken ct)
        => Measure(path, timeout: null, out _, ct);

    /// <summary>
    /// 测量文件/目录大小。
    /// timeout=null 不限时；超时返回已累加部分且 completed=false（调用方据此降级）。
    /// 不跟随 reparse point；拒绝访问项跳过。
    /// includeStreams=true 时统计每个文件全部数据流的逻辑字节，不包含目录数据流或物理分配量。
    /// </summary>
    public static long Measure(string path, TimeSpan? timeout, out bool completed, CancellationToken ct = default, IReadOnlyCollection<string>? excludedPaths = null, bool includeStreams = false,
        Action<string, int, long>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        completed = true;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        bool BudgetExpired() => timeout is { } budget && System.Diagnostics.Stopwatch.GetElapsedTime(started) > budget;
        path = Path.GetFullPath(path);
        var measuredFiles = 0;
        var lastReportedCount = -1;
        string? lastReportedPath = null;
        var lastReportedAt = started;
        void Report(string currentPath, long bytes, bool force = false)
        {
            if (progress is null || (measuredFiles == lastReportedCount && currentPath == lastReportedPath)) return;
            if (!force && !(measuredFiles == 1 && lastReportedCount != 1)
                && System.Diagnostics.Stopwatch.GetElapsedTime(lastReportedAt) < TimeSpan.FromMilliseconds(200)) return;
            ct.ThrowIfCancellationRequested();
            progress(currentPath, measuredFiles, bytes);
            lastReportedCount = measuredFiles;
            lastReportedPath = currentPath;
            lastReportedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            ct.ThrowIfCancellationRequested();
        }
        Report(path, 0, force: true);
        var normalizedExclusions = excludedPaths?.Select(excluded => Normalize(excluded).TrimEnd(Path.DirectorySeparatorChar)).ToArray()
            ?? Array.Empty<string>();
        bool IsExcluded(string candidate)
        {
            foreach (var excluded in normalizedExclusions)
                if (IsNormalizedPathUnder(candidate, excluded)) return true;
            return false;
        }
        if (IsExcluded(path)) return 0;
        if (BudgetExpired()) { completed = false; return 0; }
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { completed = false; return 0; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) { completed = false; return 0; }
        try
        {
            var directory = attributes.HasFlag(FileAttributes.Directory) ? path : Path.GetDirectoryName(path);
            if (directory is not null && ContainsDirectoryLink(directory)) { completed = false; return 0; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { completed = false; return 0; }
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            try
            {
                var size = includeStreams ? SysMgr.Infra.Native.FileStreamsNative.GetTotalSize(path, ct) : new FileInfo(path).Length;
                measuredFiles++;
                Report(path, size, force: true);
                ct.ThrowIfCancellationRequested();
                completed = !BudgetExpired();
                return size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { completed = false; return 0; }
        }
        long total = 0;
        var pending = new Stack<string>();
        var reportedChildDirectory = false;
        pending.Push(path);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (BudgetExpired())
            {
                completed = false;
                return total;
            }

            var dir = pending.Pop();
            if (IsExcluded(dir)) continue;
            try
            {
                SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
                var firstEmptyChild = measuredFiles == 0 && !reportedChildDirectory && dir != path;
                Report(dir, total, force: firstEmptyChild);
                if (dir != path) reportedChildDirectory = true;
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) { completed = false; continue; }
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (BudgetExpired()) { completed = false; return total; }
                        if (IsExcluded(entry.FullName)) continue;
                        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) { completed = false; continue; }
                        if (entry is DirectoryInfo) pending.Push(entry.FullName);
                        else if (entry is FileInfo file)
                        {
                            if (includeStreams) SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(file.FullName, requireExists: true);
                            total = checked(total + (includeStreams
                                ? SysMgr.Infra.Native.FileStreamsNative.GetTotalSize(file.FullName, ct) : file.Length));
                            measuredFiles++;
                            Report(file.FullName, total);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        completed = false;
                    }
                }
                SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                completed = false;
            }
        }
        Report(path, total, force: true);
        return total;
    }

    /// <summary>路径前缀判断（OrdinalIgnoreCase，按规范化完整路径）。</summary>
    public static bool IsUnder(string candidate, string ancestor)
    {
        var fullCandidate = Normalize(candidate).TrimEnd(Path.DirectorySeparatorChar);
        var fullAncestor = Normalize(ancestor).TrimEnd(Path.DirectorySeparatorChar);
        return IsNormalizedPathUnder(fullCandidate, fullAncestor);
    }

    /// <summary>仅用于已规范化的绝对路径，按路径边界比较而不分配前缀字符串。</summary>
    public static bool IsNormalizedPathUnder(string candidate, string ancestor)
    {
        var root = ancestor.TrimEnd(Path.DirectorySeparatorChar);
        return candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
            || (candidate.Length > root.Length && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && candidate[root.Length] == Path.DirectorySeparatorChar);
    }

    /// <summary>获取路径所在卷根，如 "C:\"；失败返回 null。</summary>
    public static string? GetDriveRoot(string path)
    {
        try
        {
            return new DriveInfo(Normalize(path)).RootDirectory.Name;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return null;
        }
    }
}
