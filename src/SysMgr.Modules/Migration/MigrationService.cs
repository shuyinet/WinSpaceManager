using System.Security.Cryptography;
using SysMgr.Core.Operations;
using System.Buffers;
using SysMgr.Core.Queue;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Modules.Internal;
using SysMgr.Modules.Migration.Errors;

namespace SysMgr.Modules.Migration;

/// <summary>
/// 文件迁移引擎实现（IMigrationService，FR-MIGRATE-01）。
/// 预检只读；执行构造 MoveFile/CopyFile + CreateJunction 动作计划，经 TRUST-02 预演 → OpQueue。
/// </summary>
public sealed class MigrationService : IMigrationService
{
    private IModuleContext? _ctx;
    private readonly IProcessQuery? _processes;
    private readonly IServiceQuery? _services;
    private readonly ITaskQuery? _tasks;
    private readonly IFileStreams _fileStreams;
    private readonly Func<string, long> _freeSpace;
    private readonly Func<string, long> _allocationUnit;
    private readonly Func<string, DirectoryMetadata> _readDirectoryMetadata;

    public MigrationService(IProcessQuery? processes = null, IServiceQuery? services = null, ITaskQuery? tasks = null, IFileStreams? fileStreams = null)
        : this(processes, services, tasks, fileStreams, null) { }

    internal MigrationService(IProcessQuery? processes, IServiceQuery? services, ITaskQuery? tasks,
        IFileStreams? fileStreams, Func<string, long>? freeSpace, Func<string, long>? allocationUnit = null,
        Func<string, DirectoryMetadata>? readDirectoryMetadata = null)
    {
        _processes = processes;
        _services = services;
        _tasks = tasks;
        _fileStreams = fileStreams ?? new SysMgr.Infra.FileStreamQuery();
        _freeSpace = freeSpace ?? SysMgr.Infra.Native.DiskSpaceNative.GetAvailableBytes;
        _allocationUnit = allocationUnit ?? SysMgr.Infra.Native.DiskSpaceNative.GetAllocationUnitBytes;
        _readDirectoryMetadata = readDirectoryMetadata ?? ReadDirectoryMetadata;
    }

    public string ModuleId => "migration";
    public string DisplayName => "大文件搬家";
    public ModuleVersion Version => new(1, 0, "V1");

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
                ["queue"] = "ok"
            }));

    /// <inheritdoc />
    public async Task<MigrationValidation> ValidateAsync(
        MigrationRequest request,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = request with { Sources = request.Sources.ToArray() };
        var (_, validation) = await InspectAsync(request, ct);
        progress?.Report(new ScanProgress(ScanPhase.Done, 0, null, null, null));
        return validation;
    }

    /// <inheritdoc />
    public async Task<OperationResult> EnqueueMigrationAsync(
        MigrationRequest request,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var ctx = _ctx ?? throw new InvalidOperationException("模块尚未初始化");

        ArgumentNullException.ThrowIfNull(request);
        request = request with { Sources = request.Sources.ToArray() };
        var (entries, validation) = await InspectAsync(request, ct);
        if (!validation.CanMigrate)
        {
            throw new MigrationPrecheckFailedException(validation.Issues);
        }

        var (plan, actions, fileActionOffset, plannedDirectories) = await Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var actions = new List<OperationAction>();
            var directoryMetadata = new List<OperationAction>();
            var sourceDirectoryMetadata = new Dictionary<string, DirectoryMetadata>();
            var reservedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (request.Kind == MigrationKind.Folder)
            {
                var root = FileUtilities.Normalize(request.Sources[0]);
                var directories = new List<string> { root };
                for (var i = 0; i < directories.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    FileSystemLinkGuard.EnsureNoLinks(directories[i], requireExists: true);
                    foreach (var sub in Directory.EnumerateDirectories(directories[i]))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint))
                            throw new IOException($"源目录包含链接：{sub}");
                        directories.Add(sub);
                    }
                }
                foreach (var directory in directories)
                {
                    ct.ThrowIfCancellationRequested();
                    FileSystemLinkGuard.EnsureNoLinks(directory, requireExists: true);
                    var target = Path.Combine(request.Destination, Path.GetRelativePath(root, directory));
                    var metadata = _readDirectoryMetadata(directory);
                    ct.ThrowIfCancellationRequested();
                    sourceDirectoryMetadata.Add(Path.GetRelativePath(root, directory), metadata);
                    var existed = Directory.Exists(target);
                    if (!existed)
                        directoryMetadata.Add(new OperationAction(ActionKind.SetDirectoryMetadata, target, null, null, null, null, null, null,
                            System.Text.Json.JsonSerializer.Serialize(metadata), null, null));
                    actions.Add(new OperationAction(ActionKind.CreateDirectory, target, null, 0, null, null, null, null, null, null, null,
                        DirectoryExistedAtPlanning: existed));
                    var streamAction = await BuildDirectoryStreamActionAsync(directory, target, ct);
                    if (streamAction is not null) actions.Add(streamAction);
                }
            }
            var fileActionOffset = actions.Count;
            // 1. 逐文件复制（+校验）；删源与否决定动作类型
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var destination = request.Kind == MigrationKind.Folder ? entry.Destination
                    : ResolveConflict(entry.Destination, reservedDestinations, ct);
                if (request.Kind == MigrationKind.Folder && (File.Exists(destination) || Directory.Exists(destination)))
                    throw new MigrationPrecheckFailedException([$"准备期间目标出现同名项目，文件夹内部文件不能改名：{destination}；请重新预检"]);
                var kind = request.DeleteSourceAfterVerify
                    ? ActionKind.MoveFile
                    : ActionKind.CopyFile;

                actions.Add(new OperationAction(
                    kind,
                    entry.Source,
                    destination,
                    entry.SizeBytes,
                    entry.Sha256,
                    null, null, null, null, null, null,
                    StagingPath: destination + "." + Guid.NewGuid().ToString("N") + ".partial"));
            }

            actions.AddRange(directoryMetadata.AsEnumerable().Reverse());
            if (request.Kind == MigrationKind.Folder)
            {
                var sourceRoot = request.Sources[0];

                // 2. 删源模式：移除已清空的源目录树（锁定文件残留会导致失败回滚）
                if (request.DeleteSourceAfterVerify)
                {
                    actions.AddRange(actions.Where(action => action.Kind == ActionKind.CopyDirectoryStreams)
                        .Select(action => action with { Kind = ActionKind.RemoveVerifiedDirectoryStreams }).ToArray());
                    actions.Add(new OperationAction(
                        ActionKind.RemoveEmptyDirectoryTree,
                        sourceRoot,
                        null, null, null, null, null, System.Text.Json.JsonSerializer.Serialize(sourceDirectoryMetadata), null, null, null));
                }

                // 3. 联接必须在目录删除之后、全部复制成功之后
                if (request.CreateJunction)
                {
                    actions.Add(new OperationAction(
                        ActionKind.CreateJunction,
                        sourceRoot,
                        request.Destination,
                        null, null, null, null, null, null, null, null));
                }
            }

            var prepared = new OperationPlan(
                Guid.NewGuid(),
                "migration",
                "FR-MIGRATE-01",
                $"迁移 {entries.Count} 个文件到 {request.Destination}"
                    + (validation.Warnings.Count == 0 ? string.Empty : "；预检提示：" + string.Join("；", validation.Warnings.Take(3))
                        + (validation.Warnings.Count > 3 ? $"；另有 {validation.Warnings.Count - 3} 项提示" : string.Empty)),
                SafetyLevel.Medium,
                actions,
                PreviewRequired: true,
                UserConfirmed: false,
                // 源内容在目标处已有校验副本，回滚从目标搬回；
                // 避免为待腾空的源卷（通常空间紧张的 C 盘）生成等量回滚快照
                DestinationBackedRollback: true);
            ct.ThrowIfCancellationRequested();
            return (prepared, actions, fileActionOffset, sourceDirectoryMetadata.Keys.ToArray());
        }, ct);
        ct.ThrowIfCancellationRequested();

        var preview = await ctx.Trust.PreviewAsync(plan, ct);
        if (!preview.Confirmed)
        {
            return new OperationResult(plan.PlanId, false, TimeSpan.Zero, "用户取消预演", null, validation.Warnings);
        }

        // Bound disk reads: excessive parallelism can reduce throughput on HDDs.
        var hashes = new string?[entries.Count];
        var completedHashes = 0;
        var progressGate = new object();
        var hashFeedback = System.Diagnostics.Stopwatch.StartNew();
        var reportedReadFeedback = false;
        progress?.Report(new OperationProgress(plan.PlanId, OperationStage.Preparing, 0, entries.Count, "正在校验源文件，完成后开始搬家"));
        await Parallel.ForEachAsync(Enumerable.Range(0, entries.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
            async (i, token) =>
        {
            var entry = entries[i];
            lock (progressGate)
                if (hashFeedback.ElapsedMilliseconds >= 200)
                {
                    hashFeedback.Restart();
                    progress?.Report(new OperationProgress(plan.PlanId, OperationStage.Preparing,
                        completedHashes, entries.Count, $"正在校验：{entry.Source}"));
                }
            if (entry.Sha256 is not null)
            {
                hashes[i] = entry.Sha256;
                return;
            }
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream = new FileStream(entry.Source, FileMode.Open,
                FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var feedback = System.Diagnostics.Stopwatch.StartNew();
            using var tracked = new ProgressReadStream(stream, bytes =>
            {
                if (feedback.ElapsedMilliseconds < 200 && bytes != entry.SizeBytes) return;
                feedback.Restart();
                lock (progressGate)
                {
                    if (reportedReadFeedback && hashFeedback.ElapsedMilliseconds < 200) return;
                    reportedReadFeedback = true;
                    hashFeedback.Restart();
                    var percent = entry.SizeBytes <= 0 ? 100 : Math.Clamp(bytes * 100.0 / entry.SizeBytes, 0, 100);
                    progress?.Report(new OperationProgress(plan.PlanId, OperationStage.Preparing,
                        completedHashes, entries.Count, $"正在校验 {percent:F0}%（{bytes:N0}/{entry.SizeBytes:N0} 字节）：{entry.Source}"));
                }
            });
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                int read;
                while ((read = await tracked.ReadAsync(buffer.AsMemory(), token)) > 0)
                    sha.AppendData(buffer, 0, read);
                token.ThrowIfCancellationRequested();
                hashes[i] = Convert.ToHexString(sha.GetHashAndReset());
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            lock (progressGate)
            {
                completedHashes++;
                if (completedHashes == entries.Count || hashFeedback.ElapsedMilliseconds >= 200)
                {
                    hashFeedback.Restart();
                    progress?.Report(new OperationProgress(plan.PlanId, OperationStage.Preparing, completedHashes,
                        entries.Count, $"源文件校验完成 {completedHashes}/{entries.Count}"));
                }
            }
        });
        // Update the shared action list only after all workers have completed.
        for (var i = 0; i < entries.Count; i++)
        {
            actions[fileActionOffset + i] = actions[fileActionOffset + i] with { Sha256 = hashes[i] };
        }

        progress?.Report(new OperationProgress(plan.PlanId, OperationStage.Preparing, entries.Count, entries.Count, "正在复核空间与目标结构"));
        ct.ThrowIfCancellationRequested();
        var activityWarnings = new List<string>();
        var activityIssues = await CheckSourceActivityAsync(request, ct, activityWarnings);
        if (activityIssues.Count > 0) throw new MigrationPrecheckFailedException(activityIssues);
        try
        {
            var requiredNow = await Task.Run(() => MeasureRequiredBytes(entries, _allocationUnit(request.Destination), ct, request), ct);
            var availableNow = await Task.Run(() => _freeSpace(request.Destination), ct);
            if (requiredNow.Allocated > availableNow)
                throw new MigrationPrecheckFailedException(["准备期间源数据或目标可用空间已变化，当前空间不足，请重新预检"]);
            await Task.Run(() =>
            {
                FileSystemLinkGuard.EnsureNoLinks(request.Destination);
                if (File.Exists(request.Destination))
                    throw new MigrationPrecheckFailedException(["准备期间目标目录被文件占用，未提交搬家；请重新预检"]);
                foreach (var directory in actions.Where(action => action.Kind == ActionKind.CreateDirectory))
                {
                    ct.ThrowIfCancellationRequested();
                    FileSystemLinkGuard.EnsureNoLinks(directory.Target!);
                    if (File.Exists(directory.Target))
                        throw new MigrationPrecheckFailedException([$"准备期间目标子目录被文件占用：{directory.Target}；请重新预检"]);
                }
                foreach (var group in actions.Where(action => action.Kind is ActionKind.CopyFile or ActionKind.MoveFile)
                    .GroupBy(action => Path.GetDirectoryName(action.NewPath!)!, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    CheckDestinationDirectory(group.Key);
                    foreach (var action in group)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            // Reject every existing entry, including reparse points.
                            _ = File.GetAttributes(action.NewPath!);
                            throw new MigrationPrecheckFailedException([$"预演后目标位置已被占用，未提交搬家：{action.NewPath}；请重新预检"]);
                        }
                        catch (FileNotFoundException) { }
                        catch (DirectoryNotFoundException) { }
                    }
                    CheckDestinationDirectory(group.Key);
                }
                progress?.Report(new OperationProgress(plan.PlanId, OperationStage.Preparing, entries.Count, entries.Count, "正在复核源文件与目录"));
                ct.ThrowIfCancellationRequested();
                var currentDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var currentEntries = BuildEntries(request, ct, currentDirectories);
                var plannedFiles = entries.ToDictionary(entry => entry.Source, entry => entry.SizeBytes, StringComparer.OrdinalIgnoreCase);
                if (currentEntries.Count != plannedFiles.Count
                    || currentEntries.Any(entry => !plannedFiles.TryGetValue(entry.Source, out var size) || size != entry.SizeBytes)
                    || (request.Kind == MigrationKind.Folder && !currentDirectories.SetEquals(plannedDirectories)))
                    throw new MigrationPrecheckFailedException(["准备期间源文件或目录清单已变化，请重新预检后搬家"]);
                ct.ThrowIfCancellationRequested();
            }, ct);
            if (request.Kind == MigrationKind.Folder)
                await VerifyDirectoryStreamPlanAsync(request.Sources[0], plannedDirectories, actions, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            throw new MigrationPrecheckFailedException([$"准备后无法完整复核源数据和目标空间：{ex.Message}"]);
        }
        ct.ThrowIfCancellationRequested();
        if (await ContainsExcludedSourcesAsync(request, ct))
            throw new MigrationPrecheckFailedException(["准备期间源位置被加入排除范围，未提交搬家；请重新预检"]);
        progress?.Report(new OperationProgress(plan.PlanId, OperationStage.Preparing, entries.Count, entries.Count, "准备检查完成，等待执行"));
        ct.ThrowIfCancellationRequested();
        var confirmedPlan = plan with { UserConfirmed = true };
        var result = await ctx.OpQueue.EnqueueAsync(confirmedPlan, progress, ct);
        return result with { Warnings = (result.Warnings ?? Array.Empty<string>()).Concat(validation.Warnings).Concat(activityWarnings)
            .Where(warning => !string.IsNullOrWhiteSpace(warning)).Distinct(StringComparer.Ordinal).ToArray() };
    }

    // ---------------- 预检内部 ----------------

    private static void CheckDestinationDirectory(string path)
    {
        FileSystemLinkGuard.EnsureNoLinks(path);
        if (File.Exists(path)) throw new IOException($"目标父目录被文件占用：{path}");
    }

    private async Task<bool> ContainsExcludedSourcesAsync(MigrationRequest request, CancellationToken ct)
    {
        if (_ctx is null) return false;
        var excluded = await SysMgr.Core.Config.PathExclusionSettings.LoadAsync(_ctx.Config, ct);
        return request.Sources.Any(source => excluded.Any(path => FileUtilities.IsUnder(source, path)
            || (request.Kind == MigrationKind.Folder && FileUtilities.IsUnder(path, source))));
    }

    private static DirectoryMetadata ReadDirectoryMetadata(string directory)
    {
        var info = new DirectoryInfo(directory);
        var acl = FileSystemAclExtensions.GetAccessControl(info);
        return new DirectoryMetadata(info.CreationTimeUtc, info.LastWriteTimeUtc,
            acl.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access), acl.AreAccessRulesProtected);
    }

    private async Task<(List<MigratedFileEntry> Entries, MigrationValidation Validation)> InspectAsync(
        MigrationRequest request,
        CancellationToken ct)
    {
        var issues = new List<string>();
        var warnings = new List<string>();

        // 1. 构造条目
        List<MigratedFileEntry> entries;
        try
        {
            entries = await Task.Run(() => BuildEntries(request, ct), ct);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            entries = new List<MigratedFileEntry>();
            issues.Add(ex.Message);
            return (entries, new MigrationValidation(
                false, issues, warnings, 0, 0));
        }

        if (entries.Count == 0 && request.Kind != MigrationKind.Folder)
        {
            issues.Add("源位置不存在或为空");
        }

        issues.AddRange(await CheckSourceActivityAsync(request, ct, warnings));

        if (await ContainsExcludedSourcesAsync(request, ct))
            issues.Add("源位置包含排除路径，请调整选择或排除设置后重新预检");
        // 2. 系统关键路径检查
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (entries.Any(e => FileUtilities.IsUnder(e.Source, windows)))
        {
            issues.Add("源包含系统关键路径，禁止迁移");
        }

        // 3. 嵌套关系（仅文件夹）

        if (request.Kind == MigrationKind.Folder)
        {
            var sourceRoot = request.Sources[0];
            if (FileUtilities.IsUnder(request.Destination, sourceRoot)
                || FileUtilities.IsUnder(sourceRoot, request.Destination))
            {
                issues.Add("源与目标存在嵌套关系");
            }
        }

        // 4. 同卷警告
        var sourceDrive = entries.Count > 0 ? FileUtilities.GetDriveRoot(entries[0].Source) : null;
        var destinationDrive = FileUtilities.GetDriveRoot(request.Destination);
        if (sourceDrive is not null && destinationDrive is not null
            && sourceDrive.Equals(destinationDrive, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add("源与目标在同一卷，迁移不释放该盘空间");
        }

        // 5. 空间与冲突
        long required;
        long allocation;
        try
        {
            var budget = await Task.Run(() => MeasureRequiredBytes(entries, _allocationUnit(request.Destination), ct, request), ct);
            required = budget.Logical;
            allocation = budget.Allocated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            issues.Add($"无法完整确认源数据及目标分配空间：{ex.Message}");
            return (entries, new MigrationValidation(false, issues, warnings, 0, 0));
        }
        long available = 0;
        try
        {
            if (File.Exists(FileUtilities.Normalize(request.Destination)))
                throw new IOException("目标路径已被文件占用");
            available = await Task.Run(() => _freeSpace(request.Destination), ct);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            issues.Add($"目标位置不可用：{ex.Message}");
        }
        if (allocation > available)
        {
            issues.Add($"目标卷空间不足（按分配单元估算需要 {allocation:N0} 字节，可用 {available:N0} 字节）");
        }

        foreach (var entry in entries)
        {
            if (request.Kind == MigrationKind.Folder && (File.Exists(entry.Destination) || Directory.Exists(entry.Destination)))
            {
                issues.Add($"目标存在同名项目，文件夹搬家不能更改内部文件名：{entry.Destination}");
            }
            else if (File.Exists(entry.Destination) || Directory.Exists(entry.Destination))
            {
                warnings.Add($"{entry.Destination} 已存在，将改名避免覆盖");
            }
        }

        var validation = new MigrationValidation(
            issues.Count == 0,
            issues,
            warnings,
            required,
            available,
            allocation);
        return (entries, validation);
    }

    internal async Task VerifyDirectoryStreamPlanAsync(string sourceRoot, IEnumerable<string> relativeDirectories,
        IEnumerable<OperationAction> actions, CancellationToken ct)
    {
        var planned = actions.Where(action => action.Kind == ActionKind.CopyDirectoryStreams)
            .ToDictionary(action => Path.GetFullPath(action.Target!), action =>
                System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(action.OriginalValue!)!, StringComparer.OrdinalIgnoreCase);
        var copier = new SysMgr.Infra.DirectoryStreamCopy();
        foreach (var relative in relativeDirectories)
        {
            ct.ThrowIfCancellationRequested();
            var directory = Path.GetFullPath(Path.Combine(sourceRoot, relative));
            if (!await copier.MatchesAsync(directory, planned.GetValueOrDefault(directory) ?? new Dictionary<string, string>(), ct))
                throw new MigrationPrecheckFailedException([$"准备期间目录数据流集合或内容已变化，请重新预检：{directory}"]);
        }
        foreach (var action in actions.Where(action => action.Kind == ActionKind.CopyDirectoryStreams))
        {
            CheckDestinationDirectory(action.NewPath!);
            if (Directory.Exists(action.NewPath) && _fileStreams.Enumerate(action.NewPath!).Any(name => name != "::$DATA"))
                throw new MigrationPrecheckFailedException([$"目录流目标已有内容，请重新预检：{action.NewPath}"]);
        }
    }

    internal async Task<OperationAction?> BuildDirectoryStreamActionAsync(string source, string destination, CancellationToken ct)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        FileSystemLinkGuard.EnsureNoLinks(source, requireExists: true);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        foreach (var name in _fileStreams.Enumerate(source).Where(name => name != "::$DATA").Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            await using var stream = File.OpenRead(source + name);
            size = checked(size + stream.Length);
            hashes.Add(name, Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)));
        }
        ct.ThrowIfCancellationRequested();
        return hashes.Count == 0 ? null : new OperationAction(ActionKind.CopyDirectoryStreams, source, destination, size,
            null, null, null, System.Text.Json.JsonSerializer.Serialize(hashes), null, null, null);
    }

    internal (long Logical, long Allocated) MeasureDirectoryStreams(string root, long allocationUnit, CancellationToken ct)
    {
        if (allocationUnit <= 0) throw new IOException("目标卷分配单元无效");
        long logical = 0, allocated = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            FileSystemLinkGuard.EnsureNoLinks(directory, requireExists: true);
            foreach (var name in _fileStreams.Enumerate(directory).Where(name => name != "::$DATA").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(directory + name);
                logical = checked(logical + stream.Length);
                allocated = checked(allocated + checked((stream.Length / allocationUnit + (stream.Length % allocationUnit == 0 ? 0 : 1)) * allocationUnit));
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                ct.ThrowIfCancellationRequested();
                FileSystemLinkGuard.EnsureNoLinks(child, requireExists: true);
                pending.Push(child);
            }
        }
        return (logical, allocated);
    }

    internal (long Logical, long Allocated) MeasureRequiredBytes(IEnumerable<MigratedFileEntry> entries, long allocationUnit, CancellationToken ct,
        MigrationRequest? request = null)
    {
        if (allocationUnit <= 0) throw new IOException("目标卷分配单元无效");
        long total = 0;
        long allocated = 0;
        void Add(long bytes)
        {
            total = checked(total + bytes);
            var units = bytes / allocationUnit + (bytes % allocationUnit == 0 ? 0 : 1);
            allocated = checked(allocated + checked(units * allocationUnit));
        }
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var currentSize = new FileInfo(entry.Source).Length;
            if (currentSize != entry.SizeBytes)
                throw new IOException($"源文件大小已变化，请重新预检：{entry.Source}");
            Add(currentSize);
            foreach (var name in _fileStreams.Enumerate(entry.Source).Where(name => name != "::$DATA").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(entry.Source + name);
                Add(stream.Length);
            }
        }
        if (request is { Kind: MigrationKind.Folder })
        {
            var directories = MeasureDirectoryStreams(request.Sources[0], allocationUnit, ct);
            total = checked(total + directories.Logical);
            allocated = checked(allocated + directories.Allocated);
        }
        return (total, allocated);
    }

    internal static string NormalizeActivityComparisonPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var tail = path[4..];
            if (tail.Contains('/') || tail.Split('\\').Any(part => part.EndsWith('.') || part.EndsWith(' ')))
                throw new ArgumentException("扩展路径包含不能按普通路径比较的目录名称");
            if (tail.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + tail[4..];
            else if (tail.Length >= 3 && char.IsAsciiLetter(tail[0]) && tail[1] == ':' && tail[2] == '\\') path = tail;
            else throw new ArgumentException("无法按常规文件路径比较此设备位置");
        }
        else if (path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("无法按常规文件路径比较此设备位置");
        return Path.GetFullPath(path);
    }

    private Task<List<string>> CheckSourceActivityAsync(MigrationRequest request, CancellationToken ct, ICollection<string>? warnings = null)
    {
        if (request.Kind != MigrationKind.Folder || !request.DeleteSourceAfterVerify)
            return Task.FromResult(new List<string>());
        return Task.Run(async () =>
        {
            var issues = new List<string>();
            var unknownProcesses = 0;
            var unknownServices = 0;
            var unknownTasks = 0;
            string root;
            try { root = NormalizeActivityComparisonPath(FileUtilities.Normalize(request.Sources[0])).TrimEnd('\\', '/') + Path.DirectorySeparatorChar; }
            catch (ArgumentException error) { return [$"无法确认源目录的活动比较路径：{error.Message}；请使用常规目录路径重新预检"]; }
            (bool References, bool Complete) AnalyzeActivityPath(string? command, bool serviceCommand = false)
            {
                if (string.IsNullOrWhiteSpace(command)) return (false, false);
                var rawInside = command.TrimStart().TrimStart('"').StartsWith(root, StringComparison.OrdinalIgnoreCase);
                var path = command.Trim();
                if (path.StartsWith('"'))
                {
                    var closingQuote = path.IndexOf('"', 1);
                    if (closingQuote < 0) return (rawInside, false);
                    path = path[1..closingQuote];
                }
                else if (serviceCommand)
                {
                    // Preserve unquoted paths containing spaces; service image paths
                    // normally end at .exe, before optional command arguments.
                    var end = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                    if (end >= 0 && (end + 4 == path.Length || char.IsWhiteSpace(path[end + 4]))) path = path[..(end + 4)];
                }
                if (!Path.IsPathFullyQualified(path)) return (rawInside, false);
                try { return (FileUtilities.IsNormalizedPathUnder(NormalizeActivityComparisonPath(path), root.TrimEnd(Path.DirectorySeparatorChar)), true); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException) { return (rawInside, false); }
            }
            var phase = "进程";
            try
            {
                ct.ThrowIfCancellationRequested();
                if (_processes is not null)
                    foreach (var process in _processes.Enumerate())
                    {
                        ct.ThrowIfCancellationRequested();
                        var activity = AnalyzeActivityPath(process.ExecutablePath);
                        if (!activity.Complete) unknownProcesses++;
                        if (activity.References)
                            issues.Add($"请先退出源目录中的进程：{process.ProcessName}（PID {process.Id}）");
                    }
                ct.ThrowIfCancellationRequested();
                phase = "服务";
                if (_services is not null)
                    foreach (var service in _services.EnumerateServices())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (service.State == ServiceState.Stopped) continue;
                        var activity = AnalyzeActivityPath(service.PathName, serviceCommand: true);
                        if (!activity.Complete) unknownServices++;
                        if (activity.References)
                            issues.Add($"请先停止源目录关联的服务：{service.DisplayName}（{service.Name}）");
                    }
                ct.ThrowIfCancellationRequested();
                phase = "计划任务";
                if (_tasks is not null)
                    foreach (var task in await _tasks.EnumerateAsync(ct).ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!task.Enabled) continue;
                        var paths = task.ExecutablePaths is { Count: > 0 } ? task.ExecutablePaths : [task.ExecutablePath ?? ""];
                        var activities = paths.Select(path => AnalyzeActivityPath(path)).ToArray();
                        if (task.HasUnresolvedActions || activities.Any(activity => !activity.Complete)) unknownTasks++;
                        if (activities.Any(activity => activity.References) || AnalyzeActivityPath(task.ExecutablePath).References)
                            issues.Add($"请先暂停源目录关联的计划任务，搬家完成后再启用：{task.Path}");
                    }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or System.Security.SecurityException or System.Xml.XmlException)
            {
                ct.ThrowIfCancellationRequested();
                issues.Add($"无法完整读取{phase}信息，未通过搬家预检：{error.Message}；请检查权限或查询服务后重试");
            }
            if (unknownProcesses > 0) warnings?.Add($"运行检测不完整：{unknownProcesses} 个进程的可执行路径缺失或无法解析为完整路径，无法确认是否位于源目录；请关闭相关软件后核对");
            if (unknownServices > 0) warnings?.Add($"运行检测不完整：{unknownServices} 个未停止服务的程序路径缺失或无法解析为完整路径，无法确认是否关联源目录");
            if (unknownTasks > 0) warnings?.Add($"运行检测不完整：{unknownTasks} 个已启用任务含未解析动作或无法确认的完整程序路径，无法完整确认是否关联源目录");
            return issues;
        }, ct);
    }

    private List<MigratedFileEntry> BuildEntries(MigrationRequest request, CancellationToken ct, ISet<string>? sourceDirectories = null)
    {
        if (!Enum.IsDefined(request.Kind)) throw new ArgumentException("迁移类型无效");
        if (!Path.IsPathFullyQualified(request.Destination)) throw new ArgumentException("目标必须为绝对路径");
        if (MigrationPathPolicy.ContainsDirectoryLink(request.Destination))
            throw new ArgumentException("目标路径包含目录联接或符号链接，请选择实际目录");
        if (request.CreateJunction && (request.Kind != MigrationKind.Folder || !request.DeleteSourceAfterVerify))
            throw new ArgumentException("创建目录联接需要文件夹搬家并在校验后删除源目录");
        if (request.Kind == MigrationKind.Folder && request.Sources.Count != 1)
            throw new ArgumentException("文件夹搬家必须选择一个源目录");

        if (request.Sources.Count == 0)
        {
            throw new ArgumentException("迁移源为空");
        }

        foreach (var source in request.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source))
                throw new ArgumentException("源位置必须为绝对路径");
        }

        if (request.Kind == MigrationKind.File)
        {
            foreach (var source in request.Sources)
            {
                ct.ThrowIfCancellationRequested();
                if (MigrationPathPolicy.ContainsDirectoryLink(Path.GetDirectoryName(Path.GetFullPath(source))!))
                    throw new IOException($"源路径经过目录链接：{source}");
                if (!File.Exists(source)) throw new IOException($"源文件不存在：{source}");
                if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"源文件为链接，无法直接迁移：{source}");
            }
            return request.Sources
                .Select(FileUtilities.Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(source => new MigratedFileEntry(
                    source,
                    Path.Combine(
                        FileUtilities.Normalize(request.Destination),
                        Path.GetFileName(source)),
                    new FileInfo(source).Length,
                    null))
                .ToList();
        }

        if (MigrationPathPolicy.ContainsDirectoryLink(request.Sources[0]))
            throw new ArgumentException("源路径包含目录联接或符号链接，请选择实际目录");
        if (MigrationPathPolicy.IsProtectedSource(request.Sources[0]))
            throw new ArgumentException("不能将磁盘根目录或系统公共目录作为单个文件夹搬家");

        // Folder：保留相对目录结构，不跟随 reparse point
        var sourceRoot = FileUtilities.Normalize(request.Sources[0]);
        if (!Directory.Exists(sourceRoot))
        {
            throw new IOException($"源目录不存在：{sourceRoot}");
        }
        if (File.GetAttributes(sourceRoot).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("源目录是链接，请选择实际目录");
        var destinationRoot = FileUtilities.Normalize(request.Destination);
        var entries = new List<MigratedFileEntry>();
        var pending = new Stack<string>();
        pending.Push(sourceRoot);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
            sourceDirectories?.Add(Path.GetRelativePath(sourceRoot, dir));
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"源目录包含文件链接，尚不支持迁移：{file}");
                var rel = Path.GetRelativePath(sourceRoot, file);
                entries.Add(new MigratedFileEntry(
                    file,
                    Path.Combine(destinationRoot, rel),
                    new FileInfo(file).Length,
                    null));
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"源目录包含目录链接，尚不支持迁移：{sub}");
                else
                {
                    pending.Push(sub);
                }
            }
        }
        return entries;
    }

    internal static string ResolveConflict(string path, HashSet<string> reserved, CancellationToken ct,
        Func<string, bool>? exists = null)
    {
        exists ??= TargetExists;
        bool TryReserve(string candidate)
        {
            ct.ThrowIfCancellationRequested();
            if (reserved.Contains(candidate)) return false;
            var occupied = exists(candidate);
            ct.ThrowIfCancellationRequested();
            return !occupied && reserved.Add(candidate);
        }
        if (TryReserve(path)) return path;
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (TryReserve(candidate))
            {
                return candidate;
            }
        }
    }

    private static bool TargetExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
