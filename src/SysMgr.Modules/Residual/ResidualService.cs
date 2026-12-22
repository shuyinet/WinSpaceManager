using SysMgr.Core.Logging;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Modules.Internal;
using SysMgr.Modules.Residual.Errors;

namespace SysMgr.Modules.Residual;

/// <summary>
/// 残留清除模块实现（IResidualService，FR-RESIDUAL-01/02/03）。
/// 五维度扫描，候选项统一经 ISafetyClassifier 打级；清除经 TRUST-02 预演 → OpQueue。
/// </summary>
public sealed class ResidualService : IResidualService
{
    private const int MinKeywordLength = 3;
    private const int DirSizeTimeoutMs = 5_000;
    private const int ClsidScanTimeoutMs = 10_000;

    /// <summary>关键词停用词（与 rules/residual_stopwords.json 同源的 V1 内置基准）。</summary>
    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Update", "Setup", "Microsoft", "Runtime", "Tools", "Installer", "Patch",
        "Driver", "Windows", "Component", "Helper", "Service", "Application",
        "App", "Software", "System", "Install", "Uninstall"
    };

    private readonly IRegistry _registry;
    private readonly IServiceQuery _services;
    private readonly ITaskQuery _tasks;
    private readonly IReadOnlyList<string>? _fileRoots;

    private IModuleContext? _ctx;

    public string ModuleId => "residual";
    public string DisplayName => "残留清除";
    public ModuleVersion Version => new(1, 0, "V1");

    public ResidualService(IRegistry registry, IServiceQuery services, ITaskQuery tasks) : this(registry, services, tasks, null) { }

    internal ResidualService(IRegistry registry, IServiceQuery services, ITaskQuery tasks, IReadOnlyList<string>? fileRoots)
    {
        _registry = registry;
        _services = services;
        _tasks = tasks;
        if (fileRoots?.Any(root => !Path.IsPathFullyQualified(root)) == true)
            throw new ArgumentException("扫描根目录必须为绝对路径", nameof(fileRoots));
        _fileRoots = fileRoots?.ToArray();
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
                ["service"] = "ok",
                ["task"] = "ok"
            }));

    /// <inheritdoc />
    public async IAsyncEnumerable<ResidualItem> ScanResidualAsync(
        ResidualScanTarget target,
        ResidualScanOptions options,
        IProgress<ScanProgress>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keywords = BuildKeywords(target, options, out var publisherIsSecondary);
        var categories = options.Categories ?? Enum.GetValues<ResidualCategory>();
        var scannedCount = 0;
        var unreadable = 0;
        var samples = new List<string>();
        void Unreadable(string path, Exception error)
        { unreadable++; if (samples.Count < 10) samples.Add($"{path}：{error.Message}"); }
        var phases = new List<(string Name, IEnumerable<ResidualItem> Items)>();
        if (categories.Contains(ResidualCategory.Registry)) phases.Add(("注册表", ScanRegistry(target, keywords, ct, Unreadable)));
        if (categories.Contains(ResidualCategory.File)) phases.Add(("文件", ScanFiles(keywords, ct, Unreadable)));
        if (categories.Contains(ResidualCategory.Startup))
        {
            phases.Add(("注册表启动项", ScanStartupRegistry(keywords, ct, Unreadable)));
            phases.Add(("快捷方式", ScanShortcuts(keywords, ct, Unreadable)));
        }
        if (categories.Contains(ResidualCategory.Service)) phases.Add(("服务", ScanServices(keywords, ct)));
        if (categories.Contains(ResidualCategory.ScheduledTask)) phases.Add(("计划任务", ScanTasks(keywords, ct)));
        foreach (var phase in phases)
        {
            using var enumerator = phase.Items.GetEnumerator();
            var finished = false;
            while (!finished)
            {
                var batch = await Task.Run(() =>
                {
                    var found = new List<ResidualItem>(128);
                    while (found.Count < 128)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if (!enumerator.MoveNext()) { finished = true; break; }
                            found.Add(enumerator.Current);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                            or System.Runtime.InteropServices.ExternalException or System.ComponentModel.Win32Exception)
                        { Unreadable(phase.Name, ex); finished = true; break; }
                    }
                    return found;
                }, ct);
                foreach (var item in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    scannedCount++;
                    progress?.Report(new ScanProgress(ScanPhase.Enumerating, scannedCount, null, null, item.Target));
                    var candidate = item with { SoftwareId = target.SoftwareId };
                    if (publisherIsSecondary && string.Equals(item.MatchedBy, target.Publisher?.Trim(), StringComparison.OrdinalIgnoreCase))
                        candidate = candidate with
                        {
                            Verdict = new SafetyVerdict(SafetyLevel.Low,
                                item.Verdict.Reason + "；仅发布商名称命中，同一发布商可能拥有其他软件，需人工确认归属", item.Verdict.Evidence),
                            Description = item.Description + "（仅发布商关联，需人工确认）"
                        };
                    yield return candidate;
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        progress?.Report(new ScanProgress(ScanPhase.Done, scannedCount, null, null, null,
            UnreadableCount: unreadable, UnreadableSamples: samples.ToArray()));
    }

    /// <inheritdoc />
    public async Task<OperationResult> EnqueueCleanupAsync(
        IReadOnlyList<ResidualItem> items,
        ResidualCleanupOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");

        if (items.Count == 0)
        {
            throw new ResidualItemsEmptyException();
        }

        if (options.DryRun)
        {
            // 仅扫描不删除：返回预览报告，不构造计划、不触达队列
            return new OperationResult(Guid.Empty, true, TimeSpan.Zero, null, null);
        }

        await Task.Run(() =>
        {
            foreach (var item in items.Where(item => item.Category == ResidualCategory.File
                || (item.Category == ResidualCategory.Startup && item.ValueName is null)))
            {
                ct.ThrowIfCancellationRequested();
                if (!Path.IsPathFullyQualified(item.Target)) throw new ArgumentException("残留文件目标必须为绝对路径");
                if (ContainsFileLink(item.Target))
                    throw new OperationPreconditionFailedException($"残留路径包含文件系统链接，未提交清除，请重新扫描：{item.Target}");
            }
        }, ct);
        ct.ThrowIfCancellationRequested();
        var actions = items.Select(BuildAction).ToList();
        // 详设 02 §FR-RESIDUAL-02：含任一 Low 项则整体 Low（High=0 < Low=2，数值上取大）
        var safety = items
            .Select(i => i.Verdict.Level)
            .Aggregate((a, b) => a > b ? a : b);

        var plan = new OperationPlan(
            Guid.NewGuid(),
            "residual",
            "FR-RESIDUAL-02",
            $"清除 {items.Count} 项软件残留",
            safety,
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

    // ---------------- 维度扫描 ----------------

    private IEnumerable<ResidualItem> ScanRegistry(
        ResidualScanTarget target,
        IReadOnlyList<string> keywords,
        CancellationToken ct, Action<string, Exception> unreadable)
    {
        // 1. Uninstall 孤儿键
        foreach (var hive in new[]
                 {
                     RegistryRoots.UninstallHklm,
                     RegistryRoots.UninstallHklmWow,
                     RegistryRoots.UninstallHkcu
                 })
        {
            foreach (var subName in SafeSubKeys(hive, unreadable))
            {
                ct.ThrowIfCancellationRequested();
                var key = Path.Combine(hive, subName);
                var name = SafeGetValue(key, "DisplayName", unreadable);
                if (name is not null
                    && TryMatchWord(name, keywords, out var matched))
                {
                    yield return Emit(
                        ResidualCategory.Registry, key, null, null, matched,
                        new RegistryItem(key, null),
                        $"注册表残留：{name}");
                }
            }
        }

        // 2. App Paths
        foreach (var exeName in SafeSubKeys(RegistryRoots.AppPaths, unreadable))
        {
            ct.ThrowIfCancellationRequested();
            var bare = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? exeName[..^4]
                : exeName;
            if (TryMatchWord(bare, keywords, out var matched))
            {
                var key = Path.Combine(RegistryRoots.AppPaths, exeName);
                yield return Emit(
                    ResidualCategory.Registry, key, null, null, matched,
                    new RegistryItem(key, null),
                    $"App Paths：{exeName}");
            }
        }

        // 4. CLSID / Shell Extensions（限时 10s 降级）
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var clsidRoot = Path.Combine(RegistryRoots.Hklm, "SOFTWARE", "Classes", "CLSID");
        foreach (var clsidName in SafeSubKeys(clsidRoot, unreadable))
        {
            ct.ThrowIfCancellationRequested();
            if (elapsed.ElapsedMilliseconds > ClsidScanTimeoutMs)
            {
                unreadable(clsidRoot, new IOException("CLSID 扫描达到时间预算，未检查完全部项目"));
                break;
            }
            var clsidKey = Path.Combine(clsidRoot, clsidName);
            var inprocKey = Path.Combine(clsidKey, "InprocServer32");
            var inproc = SafeGetValue(inprocKey, null, unreadable);
            if (inproc is null)
            {
                continue;
            }
            var locationHit = target.InstallLocation is not null
                && FileUtilities.IsUnder(inproc.Trim().Trim('"'), target.InstallLocation);
            TryMatchPathComponents(inproc, keywords, out var matched);
            if (locationHit || matched.Length > 0)
            {
                yield return Emit(
                    ResidualCategory.Registry, clsidKey, null, null,
                    locationHit ? target.InstallLocation! : matched,
                    new RegistryItem(clsidKey, null),
                    $"Shell 扩展：{clsidName}");
            }
        }
    }

    private IEnumerable<ResidualItem> ScanFiles(IReadOnlyList<string> keywords, CancellationToken ct, Action<string, Exception> unreadable)
    {
        var roots = _fileRoots ?? new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            SysMgr.Infra.Native.Shell32Native.GetKnownFolderPath(new Guid("DFDF76A2-C82A-4D63-906A-5644AC457385")) ?? string.Empty
        };

        // 1. 六根目录顶层子目录
        foreach (var root in roots
                     .Where(r => !string.IsNullOrEmpty(r))
                     .Where(Directory.Exists)
                     .Select(r => r!))
        {
            string[] dirs;
            try
            {
                if (ContainsFileLink(root!))
                { unreadable(root!, new IOException("文件扫描入口包含目录链接，已跳过")); continue; }
                dirs = Directory.GetDirectories(root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable(root!, ex);
                continue;
            }
            foreach (var dir in dirs)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (!TryMatchWord(name, keywords, out var matched))
                {
                    continue;
                }
                bool linked;
                try { linked = ContainsFileLink(dir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { unreadable(dir, ex); continue; }
                if (linked)
                { unreadable(dir, new IOException("匹配目录包含文件系统链接，可能是搬家入口，已跳过")); continue; }
                var size = FileUtilities.Measure(
                    dir, TimeSpan.FromMilliseconds(DirSizeTimeoutMs), out var complete, ct);
                if (!complete) unreadable(dir, new IOException("目录大小计量未完成"));
                yield return Emit(
                    ResidualCategory.File, dir, null, complete ? size : null, matched,
                    new FileItem(dir, size),
                    $"目录残留：{name}" + (complete ? "" : "（大小待复核）"));
            }
        }

    }

    private static bool ContainsFileLink(string path)
    {
        try { if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return true; }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return FileUtilities.ContainsDirectoryLink(path);
    }

    private IEnumerable<ResidualItem> ScanStartupRegistry(IReadOnlyList<string> keywords, CancellationToken ct, Action<string, Exception> unreadable)
    {
        foreach (var runKey in new[] { RegistryRoots.RunHkcu, RegistryRoots.RunHklm, RegistryRoots.RunHklmWow })
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyCollection<RegistryValueInfo> values;
            try { values = _registry.EnumerateValues(runKey); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { unreadable(runKey, ex); continue; }
            foreach (var value in values)
            {
                ct.ThrowIfCancellationRequested();
                if (value.Data is not null && TryMatchPathComponents(value.Data, keywords, out var matched))
                    yield return Emit(ResidualCategory.Startup, runKey, value.Name, null, matched,
                        new RegistryItem(runKey, value.Name), $"启动项：{value.Name}（{DescribeRunKey(runKey)}）");
            }
        }
    }

    private IEnumerable<ResidualItem> ScanShortcuts(IReadOnlyList<string> keywords, CancellationToken ct, Action<string, Exception> unreadable)
    {
        var startMenuRoots = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Start Menu", "Programs"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                "Programs")
        };
        foreach (var menuRoot in startMenuRoots.Where(Directory.Exists))
        {
            foreach (var lnk in EnumerateShortcuts(menuRoot, ct, unreadable))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileNameWithoutExtension(lnk);
                if (TryMatchWord(name, keywords, out var matched))
                {
                    yield return Emit(
                        ResidualCategory.Startup, lnk, null, null, matched,
                        new FileItem(lnk, 0),
                        $"开始菜单快捷方式：{name}");
                }
            }
        }
    }

    internal static IEnumerable<string> EnumerateShortcuts(string root, CancellationToken ct, Action<string, Exception> unreadable)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (FileUtilities.ContainsDirectoryLink(root))
            { unreadable(root, new IOException("快捷方式入口包含目录链接，已跳过")); yield break; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { unreadable(root, ex); yield break; }
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            try
            {
                if (FileUtilities.ContainsDirectoryLink(directory.FullName))
                { unreadable(directory.FullName, new IOException("目录出现链接，已跳过")); continue; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { unreadable(directory.FullName, ex); continue; }
            IEnumerator<FileSystemInfo> entries;
            try { entries = directory.EnumerateFileSystemInfos().GetEnumerator(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { unreadable(directory.FullName, ex); continue; }
            using (entries)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    FileSystemInfo entry;
                    FileAttributes attributes;
                    try
                    {
                        if (!entries.MoveNext()) break;
                        entry = entries.Current;
                        attributes = entry.Attributes;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { unreadable(directory.FullName, ex); break; }
                    if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (attributes.HasFlag(FileAttributes.Directory)) pending.Push((DirectoryInfo)entry);
                    else if (entry.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) yield return entry.FullName;
                }
            }
        }
    }

    private IEnumerable<ResidualItem> ScanServices(IReadOnlyList<string> keywords, CancellationToken ct)
    {
        foreach (var service in _services.EnumerateServices())
        {
            ct.ThrowIfCancellationRequested();
            string? matched = TryMatchWord(service.Name, keywords, out var byName) ? byName : null;
            if (TryMatchWord(service.DisplayName, keywords, out var byDisplay)) matched = PreferMatch(matched, byDisplay, keywords);
            if (service.PathName is not null && TryMatchPathComponents(service.PathName, keywords, out var byPath))
                matched = PreferMatch(matched, byPath, keywords);

            if (matched is not null)
            {
                yield return Emit(
                    ResidualCategory.Service, service.Name, null, null, matched,
                    new ServiceItem(service.Name),
                    $"服务：{service.DisplayName}");
            }
        }
    }

    private IEnumerable<ResidualItem> ScanTasks(IReadOnlyList<string> keywords, CancellationToken ct)
    {
        foreach (var task in _tasks.Enumerate())
        {
            ct.ThrowIfCancellationRequested();
            var paths = (task.ExecutablePaths ?? Array.Empty<string>())
                .Concat(task.ExecutablePath is null ? Array.Empty<string>() : new[] { task.ExecutablePath })
                .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string? matched = TryMatchWord(task.Name, keywords, out var byName) ? byName : null;
            var associated = 0;
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryMatchPathComponents(path, keywords, out var byPath)) continue;
                associated++;
                matched = PreferMatch(matched, byPath, keywords);
            }

            if (matched is not null)
            {
                var item = Emit(
                    ResidualCategory.ScheduledTask, task.Path, null, null, matched,
                    new ScheduledTaskItem(task.Path),
                    $"计划任务：{task.Name}");
                if (task.HasUnresolvedActions || paths.Length == 0 || associated != paths.Length)
                    item = item with
                    {
                        Verdict = new SafetyVerdict(SafetyLevel.Low,
                            item.Verdict.Reason + "；任务含未确认关联的执行动作，删除整个任务可能影响其他程序", paths),
                        Description = item.Description + "（需人工确认全部执行动作）"
                    };
                yield return item;
            }
        }
    }

    // ---------------- 关键词与匹配 ----------------

    private IReadOnlyList<string> BuildKeywords(
        ResidualScanTarget target,
        ResidualScanOptions options, out bool publisherIsSecondary)
    {
        publisherIsSecondary = false;
        var keywords = new List<string> { target.DisplayName.Trim() };
        if (!string.IsNullOrWhiteSpace(target.InstallLocation))
        {
            keywords.Add(Path.GetFileName(
                target.InstallLocation.TrimEnd(Path.DirectorySeparatorChar)));
        }
        if (options.AdditionalKeywords is not null)
        {
            keywords.AddRange(options.AdditionalKeywords.Where(k => !string.IsNullOrWhiteSpace(k)));
        }

        var filtered = keywords
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(k => !Stopwords.Contains(k))
            .Where(k => k.Length >= MinKeywordLength)
            .OrderByDescending(k => k.Length)
            .ToList();

        var publisher = target.Publisher?.Trim();
        if (!string.IsNullOrEmpty(publisher) && publisher.Length >= MinKeywordLength && !Stopwords.Contains(publisher)
            && !filtered.Contains(publisher, StringComparer.OrdinalIgnoreCase))
        {
            filtered.Add(publisher);
            publisherIsSecondary = true;
        }

        if (filtered.Count == 0)
        {
            throw new ResidualTargetInvalidException(target);
        }
        return filtered;
    }

    private static bool TryMatchWord(
        string name,
        IReadOnlyList<string> keywords,
        out string matched)
    {
        foreach (var keyword in keywords)
        {
            if (MatchWordBoundary(name, keyword))
            {
                matched = keyword;
                return true;
            }
        }
        matched = string.Empty;
        return false;
    }

    private static bool TryMatchPathComponents(
        string text,
        IReadOnlyList<string> keywords,
        out string matched)
    {
        var components = text.Trim().Trim('"').Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var keyword in keywords)
            foreach (var component in components)
                if (MatchWordBoundary(component.TrimStart('"'), keyword)) { matched = keyword; return true; }
        matched = string.Empty;
        return false;
    }

    private static string PreferMatch(string? current, string candidate, IReadOnlyList<string> keywords)
    {
        if (current is null) return candidate;
        foreach (var keyword in keywords)
        {
            if (keyword.Equals(current, StringComparison.OrdinalIgnoreCase)) return current;
            if (keyword.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return candidate;
        }
        return current;
    }

    private static bool MatchWordBoundary(string name, string keyword)
    {
        if (name.Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (name.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            var next = name[keyword.Length];
            return next is ' ' or '_' or '-' or '.';
        }
        return false;
    }

    // ---------------- 输出与动作映射 ----------------

    private ResidualItem Emit(
        ResidualCategory category,
        string target,
        string? valueName,
        long? sizeBytes,
        string matchedBy,
        ScannedItem scanned,
        string description)
    {
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");
        var verdict = ctx.Safety.Classify(scanned);
        return new ResidualItem(
            Guid.NewGuid(),
            Guid.Empty,
            category,
            target,
            valueName,
            verdict,
            sizeBytes,
            matchedBy,
            description);
    }

    private static OperationAction BuildAction(ResidualItem item) => item.Category switch
    {
        ResidualCategory.File => new OperationAction(
            ActionKind.DeleteFile, item.Target, null,
            item.EstimatedSizeBytes, null, null, null, null, null, null, null),

        ResidualCategory.Registry => new OperationAction(
            ActionKind.DeleteRegistry, null, null, null, null,
            item.Target, item.ValueName, null, null, null, null),

        ResidualCategory.Service => new OperationAction(
            ActionKind.StopService, null, null, null, null, null, null, null, null,
            item.Target, null),

        ResidualCategory.ScheduledTask => new OperationAction(
            ActionKind.DeleteScheduledTask, null, null, null, null, null, null, null, null, null,
            item.Target),

        ResidualCategory.Startup => item.ValueName is not null
            ? new OperationAction(
                ActionKind.DeleteRegistry, null, null, null, null,
                item.Target, item.ValueName, null, null, null, null)
            : new OperationAction(
                ActionKind.DeleteFile, item.Target, null, null, null, null, null, null, null, null, null),

        _ => throw new ArgumentOutOfRangeException(nameof(item))
    };

    // ---------------- 安全封装 ----------------

    private IReadOnlyCollection<string> SafeSubKeys(string key, Action<string, Exception> unreadable)
    {
        try
        {
            return _registry.EnumerateSubKeyNames(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            unreadable(key, ex);
            return Array.Empty<string>();
        }
    }

    private string? SafeGetValue(string key, string? valueName, Action<string, Exception> unreadable)
    {
        try
        {
            return _registry.GetValue(key, valueName);
        }
        catch (KeyNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            unreadable(key, ex);
            // 扫描期间键可能已不存在或无权限读取，按"无此值"降级
            return null;
        }
    }

    private static string DescribeRunKey(string runKey) => runKey switch
    {
        _ when runKey.Equals(RegistryRoots.RunHkcu, StringComparison.Ordinal) => "HKCU Run",
        _ when runKey.Equals(RegistryRoots.RunHklm, StringComparison.Ordinal) => "HKLM Run",
        _ => runKey
    };
}
