using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Infra;
using SysMgr.Modules.Cleanup.Errors;
using SysMgr.Modules.Internal;

namespace SysMgr.Modules.Cleanup;

/// <summary>
/// 垃圾清理模块实现（ICleanupService，FR-CLEAN-01/02/06）。
/// 系统垃圾与浏览器隐私数据扫描只读；清理经 TRUST-02 预演 → OpQueue；回收站走虚拟目标。
/// </summary>
public sealed class CleanupService : ICleanupService
{
    private static readonly string[] PackageInstallerImages = ["msiexec.exe", "vs_installer.exe", "setup.exe"];
    private static readonly string[] WpsProcessImages = ["wps.exe", "et.exe", "wpp.exe"];
    private static readonly string[] NuGetProcessImages = ["dotnet.exe", "nuget.exe", "MSBuild.exe", "devenv.exe"];
    private static readonly string[] OfficeProcessImages = ["WINWORD.EXE", "EXCEL.EXE", "POWERPNT.EXE", "MSACCESS.EXE", "ONENOTE.EXE", "OUTLOOK.EXE", "MSOSYNC.EXE", "OneDrive.exe"];
    private readonly IRecycleBin _recycleBin;
    private readonly IProcessQuery _processes;
    private readonly IFileIdentity _fileIdentity = new FileIdentityQuery();
    private readonly IReadOnlyDictionary<JunkBrowser, string> _browserRoots;
    private readonly Func<JunkKind, CancellationToken, DeveloperCacheLocations?, IReadOnlyList<ScanTarget>> _systemTargets;

    private IModuleContext? _ctx;

    public string ModuleId => "cleanup";
    public string DisplayName => "垃圾清理";
    public ModuleVersion Version => new(1, 0, "V1");

    public CleanupService(IRecycleBin recycleBin, IProcessQuery processes, IReadOnlyDictionary<JunkBrowser, string>? browserRoots = null)
    {
        _recycleBin = recycleBin;
        _processes = processes;
        _systemTargets = ResolveSystemTargets;
        _browserRoots = browserRoots?.ToDictionary(pair => pair.Key, pair => BrowserLocationSettings.NormalizePath(pair.Value))
            ?? new Dictionary<JunkBrowser, string>();
    }

    internal CleanupService(IRecycleBin recycleBin, IProcessQuery processes,
        IReadOnlyDictionary<JunkBrowser, string>? browserRoots,
        Func<JunkKind, CancellationToken, IReadOnlyList<ScanTarget>> systemTargets)
        : this(recycleBin, processes, browserRoots)
        => _systemTargets = (kind, token, _) => systemTargets(kind, token);

    internal CleanupService(IRecycleBin recycleBin, IProcessQuery processes,
        IReadOnlyDictionary<JunkBrowser, string>? browserRoots,
        Func<JunkKind, CancellationToken, DeveloperCacheLocations?, IReadOnlyList<ScanTarget>> systemTargets)
        : this(recycleBin, processes, browserRoots)
        => _systemTargets = systemTargets;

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
                ["recycleBin"] = "ok",
                ["process"] = "ok"
            }));

    /// <inheritdoc />
    public async IAsyncEnumerable<JunkItem> ScanJunkAsync(
        JunkScope scope,
        IProgress<ScanProgress>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");
        var exclusions = await ReadExclusionsAsync(ctx, ct);
        var browserRoots = _browserRoots.ToDictionary(pair => pair.Key, pair => pair.Value);
        Dictionary<JunkBrowser, string>? savedRoots = null;
        var browserLocationsInvalid = false;
        var emitted = 0;
        Action<string, int, long>? measurementProgress = progress is null ? null : (path, files, bytes) =>
            progress.Report(new ScanProgress(ScanPhase.Sizing, emitted, null, bytes, path, ExaminedCount: files));
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = 0;
        var unreadableSamples = new List<string>();
        void RecordUnreadable(string path, Exception error)
        {
            unreadable++;
            if (unreadableSamples.Count < 10) unreadableSamples.Add($"{path}：{error.Message}");
        }
        DeveloperCacheLocations? developerLocations = null;
        if (scope.BrowserTargets is null || scope.BrowserTargets.Count > 0)
        {
            try { savedRoots = await ctx.Config.GetAsync<Dictionary<JunkBrowser, string>>("browserLocations", ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
            { browserLocationsInvalid = true; RecordUnreadable("浏览器位置设置", ex); }
        }
        var developerLocationsInvalid = false;
        if (scope.SystemKinds is null || scope.SystemKinds.Contains(JunkKind.AppCache)
            || scope.SystemKinds.Contains(JunkKind.AppLogs) || scope.SystemKinds.Contains(JunkKind.NuGetCache))
        {
            try { developerLocations = (await ctx.Config.GetAsync<DeveloperCacheLocations>("developerCacheLocations", ct))?.Normalize(); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException
                or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.SecurityException)
            { developerLocationsInvalid = true; RecordUnreadable("开发工具缓存位置设置", ex); }
        }

        // 1. 系统垃圾
        var systemKinds = scope.SystemKinds
            ?? Enum.GetValues<JunkKind>().Where(k => k < JunkKind.BrowserCache).ToList();
        foreach (var kind in systemKinds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<ScanTarget> targets;
            try { targets = await Task.Run(() => _systemTargets(kind, ct, developerLocations), ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { RecordUnreadable(kind.ToString(), ex); continue; }
            var pendingTargets = new Queue<ScanTarget>(targets);
            while (pendingTargets.TryDequeue(out var target))
            {
                ct.ThrowIfCancellationRequested();
                if (developerLocationsInvalid && target.UsesDeveloperCacheLocations) continue;
                if (target.TopLevelLogsOnly)
                {
                    if (exclusions.Any(excluded => FileUtilities.IsUnder(target.Path, excluded))) continue;
                    try
                    {
                        var files = await Task.Run(() => EnumerateTopLevelLogFiles(target.Path, ct), ct);
                        foreach (var file in files) pendingTargets.Enqueue(target with { Path = file, TopLevelLogsOnly = false, RequireFileTarget = true });
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { RecordUnreadable(target.Path, error); }
                    continue;
                }
                if (!seenPaths.Add(NormalizeTarget(target.Path))) continue;
                long size;
                var measurementComplete = true;
                string? expectedFileIdentity = null;
                if (kind == JunkKind.RecycleBin)
                {
                    try { size = await QueryRecycleBinSizeAsync(ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { RecordUnreadable(target.Path, ex); continue; }
                }
                else
                {
                    // 大目录（Package Cache/NuGet 等）遍历耗时长，放到后台线程避免界面卡顿
                    try { size = await Task.Run(() =>
                    {
                        if (target.RequireFileTarget)
                        {
                            expectedFileIdentity = CaptureFileIdentity(target.Path);
                            if (expectedFileIdentity is null) return 0;
                        }
                        var measured = FileUtilities.Measure(target.Path, null, out measurementComplete, ct, exclusions,
                            includeStreams: scope.IncludeAlternateStreams, progress: measurementProgress);
                        if (expectedFileIdentity is not null && CaptureFileIdentity(target.Path) != expectedFileIdentity)
                            throw new IOException($"计量期间文件已被替换：{target.Path}");
                        return measured;
                    }, ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { RecordUnreadable(target.Path, ex); continue; }
                    if (!measurementComplete)
                        RecordUnreadable(target.Path, new IOException("计量不完整，部分文件无法读取或包含未检查的链接"));
                }
                ct.ThrowIfCancellationRequested();
                if (size == 0 && measurementComplete && kind != JunkKind.RecycleBin)
                {
                    continue;
                }

                var verdict = kind == JunkKind.RecycleBin
                    ? new SafetyVerdict(SafetyLevel.High, "用户主动清空回收站，语义明确", [target.Path])
                    : ctx.Safety.Classify(new FileItem(target.Path, size));

                var defaultSelected = target.CanClean && measurementComplete && target.AllowDefaultSelection && kind != JunkKind.MemoryDump && (kind == JunkKind.RecycleBin
                    || verdict.Level == SafetyLevel.High);

                emitted++;
                yield return new JunkItem(
                    Guid.NewGuid(),
                    kind,
                    Browser: null,
                    target.Path,
                    verdict,
                    size,
                    defaultSelected,
                    target.Description + (measurementComplete ? "" : "（计量不完整，部分文件无法读取或包含链接）"),
                    measurementComplete,
                    ScanExcludedPaths: exclusions,
                    CanClean: target.CanClean,
                    RequiredStoppedProcessImages: target.RequiredStoppedProcessImages?.ToArray(),
                    IncludesAlternateStreams: scope.IncludeAlternateStreams, RequireFileTarget: target.RequireFileTarget,
                    ExpectedFileIdentity: expectedFileIdentity);
            }
            progress?.Report(new ScanProgress(
                ScanPhase.Enumerating, emitted, null, null, kind.ToString()));
        }

        // 2. 浏览器隐私数据
        var browserTargets = scope.BrowserTargets
            ?? Enum.GetValues<JunkBrowser>()
                .Select(b => new JunkBrowserTarget(
                    b,
                    new[] { JunkKind.BrowserCache }))
                .ToList();

        foreach (var bt in browserTargets)
        {
            ct.ThrowIfCancellationRequested();
            if (browserLocationsInvalid) continue;
            if (savedRoots is not null && savedRoots.TryGetValue(bt.Browser, out var savedRoot))
            {
                try
                {
                    browserRoots[bt.Browser] = BrowserLocationSettings.NormalizePath(savedRoot);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
                { RecordUnreadable($"{bt.Browser} 位置设置", ex); continue; }
            }
            var browserItems = await Task.Run(() =>
            {
                var found = new List<JunkItem>();
                try
                {
                    foreach (var item in ScanBrowser(bt, ctx, ct, browserRoots, exclusions, RecordUnreadable, scope.IncludeAlternateStreams, measurementProgress))
                        found.Add(item with { IncludesAlternateStreams = scope.IncludeAlternateStreams });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { RecordUnreadable(bt.Browser.ToString(), ex); }
                return found;
            }, ct);
            foreach (var item in browserItems)
            {
                ct.ThrowIfCancellationRequested();
                if (!seenPaths.Add(NormalizeTarget(item.Target))) continue;
                emitted++;
                yield return item;
            }
        }

        progress?.Report(new ScanProgress(ScanPhase.Done, emitted, null, null, null,
            UnreadableCount: unreadable, UnreadableSamples: unreadableSamples.ToArray()));
    }

    /// <inheritdoc />
    public async Task<OperationResult> EnqueueCleanAsync(
        IReadOnlyList<JunkItem> items,
        CleanOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");

        ArgumentNullException.ThrowIfNull(items);
        ct.ThrowIfCancellationRequested();
        // 在任何异步预检前固定目标、保留范围和运行条件。
        items = items.Select(item => item with
        {
            ScanExcludedPaths = item.ScanExcludedPaths?.ToArray(),
            RequiredStoppedProcessImages = item.RequiredStoppedProcessImages?.ToArray()
        }).ToArray();
        if (items.Count == 0)
        {
            throw new JunkItemsEmptyException();
        }
        await Task.Run(() =>
        {
            foreach (var item in items.Where(item => item.RequireFileTarget))
            {
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(item.Target)) throw new InvalidOperationException($"原文件位置已变成目录，未提交清理，请重新扫描：{item.Target}");
                if (item.ExpectedFileIdentity is { } expected && CaptureFileIdentity(item.Target) is { } current && current != expected)
                    throw new InvalidOperationException($"原文件已被替换，未提交清理，请重新扫描：{item.Target}");
            }
        }, ct);
        if (items.Any(item => item.Kind != JunkKind.RecycleBin && IsWpsDocumentBackupPath(item.Target)))
            throw new InvalidOperationException("WPS 文档备份可能用于恢复未保存文件，本工具保留这些内容；请在 WPS 备份中心检查和管理");
        if (items.Any(item => item.Browser == JunkBrowser.Firefox && item.Kind == JunkKind.BrowserHistory))
            throw new InvalidOperationException("Firefox 历史数据库同时包含书签，不能整库删除；请先在 Firefox 内清理历史记录");
        if (items.Any(item => !item.CanClean)) throw new InvalidOperationException("所选内容含仅供检查的保留项，请重新选择可清理项目");
        if (items.Any(item => item.Browser == JunkBrowser.Firefox && item.Kind == JunkKind.BrowserPasswords
            && !new[] { "logins.json", "logins-backup.json" }.Contains(Path.GetFileName(item.Target), StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Firefox 密码清理仅支持登录记录及其本地备份，不删除密钥库；请重新扫描");

        var exclusions = await ReadExclusionsAsync(ctx, ct);
        var actions = new List<OperationAction>();

        // 1. 浏览器运行检测（仅涉及浏览器项）
        var browsers = items
            .Where(i => i.Browser is not null)
            .Select(i => i.Browser!.Value)
            .Distinct()
            .ToList();
        var requiredApplications = items.Where(item => item.Browser is null)
            .SelectMany(RequiredStoppedApplications)
            .Select(NormalizeProcessImageName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var processes = browsers.Count > 0 || requiredApplications.Count > 0
            ? await Task.Run(() => _processes.Enumerate(), ct) : Array.Empty<ProcessInfo>();
        ct.ThrowIfCancellationRequested();
        var runningApplications = processes.Where(process => requiredApplications.Contains(NormalizeProcessImageName(process.ProcessName)))
            .Select(process => process.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (runningApplications.Length > 0) throw new ApplicationRunningException(runningApplications);
        if (browsers.Count > 0)
        {
            var running = FindRunningBrowsers(browsers, processes);
            if (running.Count > 0 && !options.KillRunningBrowsers)
            {
                throw new BrowserRunningException(running);
            }
            if (options.KillRunningBrowsers)
            {
                foreach (var browser in browsers)
                {
                    actions.Add(new OperationAction(
                        ActionKind.KillProcess,
                        ImageNameOf(browser),
                        null, null, null, null, null, null, null, null, null));
                }
            }
        }

        // 同一目标只清理一次，合并所有来源的保留范围和运行条件。
        var targets = items.GroupBy(CleanupBatchScope.TargetKey, StringComparer.OrdinalIgnoreCase).ToArray();
        var retainedPaths = exclusions.Concat(items.SelectMany(item => item.ScanExcludedPaths ?? Array.Empty<string>()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var group in targets)
        {
            ct.ThrowIfCancellationRequested();
            var descendants = group.Key == WindowsOperationExecutor.RecycleBinTarget ? [] : targets
                .Where(other => other != group && other.Key != WindowsOperationExecutor.RecycleBinTarget
                    && FileUtilities.IsNormalizedPathUnder(other.Key, group.Key)).Select(other => other.Key).ToArray();
            var actionExclusions = retainedPaths.Concat(descendants).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            long? estimatedBytes = group.All(item => item.MeasurementComplete) ? group.Max(item => item.EstimatedSizeBytes) : null;
            var overlaps = descendants.Length > 0 || (group.Key != WindowsOperationExecutor.RecycleBinTarget && targets.Any(other => other != group
                && other.Key != WindowsOperationExecutor.RecycleBinTarget && FileUtilities.IsNormalizedPathUnder(group.Key, other.Key)));
            if (overlaps || group.Any(item => CleanupBatchScope.HasAdditionalRetainedPaths(item, actionExclusions)))
                estimatedBytes = await Task.Run<long?>(() =>
                {
                    try
                    {
                        var measured = FileUtilities.Measure(group.Key, null, out var completed, ct, actionExclusions,
                            includeStreams: group.All(item => item.IncludesAlternateStreams));
                        return completed ? measured : null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { return null; }
                }, ct);
            ct.ThrowIfCancellationRequested();
            var identities = group.Select(item => item.ExpectedFileIdentity).Where(identity => identity is not null).Distinct(StringComparer.Ordinal).ToArray();
            if (identities.Length > 1) throw new InvalidOperationException($"所选结果记录了不同文件身份，请重新扫描：{group.Key}");
            actions.Add(new OperationAction(
                ActionKind.Purge,
                group.Key,
                null, estimatedBytes, null, null, null, null, null, null, null,
                ExcludedPaths: actionExclusions,
                RequiredStoppedServices: group.SelectMany(item => item.Kind switch
                {
                    JunkKind.WindowsUpdateCache => new[] { "wuauserv", "BITS" },
                    JunkKind.DeliveryOptimization => new[] { "DoSvc" },
                    _ => Array.Empty<string>()
                }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                RequiredStoppedProcessImages: group.SelectMany(item => RequiredStoppedApplications(item)
                    .Concat(item.Browser is { } browser ? new[] { ImageNameOf(browser) } : Array.Empty<string>()))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), RequireFileTarget: group.Any(item => item.RequireFileTarget),
                ExpectedFileIdentity: identities.SingleOrDefault()));
        }

        // 详设 04 §FR-CLEAN-01：含任一 Low 项则整体 Low（High=0 < Low=2，数值上取大）
        var safety = items
            .Select(i => i.Verdict.Level)
            .Aggregate((a, b) => a > b ? a : b);

        var purgeActions = actions.Where(action => action.Kind == ActionKind.Purge).ToArray();
        var unknownSizes = purgeActions.Count(action => action.SizeBytes is null);
        var fileItems = items.Where(item => item.Kind != JunkKind.RecycleBin).ToArray();
        var sizeBasis = fileItems.Length == 0 ? "回收站报告大小"
            : fileItems.All(item => item.IncludesAlternateStreams) ? "文件逻辑大小（含备用流）"
            : fileItems.All(item => !item.IncludesAlternateStreams) ? "文件主数据大小（不含备用流）"
            : "混合计量口径";
        var plan = new OperationPlan(
            Guid.NewGuid(),
            "cleanup",
            "FR-CLEAN-01",
            $"清理 {targets.Length} 个目标，清理前已知估算 {purgeActions.Sum(action => action.SizeBytes ?? 0)} 字节"
                + (unknownSizes > 0 ? $"；{unknownSizes} 个目标大小未能完整确认" : string.Empty)
                + $"；{sizeBasis}，不等同实际释放的磁盘空间",
            safety,
            actions,
            PreviewRequired: true,
            UserConfirmed: false);

        // 3. 预演二次确认（Cookie/密码项面板额外提示隐私影响）
        var preview = await ctx.Trust.PreviewAsync(plan, ct);
        if (!preview.Confirmed)
        {
            return new OperationResult(plan.PlanId, false, TimeSpan.Zero, "用户取消预演", null);
        }

        ct.ThrowIfCancellationRequested();
        var latestExclusions = await ReadExclusionsAsync(ctx, ct);
        if (targets.Any(group => CleanupBatchScope.HasAdditionalRetainedPaths(
                group.First() with { ScanExcludedPaths = retainedPaths }, latestExclusions)))
            throw new InvalidOperationException("预演期间排除范围已变化，未提交清理；请重新扫描并预演");
        ct.ThrowIfCancellationRequested();
        var confirmedPlan = plan with { UserConfirmed = true };
        return await ctx.OpQueue.EnqueueAsync(confirmedPlan, progress, ct);
    }

    /// <inheritdoc />
    public async Task<long> GetRemainingSizeAsync(JunkItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();
        if (item.Kind == JunkKind.RecycleBin)
        {
            return await QueryRecycleBinSizeAsync(ct);
        }

        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");
        var exclusions = item.ScanExcludedPaths ?? await ReadExclusionsAsync(ctx, ct);
        return await Task.Run(() =>
        {
            if (item.RequireFileTarget || item.ExpectedFileIdentity is not null)
            {
                var current = CaptureFileIdentity(item.Target);
                if (item.ExpectedFileIdentity is { } expected && current is not null && current != expected)
                    throw new IOException($"原文件已被替换，无法按旧扫描结果复核：{item.Target}");
            }
            var remaining = FileUtilities.Measure(item.Target, null, out var completed, ct, exclusions, includeStreams: item.IncludesAlternateStreams);
            if (!completed) throw new IOException($"无法完整确认剩余空间，请检查权限后重新扫描：{item.Target}");
            return remaining;
        }, ct);
    }

    public Task<long> GetRemainingSizeAsync(JunkItem item, IReadOnlyList<JunkItem> batch, CancellationToken ct)
        => GetRemainingSizeAsync(CleanupBatchScope.ForVerification(item, batch), ct);

    private string? CaptureFileIdentity(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (attributes.HasFlag(FileAttributes.Directory)) throw new IOException($"文件目标位置被目录占用：{path}");
        FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true);
        return _fileIdentity.GetIdentity(path);
    }

    private Task<long> QueryRecycleBinSizeAsync(CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        long size;
        try { size = _recycleBin.GetTotalSizeBytes(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or System.ComponentModel.Win32Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("无法读取回收站大小，请稍后重新扫描", ex);
        }
        // Shell 查询不能强制中断；取消后不把迟到的数字当作已复核结果。
        ct.ThrowIfCancellationRequested();
        if (size < 0) throw new IOException("回收站返回了无效的大小，请重新扫描");
        return size;
    }, ct);

    private sealed record ScanPreferences(string ExcludePaths = "");
    private static async Task<IReadOnlyList<string>> ReadExclusionsAsync(IModuleContext ctx, CancellationToken ct)
    {
        var preferences = await ctx.Config.GetAsync<ScanPreferences>("app", ct);
        return SysMgr.Core.Config.PathExclusionSettings.Parse(preferences?.ExcludePaths);
    }

    private static string NormalizeTarget(string path)
        => Path.TrimEndingDirectorySeparator(FileUtilities.Normalize(path));
    // ---------------- 浏览器扫描 ----------------

    private IEnumerable<JunkItem> ScanBrowser(
        JunkBrowserTarget browserTarget,
        IModuleContext ctx, CancellationToken ct, IReadOnlyDictionary<JunkBrowser, string> browserRoots, IReadOnlyList<string> exclusions,
        Action<string, Exception> onReadFailure, bool includeAlternateStreams, Action<string, int, long>? measurementProgress)
    {
        var definition = BrowserDefinitions[browserTarget.Browser];
        if (browserRoots.TryGetValue(browserTarget.Browser, out var customRoot))
            definition = definition with
            {
                UserDataRoot = customRoot,
                UseDefaultFirefoxCache = string.Equals(Path.GetFullPath(customRoot).TrimEnd('\\', '/'),
                    Path.GetFullPath(definition.UserDataRoot).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            };

        bool IsExcluded(string path) => exclusions.Any(excluded => FileUtilities.IsUnder(path, excluded));
        if (IsExcluded(definition.UserDataRoot)) yield break;
        if (FileUtilities.ContainsDirectoryLink(definition.UserDataRoot))
        {
            onReadFailure(definition.UserDataRoot, new IOException("浏览器目录包含链接，未检查链接目标"));
            yield break;
        }

        foreach (var profile in EnumerateProfiles(definition, ct, onReadFailure, IsExcluded))
        {
            foreach (var kind in browserTarget.DataKinds.Distinct())
            {
                foreach (var path in ResolveBrowserData(definition, profile, kind))
                {
                    if (IsExcluded(path)) continue;
                    JunkItem? found = null;
                    string? expectedFileIdentity = null;
                    var requireFileTarget = kind is JunkKind.BrowserCookies or JunkKind.BrowserHistory or JunkKind.BrowserDownloads
                        or JunkKind.BrowserFormData or JunkKind.BrowserPasswords;
                    try
                    {
                        if (!FileUtilities.Normalize(path).Contains(Path.DirectorySeparatorChar))
                        {
                            continue;
                        }
                        ct.ThrowIfCancellationRequested();
                        if (requireFileTarget && Directory.Exists(path)) throw new IOException($"浏览器文件位置被目录占用：{path}");
                        if (requireFileTarget && (expectedFileIdentity = CaptureFileIdentity(path)) is null) continue;
                        var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(Path.GetFullPath(path));
                        if (directory is not null && FileUtilities.ContainsDirectoryLink(directory))
                        {
                            onReadFailure(path, new IOException("缓存路径包含目录链接，未检查链接目标"));
                            continue;
                        }
                        var size = FileUtilities.Measure(path, null, out var measurementComplete, ct, exclusions,
                            includeStreams: includeAlternateStreams, progress: measurementProgress);
                        if (expectedFileIdentity is not null && CaptureFileIdentity(path) != expectedFileIdentity)
                            throw new IOException($"计量期间浏览器文件已被替换：{path}");
                        if (!measurementComplete) onReadFailure(path, new IOException("部分内容无法读取或包含链接，计量不完整"));
                        if (size == 0 && measurementComplete)
                        {
                            continue;
                        }

                        var verdict = ctx.Safety.Classify(new FileItem(path, size));
                        var description = $"{browserTarget.Browser} {DescribeDataKind(kind)}（{profile.Name}）";
                        var canClean = !(definition.IsFirefox && kind == JunkKind.BrowserHistory);
                        if (!canClean) description += "（同时包含书签，当前请在 Firefox 内清理历史，软件不会删除此库）";

                        found = new JunkItem(
                            Guid.NewGuid(),
                            kind,
                            browserTarget.Browser,
                            path,
                            verdict,
                            size,
                            DefaultSelected: measurementComplete && kind == JunkKind.BrowserCache,
                            description + (measurementComplete ? "" : "（计量不完整，部分文件无法读取或包含链接）"),
                            measurementComplete,
                            ScanExcludedPaths: exclusions,
                            CanClean: canClean, RequireFileTarget: requireFileTarget, ExpectedFileIdentity: expectedFileIdentity);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { onReadFailure(path, ex); }
                    if (found is not null) yield return found;
                }
            }
        }
    }

    private static IEnumerable<ProfileInfo> EnumerateProfiles(BrowserDef definition, CancellationToken ct,
        Action<string, Exception> onReadFailure, Func<string, bool> isExcluded)
    {
        if (!BrowserDirectoryExists(definition.UserDataRoot))
        {
            yield break;
        }

        if (definition.IsFirefox)
        {
            if (File.Exists(Path.Combine(definition.UserDataRoot, "prefs.js")))
            {
                yield return new ProfileInfo(Path.GetFileName(definition.UserDataRoot), definition.UserDataRoot);
                yield break;
            }
            var storeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var registered = FirefoxProfileRegistry.ReadProfiles(definition.UserDataRoot, ct, onReadFailure, id => storeIds.Add(id), isExcluded);
            var grouped = FirefoxProfileRegistry.ReadProfileGroups(definition.UserDataRoot, storeIds, ct, onReadFailure, isExcluded);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var registration in registered.Concat(grouped))
                if (seen.Add(registration.Path))
                    yield return new ProfileInfo(Path.GetFileName(registration.Path), registration.Path, UseDefaultFirefoxCache: false,
                        FirefoxCachePath: registration.LocalCachePath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "Mozilla", "Firefox"), definition.UseDefaultFirefoxCache));
            var profilesRoot = Path.Combine(definition.UserDataRoot, "Profiles");
            if (isExcluded(profilesRoot)) yield break;
            if (!BrowserDirectoryExists(profilesRoot))
            {
                yield break;
            }
            if (FileUtilities.ContainsDirectoryLink(profilesRoot))
            {
                onReadFailure(profilesRoot, new IOException("浏览器配置目录包含链接，未检查链接目标"));
                yield break;
            }
            foreach (var dir in Directory.EnumerateDirectories(profilesRoot))
            {
                ct.ThrowIfCancellationRequested();
                if (!isExcluded(dir) && IsReadableOrdinaryDirectory(dir, onReadFailure) && seen.Add(Path.GetFullPath(dir)))
                {
                    yield return new ProfileInfo(Path.GetFileName(dir), dir);
                }
            }
            yield break;
        }

        // 部分浏览器或便携版直接将数据放在根配置目录。
        var directProfile = definition.Browser == JunkBrowser.Opera || File.Exists(Path.Combine(definition.UserDataRoot, "Preferences"));
        if (directProfile)
            yield return new ProfileInfo("主配置", definition.UserDataRoot);
        else
            yield return new ProfileInfo("共享缓存", definition.UserDataRoot, SharedCachesOnly: true);

        // Chromium：Default + Profile N
        foreach (var dir in Directory.EnumerateDirectories(definition.UserDataRoot))
        {
            ct.ThrowIfCancellationRequested();
            if (isExcluded(dir)) continue;
            if (!IsReadableOrdinaryDirectory(dir, onReadFailure)) continue;
            var name = Path.GetFileName(dir);
            if (name == "Default"
                || (name.StartsWith("Profile ", StringComparison.Ordinal)
                    && int.TryParse(name["Profile ".Length..], out _))
                || File.Exists(Path.Combine(dir, "Preferences")))
            {
                yield return new ProfileInfo(name, dir);
            }
        }
    }

    // Exists 会把访问失败和类型冲突一并折叠成 false；扫描覆盖需要保留这些诊断。
    private static bool BrowserDirectoryExists(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory)) return true;
            throw new IOException($"浏览器目录位置被文件占用：{path}");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static bool IsReadableOrdinaryDirectory(string path, Action<string, Exception> onReadFailure)
    {
        try
        {
            if (!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return true;
            onReadFailure(path, new IOException("浏览器配置目录包含链接，未检查链接目标"));
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { onReadFailure(path, ex); return false; }
    }

    private static IEnumerable<string> ResolveBrowserData(
        BrowserDef definition,
        ProfileInfo profile,
        JunkKind kind)
    {
        var root = profile.Path;

        if (profile.SharedCachesOnly)
            return kind == JunkKind.BrowserCache
                ? new[] { "ShaderCache", "GrShaderCache", "GPUCache", "DawnCache", "GraphiteDawnCache" }.Select(name => Path.Combine(root, name))
                : Array.Empty<string>();

        if (definition.IsFirefox)
        {
            return kind switch
            {
                JunkKind.BrowserCache => profile.FirefoxCachePath is { } registeredCache
                    ? new[] { Path.Combine(root, "cache2"), registeredCache }.Distinct(StringComparer.OrdinalIgnoreCase)
                    : definition.UseDefaultFirefoxCache && profile.UseDefaultFirefoxCache
                    ? new[] { Path.Combine(root, "cache2"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Mozilla", "Firefox", "Profiles", profile.Name, "cache2") }
                    : new[] { Path.Combine(root, "cache2") },
                JunkKind.BrowserCookies => new[] { Path.Combine(root, "cookies.sqlite") },
                JunkKind.BrowserHistory => new[] { Path.Combine(root, "places.sqlite") },
                JunkKind.BrowserFormData => new[] { Path.Combine(root, "formhistory.sqlite") },
                JunkKind.BrowserPasswords => new[]
                {
                    Path.Combine(root, "logins.json"),
                    Path.Combine(root, "logins-backup.json")
                },
                _ => Array.Empty<string>()
            };
        }

        return kind switch
        {
            JunkKind.BrowserCache => new[]
            {
                Path.Combine(root, "Cache"),
                Path.Combine(root, "Code Cache"),
                Path.Combine(root, "GPUCache"),
                Path.Combine(root, "DawnCache"),
                Path.Combine(root, "GraphiteDawnCache"),
                Path.Combine(root, "ShaderCache")
            },
            JunkKind.BrowserOfflineData => new[]
            {
                Path.Combine(root, "Service Worker", "CacheStorage")
            },
            JunkKind.BrowserCookies => new[] { Path.Combine(root, "Network", "Cookies") },
            JunkKind.BrowserHistory => new[] { Path.Combine(root, "History") },
            JunkKind.BrowserFormData => new[] { Path.Combine(root, "Web Data") },
            JunkKind.BrowserPasswords => new[]
            {
                Path.Combine(root, "Network", "Login Data"),
                Path.Combine(root, "Login Data")
            },
            _ => Array.Empty<string>()
        };
    }

    // ---------------- 系统目标 ----------------

    internal static IReadOnlyList<ScanTarget> EnumerateThumbnailTargets(string localAppData)
    {
        var explorerDir = Path.Combine(
            localAppData, "Microsoft", "Windows", "Explorer");
        if (!Directory.Exists(explorerDir))
        {
            return Array.Empty<ScanTarget>();
        }
        return Directory.EnumerateFiles(explorerDir, "thumbcache_*.db")
            .Concat(Directory.EnumerateFiles(explorerDir, "iconcache_*.db"))
            .Select(file => new ScanTarget(file, "缩略图与图标缓存", RequireFileTarget: true))
            .ToList();
    }

    /// <summary>枚举 Office 缓存：SolutionPackages（加载项包缓存）与各版本（14.0/15.0/16.0…）缓存目录。</summary>
    internal static IReadOnlyList<ScanTarget> EnumerateOfficeCacheTargets(string localAppData, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var officeRoot = Path.Combine(localAppData, "Microsoft", "Office");
        if (!Directory.Exists(officeRoot))
        {
            return Array.Empty<ScanTarget>();
        }

        var targets = new List<ScanTarget>();
        var solutionPackages = Path.Combine(officeRoot, "SolutionPackages");
        if (Directory.Exists(solutionPackages))
        {
            targets.Add(new ScanTarget(solutionPackages, "Office 加载项包缓存（需关闭 Office，清理后可能需重新下载加载项）",
                AllowDefaultSelection: false, RequiredStoppedProcessImages: OfficeProcessImages));
        }

        foreach (var versionDir in Directory.EnumerateDirectories(officeRoot))
        {
            ct.ThrowIfCancellationRequested();
            // 仅处理数字版本目录（16.0 等），跳过 AI/DEM/FeatureFlags 等配置目录
            var name = Path.GetFileName(versionDir);
            if (!System.Version.TryParse(name, out _))
            {
                continue;
            }
            var cache = Path.Combine(versionDir, "OfficeFileCache");
            if (Directory.Exists(cache))
                targets.Add(new ScanTarget(cache, $"Office 文档缓存（{name}，先确认全部文档已保存并同步完成，再关闭 Office/OneDrive；关闭进程不代表已同步）",
                    AllowDefaultSelection: false, RequiredStoppedProcessImages: OfficeProcessImages));
        }
        return targets;
    }

    private static IReadOnlyList<ScanTarget> ResolveSystemTargets(JunkKind kind, CancellationToken ct, DeveloperCacheLocations? developerLocations)
    {
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return kind switch
        {
            JunkKind.Temp => new[]
            {
                new ScanTarget(
                    Path.GetTempPath(),
                    "当前用户临时文件")
            },
            JunkKind.WindowsTemp => new[]
            {
                new ScanTarget(Path.Combine(systemRoot, "Temp"), "Windows 临时文件")
            },
            JunkKind.Prefetch => ResolvePrefetchTargets(systemRoot),
            JunkKind.ThumbnailCache => EnumerateThumbnailTargets(localAppData),
            JunkKind.WindowsErrorReporting => new[]
            {
                new ScanTarget(
                    Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"),
                    "Windows 错误报告队列"),
                new ScanTarget(
                    Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive"),
                    "Windows 错误报告归档")
            },
            JunkKind.MemoryDump => ResolveMemoryDumpTargets(systemRoot, localAppData, ct),
            JunkKind.RecycleBin => new[]
            {
                new ScanTarget(
                    WindowsOperationExecutor.RecycleBinTarget,
                    "回收站")
            },
            JunkKind.PackageCache => ResolvePackageCacheTargets(programData),
            JunkKind.AppCache => ResolveApplicationCacheTargets(localAppData, roaming, developerLocations),
            JunkKind.AppLogs => ResolveApplicationLogTargets(localAppData, developerLocations, ct),
            JunkKind.OfficeCache => EnumerateOfficeCacheTargets(localAppData, ct),
            JunkKind.WpsBackup => ResolveWpsTargets(roaming),
            JunkKind.NuGetCache => ResolveNuGetCacheTargets(localAppData, userProfile, developerLocations),
            JunkKind.WindowsUpdateCache => new[]
            {
                new ScanTarget(
                    Path.Combine(systemRoot, "SoftwareDistribution", "Download"),
                    "Windows 更新下载缓存")
            },
            JunkKind.DeliveryOptimization => new[]
            {
                new ScanTarget(
                    Path.Combine(systemRoot, "SoftwareDistribution", "DeliveryOptimization"),
                    "传递优化缓存"),
                new ScanTarget(
                    Path.Combine(
                        systemRoot, "ServiceProfiles", "NetworkService", "AppData",
                        "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"),
                    "传递优化缓存（网络服务账户）")
            },
            JunkKind.FontCache => new[]
            {
                new ScanTarget(
                    Path.Combine(
                        systemRoot, "ServiceProfiles", "LocalService", "AppData",
                        "Local", "FontCache"),
                    "字体缓存")
            },
            JunkKind.IECache => new[]
            {
                new ScanTarget(
                    Path.Combine(localAppData, "Microsoft", "Windows", "INetCache"),
                    "IE / 系统网络缓存")
            },
            JunkKind.TerminalServicesCache => new[]
            {
                new ScanTarget(
                    Path.Combine(localAppData, "Microsoft", "Terminal Server Client", "Cache"),
                    "远程桌面缓存")
            },
            _ => Array.Empty<ScanTarget>()
        };
    }

    internal static IReadOnlyList<ScanTarget> ResolveMemoryDumpTargets(string systemRoot, string localAppData, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var targets = new List<ScanTarget>
        {
            new(Path.Combine(systemRoot, "Minidump"), "小型内存转储（排障数据，按需选择）"),
            new(Path.Combine(systemRoot, "MEMORY.DMP"), "完整内存转储（排障数据，按需选择）", RequireFileTarget: true)
        };
        var dumps = Path.Combine(localAppData, "CrashDumps");
        if (Directory.Exists(dumps) && !FileUtilities.ContainsDirectoryLink(dumps))
            foreach (var file in new DirectoryInfo(dumps).EnumerateFiles("*.dmp"))
            {
                ct.ThrowIfCancellationRequested();
                if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    targets.Add(new(file.FullName, "应用崩溃转储（排障数据，按需选择）", RequireFileTarget: true));
            }
        return targets;
    }

    // ---------------- 运行检测 ----------------

    private static List<string> FindRunningBrowsers(IEnumerable<JunkBrowser> browsers, IEnumerable<ProcessInfo> processes)
    {
        var imageNames = browsers.ToDictionary(
            b => Path.GetFileNameWithoutExtension(ImageNameOf(b)),
            b => b.ToString(), StringComparer.OrdinalIgnoreCase);

        return processes
            .Select(p => NormalizeProcessImageName(p.ProcessName))
            .Where(imageNames.ContainsKey)
            .Select(n => imageNames[n])
            .Distinct()
            .ToList();
    }

    private static string NormalizeProcessImageName(string image)
    {
        var name = Path.GetFileName(image);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static string ImageNameOf(JunkBrowser browser) => browser switch
    {
        JunkBrowser.Edge => "msedge.exe",
        JunkBrowser.Chrome => "chrome.exe",
        JunkBrowser.Firefox => "firefox.exe",
        JunkBrowser.Brave => "brave.exe",
        JunkBrowser.Opera => "opera.exe",
        JunkBrowser.Vivaldi => "vivaldi.exe",
        _ => throw new ArgumentOutOfRangeException(nameof(browser))
    };

    private static string DescribeDataKind(JunkKind kind) => kind switch
    {
        JunkKind.BrowserCache => "缓存",
        JunkKind.BrowserCookies => "Cookie",
        JunkKind.BrowserHistory => "历史记录",
        JunkKind.BrowserDownloads => "下载记录",
        JunkKind.BrowserFormData => "表单数据",
        JunkKind.BrowserPasswords => "已保存密码",
        JunkKind.BrowserOfflineData => "离线网页数据（删除后可能无法离线使用站点）",
        _ => kind.ToString()
    };

    // ---------------- 定义与内部类型 ----------------

    private static readonly IReadOnlyDictionary<JunkBrowser, BrowserDef> BrowserDefinitions =
        new Dictionary<JunkBrowser, BrowserDef>
        {
            [JunkBrowser.Edge] = new(
                JunkBrowser.Edge,
                "msedge.exe",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "Edge", "User Data"),
                IsFirefox: false),
            [JunkBrowser.Chrome] = new(
                JunkBrowser.Chrome,
                "chrome.exe",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Google", "Chrome", "User Data"),
                IsFirefox: false),
            [JunkBrowser.Brave] = new(
                JunkBrowser.Brave,
                "brave.exe",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BraveSoftware", "Brave-Browser", "User Data"),
                IsFirefox: false),
            [JunkBrowser.Opera] = new(
                JunkBrowser.Opera,
                "opera.exe",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Opera Software", "Opera Stable"),
                IsFirefox: false),
            [JunkBrowser.Vivaldi] = new(
                JunkBrowser.Vivaldi,
                "vivaldi.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vivaldi", "User Data"),
                IsFirefox: false),
            [JunkBrowser.Firefox] = new(
                JunkBrowser.Firefox,
                "firefox.exe",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Mozilla", "Firefox"),
                IsFirefox: true)
        };

    private sealed record BrowserDef(
        JunkBrowser Browser,
        string ImageName,
        string UserDataRoot,
        bool IsFirefox,
        bool UseDefaultFirefoxCache = true);

    private sealed record ProfileInfo(string Name, string Path, bool SharedCachesOnly = false, bool UseDefaultFirefoxCache = true,
        string? FirefoxCachePath = null);

    internal sealed record ScanTarget(string Path, string Description, bool AllowDefaultSelection = true,
        IReadOnlyList<string>? RequiredStoppedProcessImages = null, bool UsesDeveloperCacheLocations = false, bool CanClean = true,
        bool TopLevelLogsOnly = false, bool RequireFileTarget = false);

    private static IEnumerable<string> RequiredStoppedApplications(JunkItem item)
        => (item.RequiredStoppedProcessImages ?? Array.Empty<string>())
            .Concat(item.Kind switch
            {
                JunkKind.PackageCache => PackageInstallerImages,
                JunkKind.OfficeCache => OfficeProcessImages,
                JunkKind.WpsBackup => WpsProcessImages,
                JunkKind.NuGetCache => NuGetProcessImages,
                _ => Array.Empty<string>()
            });

    internal static IReadOnlyList<ScanTarget> ResolvePackageCacheTargets(string programData)
        => [new(Path.Combine(programData, "Package Cache"),
            "安装器包缓存（可能用于修复或卸载；确认安装源可用、关闭安装器后手动清理）",
            AllowDefaultSelection: false, RequiredStoppedProcessImages: PackageInstallerImages)];

    internal static IReadOnlyList<ScanTarget> ResolvePrefetchTargets(string systemRoot)
        => [new(Path.Combine(systemRoot, "Prefetch"),
            "预读取文件（删除后短期启动略慢，请按需手动选择）", AllowDefaultSelection: false)];

    internal static IReadOnlyList<ScanTarget> ResolveWpsTargets(string roaming)
    {
        var processes = WpsProcessImages;
        return new[]
        {
            new ScanTarget(Path.Combine(roaming, "Kingsoft", "wps", "addons"), "WPS 加载项数据（需关闭 WPS，清理后可能重新加载或下载）", false, processes),
            new ScanTarget(Path.Combine(roaming, "Kingsoft", "wps", "download"), "WPS 下载缓存（请先确认无需保留，需关闭 WPS）", false, processes),
            new ScanTarget(Path.Combine(roaming, "Kingsoft", "office6", "backup"), "WPS 文档自动备份（可能用于恢复未保存文件，本工具保留；请在 WPS 备份中心管理）",
                AllowDefaultSelection: false, CanClean: false),
            new ScanTarget(Path.Combine(roaming, "Kingsoft", "office6", "log"), "WPS 日志（需关闭 WPS）", false, processes),
            new ScanTarget(Path.Combine(roaming, "Kingsoft", "office6", "wns"), "WPS 推送缓存（需关闭 WPS）", false, processes)
        };
    }

    private static bool IsWpsDocumentBackupPath(string path)
    {
        for (string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); current is not null; current = Path.GetDirectoryName(current))
            if (string.Equals(Path.GetFileName(current), "backup", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(current) is { } office
                && string.Equals(Path.GetFileName(office), "office6", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(office) is { } vendor
                && string.Equals(Path.GetFileName(vendor), "Kingsoft", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static IReadOnlyList<ScanTarget> ResolveNuGetCacheTargets(string localAppData, string userProfile, DeveloperCacheLocations? developerLocations = null)
    {
        var locations = (developerLocations ?? new DeveloperCacheLocations()).Normalize();
        return new[]
        {
            (Path: locations.NuGetPackagesRoot ?? Path.Combine(userProfile, ".nuget", "packages"), Name: "NuGet 全局包目录", Custom: locations.NuGetPackagesRoot is not null),
            (Path: Path.Combine(localAppData, "NuGet", "Cache"), Name: "NuGet 旧版下载缓存", Custom: false),
            (Path: locations.NuGetHttpRoot ?? Path.Combine(localAppData, "NuGet", "v3-cache"), Name: "NuGet HTTP 缓存", Custom: locations.NuGetHttpRoot is not null),
            (Path: locations.NuGetPluginsRoot ?? Path.Combine(localAppData, "NuGet", "plugins-cache"), Name: "NuGet 插件缓存", Custom: locations.NuGetPluginsRoot is not null)
        }.Select(cache => new ScanTarget(cache.Path,
            $"{cache.Name}（{(cache.Custom ? "自定义位置" : "默认位置")}；需关闭 Visual Studio、dotnet/MSBuild/NuGet；清理后可能重新下载，离线构建可能失败）",
            AllowDefaultSelection: false, RequiredStoppedProcessImages: NuGetProcessImages, UsesDeveloperCacheLocations: true)).ToArray();
    }

    internal static IReadOnlyList<ScanTarget> ResolveApplicationLogTargets(string localAppData, DeveloperCacheLocations? developerLocations = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var locations = (developerLocations ?? new DeveloperCacheLocations()).Normalize();
        var targets = new List<ScanTarget> { new(Path.Combine(localAppData, "Microsoft", "Windows", "Logs"), "用户级应用日志") };
        var logRoot = locations.NpmLogsRoot ?? Path.Combine(locations.NpmRoot ?? Path.Combine(localAppData, "npm-cache"), "_logs");
        targets.Add(new(logRoot, "npm 诊断日志文件（仅顶层 .log；需关闭 Node.js/npm/npx；确认无需排查之前的错误后手动选择）",
            AllowDefaultSelection: false, RequiredStoppedProcessImages: ["node.exe", "npm.exe", "npx.exe"], UsesDeveloperCacheLocations: true,
            TopLevelLogsOnly: true));
        return targets;
    }

    private static IReadOnlyList<string> EnumerateTopLevelLogFiles(string logRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!BrowserDirectoryExists(logRoot)) return [];
        FileSystemLinkGuard.EnsureNoLinks(logRoot, requireExists: true);
        var files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(logRoot))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetExtension(file).Equals(".log", StringComparison.OrdinalIgnoreCase)) files.Add(file);
        }
        ct.ThrowIfCancellationRequested();
        FileSystemLinkGuard.EnsureNoLinks(logRoot, requireExists: true);
        return files;
    }

    internal static IReadOnlyList<ScanTarget> ResolveApplicationCacheTargets(string localAppData, string roaming, DeveloperCacheLocations? developerLocations = null)
    {
        var locations = (developerLocations ?? new DeveloperCacheLocations()).Normalize();
        var pipRoot = locations.PipRoot ?? Path.Combine(localAppData, "pip", "Cache");
        var npmRoot = locations.NpmRoot ?? Path.Combine(localAppData, "npm-cache");
        var targets = new List<ScanTarget>
        {
            new(Path.Combine(localAppData, "D3DSCache"), "DirectX 着色器缓存（清理后首次运行可能较慢）", false),
            new(Path.Combine(localAppData, "NVIDIA", "DXCache"), "NVIDIA DirectX 缓存（清理后首次运行可能较慢）", false),
            new(Path.Combine(localAppData, "NVIDIA", "GLCache"), "NVIDIA OpenGL 缓存（清理后首次运行可能较慢）", false),
            new(Path.Combine(localAppData, "AMD", "DxCache"), "AMD DirectX 缓存（清理后首次运行可能较慢）", false),
            new(Path.Combine(roaming, "NVIDIA", "ComputeCache"), "NVIDIA CUDA 编译缓存（清理后需要重新编译，首次运行可能较慢）", false)
        };
        // 仅覆盖 pip 文档中的默认缓存位置和 HTTP/wheel 子目录，不扫描环境或已安装包。
        var pythonImages = new[] { "python.exe", "pythonw.exe", "python3.exe", "python3w.exe", "py.exe", "pip.exe", "pip3.exe" };
        foreach (var cache in new[] { "http", "http-v2", "wheels" })
            targets.Add(new ScanTarget(Path.Combine(pipRoot, cache),
                $"pip 包缓存（{cache}，需关闭 Python/pip；清理后可能重新下载或构建软件包）",
                AllowDefaultSelection: false, RequiredStoppedProcessImages: pythonImages, UsesDeveloperCacheLocations: true));
        foreach (var cache in new[] { (Folder: "_cacache", Name: "npm 下载缓存"), (Folder: "_npx", Name: "npx 临时工具缓存") })
            targets.Add(new ScanTarget(Path.Combine(npmRoot, cache.Folder),
                $"{cache.Name}（需关闭 Node.js/npm/npx；清理后需要重新下载，离线时可能无法安装或运行工具）",
                AllowDefaultSelection: false, RequiredStoppedProcessImages: ["node.exe", "npm.exe", "npx.exe"], UsesDeveloperCacheLocations: true));
        foreach (var editor in new[] { (Folder: "Code", Name: "VS Code", Image: "Code.exe"),
            (Folder: "Code - Insiders", Name: "VS Code Insiders", Image: "Code - Insiders.exe") })
            targets.AddRange(new[] { "Cache", "CachedData", "Code Cache", "GPUCache" }
                .Select(name => new ScanTarget(Path.Combine(roaming, editor.Folder, name),
                    $"{editor.Name} 缓存（{name}，需关闭编辑器后清理）", RequiredStoppedProcessImages: new[] { editor.Image })));
        foreach (var application in new[] { "QQGuild", "MiniBrowser", "QQGameTempest" })
            foreach (var cache in new[] { "Cache", "Code Cache", "GPUCache" })
                targets.Add(new ScanTarget(Path.Combine(localAppData, "Tencent", application, cache), $"{application} 缓存（{cache}）"));
        return targets;
    }
}
