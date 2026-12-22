using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Modules.CSlim.Errors;
using SysMgr.Modules.Internal;

namespace SysMgr.Modules.CSlim;

/// <summary>
/// C 盘瘦身模块实现（ICSlimService，FR-CSLIM-01/02/05/08）。
/// 分析只读；大文件迁移经协调器路由到 Migration；残留清除/保存位置改写经 TRUST-02 → OpQueue。
/// </summary>
public sealed class CSlimService : ICSlimService
{


    /// <summary>保存位置类别 → Known Folder ID 映射（V1 仅支持语义明确的四项）。</summary>
    private static readonly Dictionary<SaveLocationCategory, Guid> KnownFolderMap = new()
    {
        [SaveLocationCategory.NewDocuments] = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
        [SaveLocationCategory.NewMusic] = new("4BD8D571-6D19-48D3-BE97-422220080E43"),
        [SaveLocationCategory.NewPhotos] = new("33E28130-4E1E-4676-835A-98395C3BC3BB"),
        [SaveLocationCategory.NewVideos] = new("18989B1D-99B5-455B-841C-AB7C74E4DDFC")
    };

    private readonly IRegistry _registry;
    private readonly IKnownFolder _knownFolders;
    private readonly IServiceQuery? _serviceQuery;

    private IModuleContext? _ctx;

    public string ModuleId => "cslim";
    public string DisplayName => "C 盘瘦身";
    public ModuleVersion Version => new(1, 0, "V1");

    public CSlimService(IRegistry registry, IKnownFolder knownFolders, IServiceQuery? serviceQuery = null)
    {
        _registry = registry;
        _knownFolders = knownFolders;
        _serviceQuery = serviceQuery;
    }

    /// <inheritdoc />
    public Task InitializeAsync(IModuleContext ctx, CancellationToken ct)
    {
        _ctx = ctx;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<ModuleHealthReport> HealthCheckAsync(CancellationToken ct)
        => Task.FromResult(new ModuleHealthReport(
            ModuleId,
            ModuleHealthStatus.Ok,
            null,
            new Dictionary<string, string>
            {
                ["registry"] = "ok",
                ["knownFolder"] = "ok"
            }));

    // ---------------- FR-CSLIM-01 分析 ----------------

    /// <inheritdoc />
    public Task<CDriveAnalysis> AnalyzeCDriveAsync(
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        return AnalyzeCDriveAsync(false, progress, ct);
    }

    public Task<CDriveAnalysis> AnalyzeCDriveAsync(bool fullScan, IProgress<ScanProgress>? progress, CancellationToken ct)
        => Task.Run(() => AnalyzeCDrive(fullScan, progress, ct), ct);

    private CDriveAnalysis AnalyzeCDrive(bool fullScan, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return AnalyzeDrive(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.GetTempPath(), fullScan, progress, ct);
    }

    internal CDriveAnalysis AnalyzeDrive(string systemRoot, string profile, string userTemp, bool fullScan,
        IProgress<ScanProgress>? progress, CancellationToken ct,
        Func<string, (long TotalBytes, long AvailableBytes)>? readCapacity = null, Func<string, string, long>? rootFileSize = null)
    {
        ct.ThrowIfCancellationRequested();
        readCapacity ??= SysMgr.Infra.Native.DiskSpaceNative.GetCapacity;
        rootFileSize ??= RootFileSize;
        var systemDriveRoot = Path.GetPathRoot(systemRoot)!;

        var sizes = new Dictionary<CDriveCategory, long>();

        var timer = System.Diagnostics.Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(20);
        var partial = false;
        long Measure(string path, params string[] exclusions)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(Path.GetPathRoot(path), systemDriveRoot, StringComparison.OrdinalIgnoreCase)) return 0;
            var remaining = budget - timer.Elapsed;
            if (!fullScan && remaining <= TimeSpan.Zero) { partial = true; return 0; }
            var size = FileUtilities.Measure(path, fullScan ? null : remaining, out var completed, ct, exclusions);
            partial |= !completed;
            return size;
        }
        var capacityLimit = readCapacity(systemDriveRoot);
        var apps = EstimateInstalledAppBytes(systemDriveRoot, capacityLimit.TotalBytes, ct, classificationRoots:
            new[] { systemRoot, profile, userTemp, Path.Combine(systemRoot, "Temp"), Path.Combine(profile, "AppData"),
                Path.Combine(profile, "AppData", "Local"), Path.Combine(profile, "AppData", "Roaming") });
        sizes[CDriveCategory.InstalledApps] = apps.Bytes;
        partial |= !apps.Complete;
        var appExclusions = apps.InstallDirectories;
        var windowsTemp = Path.Combine(systemRoot, "Temp");
        sizes[CDriveCategory.SystemReserved] = Measure(systemRoot, appExclusions.Append(windowsTemp).ToArray())
            + rootFileSize(systemDriveRoot, "pagefile.sys")
            + rootFileSize(systemDriveRoot, "hiberfil.sys")
            + rootFileSize(systemDriveRoot, "swapfile.sys");
        progress?.Report(new ScanProgress(ScanPhase.Sizing, 1, null, null, systemRoot));
        ct.ThrowIfCancellationRequested();
        var tempRoots = new[] { userTemp, windowsTemp }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        sizes[CDriveCategory.TempFiles] = tempRoots
            .Where(path => !tempRoots.Any(other => !string.Equals(path, other, StringComparison.OrdinalIgnoreCase) && FileUtilities.IsUnder(path, other)))
            .Sum(path => Measure(path, appExclusions.ToArray()));
        sizes[CDriveCategory.UserFiles] = Measure(profile, appExclusions.Concat(new[] { Path.Combine(profile, "AppData"), userTemp }).ToArray());

        var capacity = readCapacity(systemDriveRoot);
        var result = BuildAnalysis(systemDriveRoot, sizes, partial, _ => capacity);
        progress?.Report(new ScanProgress(ScanPhase.Done, 0, null, null, null));
        return result;
    }

    internal static CDriveAnalysis BuildAnalysis(string root, IReadOnlyDictionary<CDriveCategory, long> measuredSizes, bool partial,
        Func<string, (long TotalBytes, long AvailableBytes)> readCapacity)
    {
        var capacity = readCapacity(root);
        if (capacity.TotalBytes <= 0 || capacity.AvailableBytes < 0 || capacity.AvailableBytes > capacity.TotalBytes)
            throw new IOException("磁盘容量查询结果无效");
        var sizes = measuredSizes.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (sizes.Values.Any(size => size < 0)) throw new IOException("分类计量结果无效");
        var used = capacity.TotalBytes - capacity.AvailableBytes;
        var accounted = sizes.Where(pair => pair.Key != CDriveCategory.Other).Sum(pair => pair.Value);
        sizes[CDriveCategory.Other] = Math.Max(0, used - accounted);
        var categories = Enum.GetValues<CDriveCategory>()
            .Select(c => new CDriveCategorySize(
                c,
                sizes.GetValueOrDefault(c),
                DescribeCategory(c) + (partial ? "（部分计量：部分位置或大小未能完整确认）" : "（估算）")))
            .ToList();

        var result = new CDriveAnalysis(
            root,
            capacity.TotalBytes,
            capacity.AvailableBytes,
            categories,
            DateTimeOffset.Now);

        return result;
    }

    // ---------------- FR-CSLIM-02 大文件 ----------------

    /// <inheritdoc />
    public IAsyncEnumerable<LargeFileItem> FindLargeFilesAsync(
        long minSizeBytes, IProgress<ScanProgress>? progress, CancellationToken ct)
        => FindLargeFilesAsync(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!, minSizeBytes, progress, ct);

    public async IAsyncEnumerable<LargeFileItem> FindLargeFilesAsync(
        string scanRoot,
        long minSizeBytes,
        IProgress<ScanProgress>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minSizeBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(scanRoot);
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(scanRoot)) throw new ArgumentException("扫描目录必须为绝对路径", nameof(scanRoot));
        if (FileUtilities.ContainsDirectoryLink(scanRoot))
            throw new IOException("扫描目录包含联接或符号链接，请选择实际目录");
        if (!File.GetAttributes(scanRoot).HasFlag(FileAttributes.Directory))
            throw new ArgumentException("扫描位置不是目录", nameof(scanRoot));
        var systemRoot = FileUtilities.Normalize(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var systemDriveRoot = Path.GetPathRoot(systemRoot)!;

        var exclusions = BuildExclusions(systemDriveRoot);
        if (_ctx is not null) exclusions.AddRange(await SysMgr.Core.Config.PathExclusionSettings.LoadAsync(_ctx.Config, ct));
        var normalizedExclusions = exclusions.Select(path => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)).ToArray();

        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(scanRoot));
        var count = 0;
        var examined = 0;
        var unreadable = 0;
        var unreadableSamples = new List<string>();
        void RecordUnreadable(string path, Exception error)
        {
            unreadable++;
            if (unreadableSamples.Count < 10) unreadableSamples.Add($"{path}：{error.Message}");
        }
        bool CheckDirectory(string path)
        {
            try { FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true); return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { RecordUnreadable(path, error); return false; }
        }

        var progressTimer = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report(new ScanProgress(ScanPhase.Enumerating, 0, null, null, "正在查找大文件", ExaminedCount: 0));

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();

            if (normalizedExclusions.Any(e => FileUtilities.IsNormalizedPathUnder(dir, e)))
            {
                continue;
            }

            if (!CheckDirectory(dir)) continue;

            await foreach (var entries in AsyncEnumeration.ReadBatchesAsync(
                () => new DirectoryInfo(dir).EnumerateFileSystemInfos().GetEnumerator(), 128, ex =>
                {
                    if (string.Equals(dir, Path.GetFullPath(scanRoot), StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"无法读取扫描根目录：{scanRoot}", ex);
                    RecordUnreadable(dir, ex);
                }, ct))
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry is FileInfo) examined++;
                    if (progressTimer.ElapsedMilliseconds >= 200)
                    {
                        progress?.Report(new ScanProgress(ScanPhase.Enumerating, count, null, null, "正在查找大文件", ExaminedCount: examined));
                        progressTimer.Restart();
                        ct.ThrowIfCancellationRequested();
                    }
                    if (entry is DirectoryInfo child)
                    {
                        if (normalizedExclusions.Any(excluded => FileUtilities.IsNormalizedPathUnder(child.FullName, excluded))) continue;
                        try
                        {
                            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                                RecordUnreadable(child.FullName, new IOException("目录包含链接，未扫描链接目标"));
                            else pending.Push(child.FullName);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { RecordUnreadable(child.FullName, ex); }
                        continue;
                    }
                    if (entry is not FileInfo info) continue;
                    var file = info.FullName;
                    if (IsExcludedRootFile(file, normalizedExclusions))
                    {
                        continue;
                    }
                    long size;
                    DateTimeOffset lastWrite;
                    try
                    {
                        var attributes = info.Attributes;
                        if (attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            RecordUnreadable(file, new IOException("文件包含链接，未扫描链接目标"));
                            continue;
                        }
                        if (attributes.HasFlag(FileAttributes.System)) continue;
                        size = info.Length;
                        lastWrite = new DateTimeOffset(info.LastWriteTimeUtc);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        RecordUnreadable(file, ex);
                        continue;
                    }
                    if (size < minSizeBytes)
                    {
                        continue;
                    }
                    // This checks the file and all ancestors after the consumer resumes;
                    // a separate parent check would repeat the same ancestor walk.
                    if (!CheckDirectory(file)) continue;
                    count++;
                    yield return new LargeFileItem(
                        file, size, lastWrite, ClassifyByExtension(file));
                }

            if (!CheckDirectory(dir)) continue;

        }

        ct.ThrowIfCancellationRequested();
        progress?.Report(new ScanProgress(ScanPhase.Done, count, null, null, null,
            UnreadableCount: unreadable, UnreadableSamples: unreadableSamples, ExaminedCount: examined));
    }

    /// <inheritdoc />
    public async Task<OperationResult> EnqueueLargeFileMigrationAsync(
        IReadOnlyList<LargeFileItem> items,
        string destinationRoot,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");

        ct.ThrowIfCancellationRequested();
        if (items.Count == 0)
        {
            throw new CslimItemsEmptyException();
        }

        var normalizedDestination = await SysMgr.Modules.Migration.MigrationPathPolicy.ValidateSpaceRecoveryDestinationAsync(
            items.Select(item => item.Path), destinationRoot, ct);
        DriveInfo destination;
        try
        {
            destination = new DriveInfo(normalizedDestination);
            if (destination.DriveType != DriveType.Fixed)
            {
                throw new InvalidMigrationTargetException(destinationRoot);
            }
        }
        catch (InvalidMigrationTargetException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            // 路径非法 / 驱动器不存在或未就绪
            throw new InvalidMigrationTargetException(destinationRoot);
        }

        // The migration engine measures current file and alternate-stream sizes before submission.
        var request = new MigrationRequest(
            Guid.NewGuid(),
            MigrationKind.File,
            items.Select(i => i.Path).ToList(),
            normalizedDestination,
            CreateJunction: false,
            DeleteSourceAfterVerify: true);

        return await ctx.Coordinator.RequestMigrationAsync(request, progress, ct);
    }

    // ---------------- FR-CSLIM-05 Windows 残留 ----------------

    /// <inheritdoc />
    public IReadOnlyList<WindowsResidualItem> DetectWindowsResiduals()
    {
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemDriveRoot = Path.GetPathRoot(systemRoot)!;
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var items = new List<WindowsResidualItem>();

        AddIfExists(items,
            WindowsResidualKind.WindowsOld,
            Path.Combine(systemDriveRoot, "Windows.old"),
            "清理后将无法回退到上一个 Windows 版本");
        AddIfExists(items,
            WindowsResidualKind.UpdateDownload,
            Path.Combine(systemRoot, "SoftwareDistribution", "Download"),
            "已下载的更新安装缓存，可安全删除");
        AddIfExists(items,
            WindowsResidualKind.WinREAgent,
            Path.Combine(systemDriveRoot, "$WinREAgent"),
            "更新临时文件，可安全删除");
        AddIfExists(items,
            WindowsResidualKind.DeliveryOptimization,
            Path.Combine(programData, "Microsoft", "Windows", "DeliveryOptimization", "Cache"),
            "传递优化缓存，可安全删除");

        return items;
    }

    /// <inheritdoc />
    public async Task<OperationResult> EnqueueWindowsResidualCleanAsync(
        IReadOnlyList<WindowsResidualItem> items,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");

        if (items.Count == 0)
        {
            throw new CslimItemsEmptyException();
        }

        ct.ThrowIfCancellationRequested();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var drive = Path.GetPathRoot(windows)!;
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var allowed = new Dictionary<WindowsResidualKind, string>
        {
            [WindowsResidualKind.WindowsOld] = Path.Combine(drive, "Windows.old"),
            [WindowsResidualKind.UpdateDownload] = Path.Combine(windows, "SoftwareDistribution", "Download"),
            [WindowsResidualKind.WinREAgent] = Path.Combine(drive, "$WinREAgent"),
            [WindowsResidualKind.DeliveryOptimization] = Path.Combine(programData, "Microsoft", "Windows", "DeliveryOptimization", "Cache")
        };
        foreach (var item in items)
        {
            if (!allowed.TryGetValue(item.Kind, out var expected)
                || !string.Equals(Path.GetFullPath(item.Target).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(expected).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("残留清理目标不属于受支持的系统缓存目录");
            for (var directory = new DirectoryInfo(expected); directory is not null; directory = directory.Parent)
                if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("残留清理路径包含目录联接或符号链接，请重新扫描");
        }

        await EnsureResidualServicesStoppedAsync(items, ct);

        var actions = items.Select(i => new OperationAction(
            ActionKind.DeleteFile,
            i.Target,
            null, i.SizeBytes, null, null, null, null, null, null, null,
                RequiredStoppedServices: i.Kind switch
                {
                    WindowsResidualKind.UpdateDownload => new[] { "wuauserv", "BITS" },
                    WindowsResidualKind.DeliveryOptimization => new[] { "DoSvc" },
                    WindowsResidualKind.WinREAgent => new[] { "wuauserv", "BITS", "TrustedInstaller" },
                    WindowsResidualKind.WindowsOld => new[] { "TrustedInstaller" },
                    _ => Array.Empty<string>()
                }))
            .ToList();

        var plan = new OperationPlan(
            Guid.NewGuid(),
            "cslim",
            "FR-CSLIM-05",
            $"清理 {items.Count} 项 Windows 更新残留",
            SafetyLevel.Medium,
            actions,
            PreviewRequired: true,
            UserConfirmed: false);

        var preview = await ctx.Trust.PreviewAsync(plan, ct);
        if (!preview.Confirmed)
        {
            return new OperationResult(plan.PlanId, false, TimeSpan.Zero, "用户取消预演", null);
        }

        await EnsureResidualServicesStoppedAsync(items, ct);
        var confirmedPlan = plan with { UserConfirmed = true };
        return await ctx.OpQueue.EnqueueAsync(confirmedPlan, progress, ct);
    }

    private async Task EnsureResidualServicesStoppedAsync(IReadOnlyList<WindowsResidualItem> items, CancellationToken ct)
    {
        if (_serviceQuery is null) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.Kind is WindowsResidualKind.UpdateDownload or WindowsResidualKind.WinREAgent)
            { names.Add("wuauserv"); names.Add("BITS"); }
            if (item.Kind == WindowsResidualKind.DeliveryOptimization) names.Add("DoSvc");
            if (item.Kind is WindowsResidualKind.WindowsOld or WindowsResidualKind.WinREAgent) names.Add("TrustedInstaller");
        }
        var services = await Task.Run(() => _serviceQuery.EnumerateServices(), ct);
        var active = services.Where(service => names.Contains(service.Name) && service.State != ServiceState.Stopped)
            .Select(service => service.DisplayName).ToArray();
        if (active.Length > 0)
            throw new InvalidOperationException($"相关系统服务未停止，暂不清除其缓存：{string.Join("、", active)}。请等待更新完成后重试。");
    }
    // ---------------- FR-CSLIM-08 保存位置 ----------------

    /// <inheritdoc />
    public Task<IReadOnlyList<SaveLocationSuggestion>> GetSaveLocationSuggestionsAsync(CancellationToken ct)
        => Task.Run<IReadOnlyList<SaveLocationSuggestion>>(() =>
    {
        ct.ThrowIfCancellationRequested();
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemDriveRoot = Path.GetPathRoot(systemRoot)!;

        DriveInfo? targetDrive = null;
        var mostAvailable = -1L;
        foreach (var drive in DriveInfo.GetDrives())
        {
            ct.ThrowIfCancellationRequested();
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady
                || drive.RootDirectory.Name.Equals(systemDriveRoot, StringComparison.OrdinalIgnoreCase)) continue;
            var available = drive.AvailableFreeSpace;
            ct.ThrowIfCancellationRequested();
            if (available > mostAvailable) { targetDrive = drive; mostAvailable = available; }
        }

        var result = new List<SaveLocationSuggestion>();
        foreach (var category in Enum.GetValues<SaveLocationCategory>())
        {
            ct.ThrowIfCancellationRequested();
            if (!KnownFolderMap.TryGetValue(category, out var folderId))
            {
                result.Add(new SaveLocationSuggestion(
                    category, systemDriveRoot, targetDrive?.RootDirectory.Name ?? "?",
                    CanApply: false,
                    "该项 V1 暂不支持改写"));
                continue;
            }

            var currentPath = _knownFolders.GetPath(folderId);
            ct.ThrowIfCancellationRequested();
            var currentDrive = currentPath is not null
                ? FileUtilities.GetDriveRoot(currentPath)
                : null;
            var canApply = targetDrive is not null
                           && currentDrive?.Equals(systemDriveRoot, StringComparison.OrdinalIgnoreCase) == true;

            result.Add(new SaveLocationSuggestion(
                category,
                currentDrive ?? "?",
                targetDrive?.RootDirectory.Name ?? "?",
                canApply,
                canApply
                    ? $"建议将保存路径改为 {targetDrive!.RootDirectory.Name}，已有文件不搬迁"
                    : "当前无需迁移"));
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }, ct);

    /// <inheritdoc />
    public async Task<OperationResult> ApplySaveLocationSuggestionsAsync(
        IReadOnlyList<SaveLocationCategory> categories,
        string targetDrive,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");

        if (categories.Count == 0)
        {
            throw new CslimItemsEmptyException();
        }

        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(targetDrive) || !Path.IsPathFullyQualified(targetDrive))
            throw new ArgumentException("保存位置目标必须为绝对路径", nameof(targetDrive));
        var normalizedTarget = FileUtilities.Normalize(targetDrive);
        var selectedCategories = categories.Distinct().ToArray();
        var actions = await Task.Run(() => BuildSaveLocationActions(selectedCategories, normalizedTarget, ct), ct);

        if (actions.Count == 0)
        {
            throw new CslimItemsEmptyException();
        }

        var plan = new OperationPlan(
            Guid.NewGuid(),
            "cslim",
            "FR-CSLIM-08",
            $"改写 {actions.Count} 项默认保存位置到 {normalizedTarget}",
            SafetyLevel.Medium,
            actions,
            PreviewRequired: true,
            UserConfirmed: false);

        var preview = await ctx.Trust.PreviewAsync(plan, ct);
        if (!preview.Confirmed)
        {
            return new OperationResult(plan.PlanId, false, TimeSpan.Zero, "用户取消预演", null);
        }

        var confirmedPlan = plan with { UserConfirmed = true };
        return await ctx.OpQueue.EnqueueAsync(confirmedPlan, progress, ct);
    }

    private List<OperationAction> BuildSaveLocationActions(IReadOnlyList<SaveLocationCategory> categories,
        string normalizedTarget, CancellationToken ct)
    {
        var actions = new List<OperationAction>();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var category in categories)
        {
            ct.ThrowIfCancellationRequested();
            if (!KnownFolderMap.TryGetValue(category, out var folderId))
            {
                continue;
            }
            var currentPath = _knownFolders.GetPath(folderId);
            ct.ThrowIfCancellationRequested();
            if (currentPath is null || !Path.IsPathFullyQualified(currentPath))
                throw new IOException($"无法确认 {category} 的当前保存路径，请重新获取建议");
            var normalizedCurrent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath));
            var leaf = Path.GetFileName(normalizedCurrent);
            if (string.IsNullOrWhiteSpace(leaf) || string.Equals(Path.GetPathRoot(normalizedCurrent), normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{category} 的当前保存路径不能确定独立目录名，请手动确认");
            var newPath = Path.Combine(normalizedTarget, leaf);
            if (!destinations.Add(newPath))
                throw new IOException("多个保存类别将指向同一个目标目录，请分别选择不同目录后再执行");

            actions.Add(new OperationAction(
                ActionKind.RedirectKnownFolder,
                null, null, null, null,
                folderId.ToString(), null,
                currentPath,
                newPath,
                null, null));
        }

        ct.ThrowIfCancellationRequested();
        return actions;
    }

    // ---------------- 私有工具 ----------------

    internal sealed record InstalledAppEstimate(long Bytes, bool Complete, IReadOnlyList<string> InstallDirectories);

    internal InstalledAppEstimate EstimateInstalledAppBytes(string driveRoot, long maximumBytes, CancellationToken ct,
        Func<string, string?>? volumeRoot = null, Func<string, bool>? directoryExists = null,
        IReadOnlyCollection<string>? classificationRoots = null)
    {
        ct.ThrowIfCancellationRequested();
        if (maximumBytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        volumeRoot ??= SysMgr.Infra.Native.FileIdentityNative.TryGetVolumeRoot;
        directoryExists ??= Directory.Exists;
        var systemVolume = volumeRoot(driveRoot);
        var scopes = (classificationRoots ?? new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) })
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath).ToArray();
        var complete = true;
        var estimates = new Dictionary<string, (string Directory, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[]
                 {
                     RegistryRoots.UninstallHklm,
                     RegistryRoots.UninstallHklmWow,
                     RegistryRoots.UninstallHkcu
                 })
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyCollection<string> subKeys;
            try { subKeys = _registry.EnumerateSubKeyNames(hive); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { complete = false; continue; }
            foreach (var subName in subKeys)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var key = Path.Combine(hive, subName);
                    if (string.IsNullOrWhiteSpace(_registry.GetValue(key, "DisplayName"))
                        || _registry.GetValue(key, "SystemComponent") == "1"
                        || !string.IsNullOrWhiteSpace(_registry.GetValue(key, "ParentKeyName"))) continue;
                    var location = _registry.GetValue(key, "InstallLocation")?.Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location))
                    { complete = false; continue; }
                    location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
                    if (Migration.MigrationPathPolicy.IsSharedRoot(location)
                        || scopes.Any(scope => FileUtilities.IsNormalizedPathUnder(scope, location)))
                    { complete = false; continue; }
                    var installedVolume = volumeRoot(location);
                    if (systemVolume is not null && installedVolume is not null)
                    {
                        if (!string.Equals(systemVolume, installedVolume, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    else
                    {
                        complete = false;
                        continue;
                    }
                    if (!directoryExists(location)) { complete = false; continue; }
                    var sizeKb = _registry.GetValue(key, "EstimatedSize");
                    if (!long.TryParse(sizeKb, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var kb)
                        || kb < 0 || kb > maximumBytes / 1024)
                    { complete = false; continue; }
                    var bytes = kb * 1024;
                    var product = location + "\0" + subName;
                    estimates[product] = (location, Math.Max(estimates.GetValueOrDefault(product).Bytes, bytes));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                    or NotSupportedException or System.Security.SecurityException)
                { complete = false; }
            }
        }
        long total = 0;
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var estimate in estimates.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (estimate.Bytes > maximumBytes - total) { complete = false; continue; }
            total += estimate.Bytes;
            directories.Add(estimate.Directory);
        }
        return new InstalledAppEstimate(total, complete, directories.ToArray());
    }

    private static List<string> BuildExclusions(string systemDriveRoot)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return new List<string>
        {
            FileUtilities.Normalize(windows),
            FileUtilities.Normalize(Path.Combine(systemDriveRoot, "$Recycle.Bin")),
            FileUtilities.Normalize(Path.Combine(systemDriveRoot, "System Volume Information")),
            FileUtilities.Normalize(Path.Combine(systemDriveRoot, "Recovery"))
        };
    }

    private static bool IsExcludedRootFile(string file, IEnumerable<string> exclusions)
    {
        var leaf = Path.GetFileName(file);
        if (leaf is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys")
        {
            return true;
        }
        return exclusions.Any(e => FileUtilities.IsNormalizedPathUnder(file, e));
    }

    private static LargeFileKind ClassifyByExtension(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" => LargeFileKind.Video,
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".raw" or ".psd" => LargeFileKind.Image,
            ".doc" or ".docx" or ".pdf" or ".txt" or ".xls" or ".xlsx" or ".ppt" or ".pptx" => LargeFileKind.Document,
            ".exe" or ".msi" or ".zip" or ".7z" or ".rar" or ".iso" => LargeFileKind.Installer,
            ".db" or ".mdb" or ".sqlite" or ".vmdk" or ".vhd" or ".vhdx" => LargeFileKind.Database,
            _ => LargeFileKind.Other
        };
    }

    private static DateTimeOffset SafeLastWrite(string path)
    {
        try
        {
            return new DateTimeOffset(new FileInfo(path).LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static void AddIfExists(
        List<WindowsResidualItem> items,
        WindowsResidualKind kind,
        string path,
        string warning)
    {
        if (Directory.Exists(path))
        {
            items.Add(new WindowsResidualItem(
                kind,
                path,
                FileUtilities.Measure(path, TimeSpan.FromSeconds(5), out _),
                warning));
        }
    }

    private static long RootFileSize(string driveRoot, string fileName)
    {
        var path = Path.Combine(driveRoot, fileName);
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string DescribeCategory(CDriveCategory category) => category switch
    {
        CDriveCategory.SystemReserved => "Windows 系统、系统保留文件",
        CDriveCategory.InstalledApps => "已安装应用",
        CDriveCategory.UserFiles => "用户文档与个人文件",
        CDriveCategory.TempFiles => "临时文件与缓存",
        CDriveCategory.Other => "其他文件",
        _ => category.ToString()
    };
}
