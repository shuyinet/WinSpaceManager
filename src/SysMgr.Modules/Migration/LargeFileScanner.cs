using System.IO;

namespace SysMgr.Modules.Migration;

/// <summary>大文件分类（大文件搬家页的聚合维度）。</summary>
public enum LargeFileCategory
{
    Installer,
    Archive,
    Log,
    Video,
    Image,
    Other
}

/// <summary>扫描到的大文件条目。</summary>
public sealed record LargeFileEntry(string Path, string Name, long SizeBytes, LargeFileCategory Category);
public sealed record LargeFileScanReport(List<LargeFileEntry> Entries, int UnreadableCount, IReadOnlyList<string> Samples);

/// <summary>
/// 大文件扫描器：全盘（C:）枚举候选文件，按扩展名归类。
/// 跳过 Windows、回收站、卷影等系统目录与系统文件，避免误搬导致系统异常。
/// </summary>
public sealed class LargeFileScanner
{
    /// <summary>默认最小体积 50MB（与同类产品口径一致，低于此值搬家收益有限）。</summary>
    public const long DefaultMinSizeBytes = 50L * 1024 * 1024;

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "$Recycle.Bin", "System Volume Information",
        "Recovery", "PerfLogs", "WinSxS",
        "Program Files", "Program Files (x86)",
        "node_modules", ".git", ".svn"
    };

    /// <summary>系统盘根目录下的系统文件，绝不可搬家。</summary>
    private static readonly HashSet<string> SkippedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "swapfile.sys", "pagefile.sys", "hiberfil.sys",
        "DumpStack.log", "DumpStack.log.tmp", "bootmgr", "BOOTNXT"
    };

    private static readonly Dictionary<string, LargeFileCategory> CategoryMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".exe"] = LargeFileCategory.Installer,
        [".msi"] = LargeFileCategory.Installer,
        [".msix"] = LargeFileCategory.Installer,
        [".appx"] = LargeFileCategory.Installer,
        [".appxbundle"] = LargeFileCategory.Installer,
        [".msu"] = LargeFileCategory.Installer,

        [".zip"] = LargeFileCategory.Archive,
        [".rar"] = LargeFileCategory.Archive,
        [".7z"] = LargeFileCategory.Archive,
        [".tar"] = LargeFileCategory.Archive,
        [".gz"] = LargeFileCategory.Archive,
        [".tgz"] = LargeFileCategory.Archive,
        [".bz2"] = LargeFileCategory.Archive,
        [".xz"] = LargeFileCategory.Archive,
        [".cab"] = LargeFileCategory.Archive,

        [".log"] = LargeFileCategory.Log,
        [".etl"] = LargeFileCategory.Log,
        [".dmp"] = LargeFileCategory.Log,
        [".mdmp"] = LargeFileCategory.Log,
        [".bak"] = LargeFileCategory.Log,
        [".old"] = LargeFileCategory.Log,

        [".mp4"] = LargeFileCategory.Video,
        [".mkv"] = LargeFileCategory.Video,
        [".avi"] = LargeFileCategory.Video,
        [".mov"] = LargeFileCategory.Video,
        [".wmv"] = LargeFileCategory.Video,
        [".flv"] = LargeFileCategory.Video,

        [".iso"] = LargeFileCategory.Image,
        [".img"] = LargeFileCategory.Image,
        [".vhd"] = LargeFileCategory.Image,
        [".vhdx"] = LargeFileCategory.Image,
        [".wim"] = LargeFileCategory.Image,
        [".esd"] = LargeFileCategory.Image
    };

    /// <summary>
    /// 扫描常见大文件目录（后台线程执行）。
    /// </summary>
    public Task<List<LargeFileEntry>> ScanAsync(
        long minSizeBytes,
        IProgress<int>? progress,
        CancellationToken ct)
        => ScanAsync(@"C:\", minSizeBytes, progress, ct);

    public async Task<List<LargeFileEntry>> ScanAsync(
        string root, long minSizeBytes, IProgress<int>? progress, CancellationToken ct)
        => (await ScanWithReportAsync(root, minSizeBytes, progress, ct)).Entries;

    public Task<LargeFileScanReport> ScanWithReportAsync(
        string root, long minSizeBytes, IProgress<int>? progress, CancellationToken ct,
        IReadOnlyCollection<string>? excludedPaths = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minSizeBytes);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("扫描目录必须为绝对路径", nameof(root));
        var fullRoot = Path.GetFullPath(root);
        var exclusions = (excludedPaths ?? []).Select(path => Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path) : throw new ArgumentException("排除路径必须为绝对路径", nameof(excludedPaths))).ToArray();
        return Task.Run(() => Scan(fullRoot, minSizeBytes, progress, ct, exclusions), ct);
    }

    private static LargeFileScanReport Scan(string scanRoot, long minSizeBytes, IProgress<int>? progress, CancellationToken ct, string[] exclusions)
    {
        ct.ThrowIfCancellationRequested();
        bool IsExcluded(string path) => exclusions.Any(excluded => Internal.FileUtilities.IsNormalizedPathUnder(path, excluded));
        if (IsExcluded(scanRoot)) return new LargeFileScanReport([], 0, []);
        if (MigrationPathPolicy.ContainsDirectoryLink(scanRoot))
            throw new IOException("扫描目录包含联接或符号链接，请选择实际目录");
        if (!File.GetAttributes(scanRoot).HasFlag(FileAttributes.Directory))
            throw new ArgumentException("扫描位置不是目录", nameof(scanRoot));
        var results = new List<LargeFileEntry>();
        var unreadable = 0;
        var samples = new List<string>();
        void RecordUnreadable(string path, Exception error)
        {
            unreadable++;
            if (samples.Count < 10) samples.Add($"{path}：{error.Message}");
        }
        var scanned = 0;
        var lastReported = -1;
        var feedback = System.Diagnostics.Stopwatch.StartNew();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (root, recursive) in new[] { (scanRoot, true) })
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException($"扫描目录不存在或无法访问：{root}");
            }

            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = pending.Pop();
                if (IsExcluded(dir)) continue;
                if (!visited.Add(dir))
                {
                    continue;
                }

                try
                {
                    SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
                    if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                    {
                        RecordUnreadable(dir, new IOException("目录包含链接，未扫描链接目标"));
                        continue;
                    }
                    foreach (var info in new DirectoryInfo(dir).EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (IsExcluded(info.FullName)) continue;
                        scanned++;
                        if (scanned % 200 == 0 && (lastReported < 0 || feedback.ElapsedMilliseconds >= 200))
                        {
                            progress?.Report(scanned);
                            lastReported = scanned;
                            feedback.Restart();
                            ct.ThrowIfCancellationRequested();
                            SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
                        }

                        try
                        {
                            var attributes = info.Attributes;
                            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                            {
                                RecordUnreadable(info.FullName, new IOException("文件包含链接，未扫描链接目标"));
                                continue;
                            }
                            if (!info.Exists || info.Length < minSizeBytes
                                || SkippedFileNames.Contains(info.Name)
                                || attributes.HasFlag(FileAttributes.System))
                            {
                                continue;
                            }

                            SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(info.FullName, requireExists: true);
                            var category = Classify(info.Extension);
                            results.Add(new LargeFileEntry(
                                info.FullName,
                                info.Name,
                                info.Length,
                                category));
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            RecordUnreadable(info.FullName, ex);
                        }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    if (string.Equals(dir, scanRoot, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"无法读取扫描根目录：{scanRoot}", ex);
                    RecordUnreadable(dir, ex);
                    continue;
                }

                if (!recursive)
                {
                    continue;
                }

                try
                {
                    SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (IsExcluded(sub)) continue;
                        var name = Path.GetFileName(sub);
                        if (SkippedDirectoryNames.Contains(name)
                            && (string.Equals(dir, scanRoot, StringComparison.OrdinalIgnoreCase)
                                || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                                || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                                || name.Equals(".svn", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                        try
                        {
                            if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint))
                            {
                                RecordUnreadable(sub, new IOException("目录包含链接，未扫描链接目标"));
                                continue;
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            RecordUnreadable(sub, ex);
                            continue;
                        }
                        pending.Push(sub);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    if (string.Equals(dir, scanRoot, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"无法枚举扫描根目录：{scanRoot}", ex);
                    RecordUnreadable(dir, ex);
                    continue;
                }
            }
        }

        if (lastReported != scanned) progress?.Report(scanned);
        ct.ThrowIfCancellationRequested();
        SysMgr.Core.SystemAccess.FileSystemLinkGuard.EnsureNoLinks(scanRoot, requireExists: true);
        return new LargeFileScanReport(results
            .OrderByDescending(r => r.SizeBytes)
            .ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .ToList(), unreadable, samples);
    }

    private static IEnumerable<(string Root, bool Recursive)> EnumerateRoots()
    {
        yield return (@"C:\", true);
    }

    private static LargeFileCategory Classify(string extension)
        => CategoryMap.TryGetValue(extension, out var category) ? category : LargeFileCategory.Other;
}
