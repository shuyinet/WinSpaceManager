using System.Text.Json;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.SystemAccess;

namespace SysMgr.Core.Rollback;

/// <summary>
/// 回滚引擎实现（TDD §2.1 / FR-ROLLBACK-01/02/03/04）。
/// 快照布局：<c>&lt;rollbackRoot&gt;/&lt;opId&gt;/</c> 下 meta.json（元数据）、manifest.json（捕获清单）、
/// files/（文件副本）、reg/（注册表树 JSON）。
/// V1 策略：可恢复项一律 Copy（注册表递归读为 JSON 重建）；不可恢复动作（Shred/KillProcess/
/// RunExternalUninstaller 等）走 PathRecordOnly 仅记录。VssShadow 策略在后续版本引入。
/// LRU 空间管理在批次 2（06-rollback.md）实现，V1 不自动清理快照。
/// </summary>
public sealed class FileRollbackEngine : IRollbackEngine
{
    private readonly string _rollbackRoot;
    private readonly IRegistry _registry;
    private readonly IKnownFolder? _knownFolder;
    private readonly ITaskQuery? _tasks;
    private readonly IFileStreams? _fileStreams;
    private readonly IDirectoryStreamCopy? _directoryStreamCopy;
    private readonly IVerifiedDirectoryStreamRestore? _directoryStreamRestore;
    private readonly Func<string, long> _availableBytes;
    private readonly Func<string, long>? _allocationUnit;
    private readonly IFileIdentity? _fileIdentity;
    private readonly IFileCopy? _fileCopy;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public FileRollbackEngine(string rollbackRoot, IRegistry registry)
        : this(rollbackRoot, registry, knownFolder: null)
    {
    }

    public FileRollbackEngine(
        string rollbackRoot,
        IRegistry registry,
        IKnownFolder? knownFolder,
        ITaskQuery? tasks = null, IFileStreams? fileStreams = null, IFileIdentity? fileIdentity = null, IFileCopy? fileCopy = null,
        IDirectoryStreamCopy? directoryStreamCopy = null, Func<string, long>? availableBytes = null,
        Func<string, long>? allocationUnit = null)
    {
        if (directoryStreamCopy is not null && fileStreams is null)
            throw new ArgumentException("启用目录数据流复制必须提供数据流查询能力", nameof(fileStreams));
        _rollbackRoot = rollbackRoot ?? throw new ArgumentNullException(nameof(rollbackRoot));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _knownFolder = knownFolder;
        _tasks = tasks;
        _fileStreams = fileStreams;
        _directoryStreamCopy = directoryStreamCopy;
        _directoryStreamRestore = directoryStreamCopy as IVerifiedDirectoryStreamRestore;
        _availableBytes = availableBytes ?? (path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace);
        _allocationUnit = allocationUnit;
        _fileIdentity = fileIdentity;
        _fileCopy = fileCopy;
    }

    /// <inheritdoc />
    public async Task<SnapshotHandle> CreateSnapshotAsync(OperationPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ct.ThrowIfCancellationRequested();

        var snapshotDir = Path.Combine(_rollbackRoot, plan.PlanId.ToString("N"));
        Directory.CreateDirectory(_rollbackRoot);
        // Serialize cooperating engine instances before checking or creating this snapshot.
        using var reservation = new FileStream(snapshotDir + ".snapshot.lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Directory.Exists(snapshotDir)) throw new IOException("操作快照已存在，拒绝覆盖恢复记录");
        Directory.CreateDirectory(snapshotDir);

        var manifest = new SnapshotManifest
        {
            CreatedAt = DateTimeOffset.Now,
            ModuleId = plan.ModuleId,
            FrId = plan.FrId,
            Description = plan.Description,
            Actions = new List<ActionCapture>()
        };

        try
        {
            for (var i = 0; i < plan.Actions.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var action = plan.Actions[i];
                var capture = await CaptureAsync(
                    i, action, snapshotDir, plan.DestinationBackedRollback, ct);
                manifest.Actions.Add(capture);
            }

            manifest.TotalSizeBytes = manifest.Actions.Sum(a => a.SizeBytes);
            manifest.Status = SnapshotStatus.Active;
            await WriteJsonAsync(Path.Combine(snapshotDir, "manifest.json"), manifest, ct);
        }
        catch
        {
            // 快照失败（如磁盘空间不足）时清理半成品，避免残留文件继续占用磁盘
            TryDeleteDirectory(snapshotDir);
            throw;
        }

        var strategy = manifest.Actions.Any(a => a.Restorable)
            ? RollbackStrategy.Copy
            : RollbackStrategy.PathRecordOnly;

        return new SnapshotHandle(plan.PlanId, snapshotDir, strategy,
            manifest.Actions.Where(IsUnbackedStep).Select(action => action.ActionIndex).ToArray());
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // 清理残留失败不应覆盖原始异常
        }
    }

    /// <inheritdoc />
    public async Task CommitAsync(SnapshotHandle handle, CancellationToken ct)
    {
        var manifest = await LoadManifestAsync(handle, ct);
        manifest.Status = SnapshotStatus.Committed;
        await WriteJsonAsync(Path.Combine(handle.SnapshotDir, "manifest.json"), manifest, ct);
    }

    public async Task RecordActionCompletedAsync(SnapshotHandle handle, int actionIndex, OperationAction action, CancellationToken ct)
    {
        if (action.Kind != ActionKind.CopyFile && action.Kind != ActionKind.RedirectKnownFolder
            && !(action.Kind is (ActionKind.CreateDirectory or ActionKind.CopyDirectoryStreams) && _fileIdentity is not null)) return;
        ArgumentOutOfRangeException.ThrowIfNegative(actionIndex);
        var target = action.Kind is (ActionKind.CopyFile or ActionKind.CopyDirectoryStreams) ? action.NewPath
            : action.Kind == ActionKind.RedirectKnownFolder ? action.NewValue : action.Target;
        await WriteJsonAsync(Path.Combine(handle.SnapshotDir, "completed", actionIndex + ".json"),
            new ActionCompletion(actionIndex, action.Kind.ToString(), target,
                target is null || action.Kind == ActionKind.RedirectKnownFolder ? null : _fileIdentity?.GetIdentity(target)), ct);
    }

    /// <inheritdoc />
    public Task<RollbackResult> RollbackAsync(Guid opId, CancellationToken ct) => RollbackAsync(opId, null, ct);

    public async Task<RollbackResult> RollbackAsync(Guid opId, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var snapshotDir = Path.Combine(_rollbackRoot, opId.ToString("N"));
        var manifestPath = Path.Combine(snapshotDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return new RollbackResult(false, null, ["未找到对应快照，无法回滚"]);
        }

        SnapshotManifest manifest;
        try
        {
            manifest = await ReadJsonAsync<SnapshotManifest>(manifestPath, ct);
            ValidateManifest(manifest, Path.GetDirectoryName(manifestPath)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new RollbackResult(false, null, [$"快照无法读取，未执行恢复：{manifestPath}；{ex.Message}"]);
        }
        var conflicts = new List<string>();
        var recoveryProgress = new RecoveryProgress(opId, progress);
        recoveryProgress.Report("正在复核恢复副本…", 0, manifest.Actions.Count, force: true);
        await PreflightActiveJunctionsAsync(manifest.Actions, snapshotDir, conflicts, recoveryProgress, ct);
        var preflightPassed = conflicts.Count == 0;
        // Existing directories acquire ownership only from a matching persisted recovery receipt.
        var recreatedDirectories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pendingStreamSources = manifest.Actions.Where(action => action.Kind == nameof(ActionKind.RemoveVerifiedDirectoryStreams)
                && action.RestoreFromPath is not null)
            .GroupBy(action => Path.TrimEndingDirectorySeparator(Path.GetFullPath(action.RestoreFromPath!)), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        // 倒序恢复（后执行的动作先恢复）
        for (var i = manifest.Actions.Count - 1; preflightPassed && i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var capture = manifest.Actions[i];
            recoveryProgress.Report($"正在恢复 {manifest.Actions.Count - i}/{manifest.Actions.Count}：{capture.OriginalPath ?? "操作设置"}",
                manifest.Actions.Count - 1 - i, manifest.Actions.Count);
            if (capture.Kind == nameof(ActionKind.CopyDirectoryStreams) && capture.OriginalPath is not null
                && pendingStreamSources.ContainsKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(capture.OriginalPath))))
            {
                conflicts.Add($"源目录流尚未确认恢复，保留目标副本：{capture.OriginalPath}");
                continue;
            }
            var previousConflictCount = conflicts.Count;
            try
            {
                await RestoreCaptureAsync(capture, snapshotDir, conflicts, recreatedDirectories, recoveryProgress, ct);
                if (capture.Kind == nameof(ActionKind.RemoveVerifiedDirectoryStreams) && capture.Restorable
                    && capture.RestoreFromPath is not null && conflicts.Count == previousConflictCount)
                {
                    var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(capture.RestoreFromPath));
                    if (--pendingStreamSources[destination] == 0) pendingStreamSources.Remove(destination);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                conflicts.Add($"恢复失败：{capture.OriginalPath}；{ex.Message}");
            }
        }

        if (conflicts.Count == 0)
        {
            foreach (var capture in manifest.Actions.Where(action => action.DirectoryMetadata is not null && action.OriginalPath is not null
                && !(action.IsDirectory && action.StoredPath is not null)))
                foreach (var pair in capture.DirectoryMetadata!.OrderByDescending(pair => pair.Key == "." ? -1 : pair.Key.Length))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        ApplyDirectoryMetadata(Path.Combine(capture.OriginalPath!, pair.Key), pair.Value);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { conflicts.Add($"目录信息恢复失败：{capture.OriginalPath}；{ex.Message}"); }
                }
        }
        manifest.Status = conflicts.Count > 0
            ? SnapshotStatus.FailedNeedsManual
            : manifest.Actions.Any(IsUnbackedStep)
                ? SnapshotStatus.RolledBackWithLimitations : SnapshotStatus.RolledBack;
        try { await WriteJsonAsync(manifestPath, manifest, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            conflicts.Add($"恢复步骤已执行，但历史状态写入失败，请核对文件后再决定是否重试：{manifestPath}；{ex.Message}");
        }

        string? reportPath = null;
        if (conflicts.Count > 0)
        {
            var candidate = Path.Combine(snapshotDir, $"rollback_failed_{DateTimeOffset.Now:yyyyMMddHHmmss}_{Guid.NewGuid():N}.txt");
            try
            {
                FileSystemLinkGuard.EnsureNoLinks(candidate);
                await using var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                    4096, FileOptions.Asynchronous);
                await using var writer = new StreamWriter(stream);
                foreach (var conflict in conflicts) await writer.WriteLineAsync(conflict.AsMemory(), ct);
                await writer.FlushAsync(ct);
                reportPath = candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reportPath = null;
                conflicts.Add($"恢复报告未能完整保存，请保留以上详情：{candidate}；{ex.Message}");
            }
        }

        recoveryProgress.Complete(conflicts.Count == 0 ? "恢复完成" : $"恢复未完成：{conflicts.Count} 项冲突", manifest.Actions.Count);
        return new RollbackResult(
            conflicts.Count == 0,
            reportPath,
            conflicts);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RollbackEntry> EnumerateHistoryAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!Directory.Exists(_rollbackRoot))
        {
            yield break;
        }

        foreach (var dir in Directory.EnumerateDirectories(_rollbackRoot))
        {
            ct.ThrowIfCancellationRequested();
            var manifestPath = Path.Combine(dir, "manifest.json");
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var opId)) continue;
            RollbackEntry entry;
            try
            {
                var manifest = await ReadJsonAsync<SnapshotManifest>(manifestPath, ct);
                ValidateManifest(manifest, Path.GetDirectoryName(manifestPath)!);
                entry = new RollbackEntry(opId, manifest.CreatedAt, manifest.ModuleId, manifest.FrId,
                    manifest.Description, manifest.Actions.Any(a => a.Restorable) ? RollbackStrategy.Copy : RollbackStrategy.PathRecordOnly,
                    manifest.TotalSizeBytes, manifest.Status);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                entry = new RollbackEntry(opId, DateTimeOffset.MinValue, "恢复记录", null,
                    $"快照无法读取，需人工检查：{manifestPath}；{ex.Message}",
                    RollbackStrategy.PathRecordOnly, 0, SnapshotStatus.FailedNeedsManual);
            }
            yield return entry;
        }
    }

    private static bool IsUnbackedStep(ActionCapture action)
        => !action.Restorable && action.Kind is not (nameof(ActionKind.SetDirectoryMetadata) or nameof(ActionKind.CreateDirectory));

    private async Task<ActionCapture> CaptureAsync(
        int actionIndex,
        OperationAction action,
        string snapshotDir,
        bool destinationBacked,
        CancellationToken ct)
    {
        if (action.StagingPath is not null && (File.Exists(action.StagingPath) || Directory.Exists(action.StagingPath)))
            throw new IOException($"迁移暂存位置已被占用，未开始操作：{action.StagingPath}");
        var capture = new ActionCapture
        {
            ActionIndex = actionIndex,
            Kind = action.Kind.ToString(),
            StagingPath = action.StagingPath,
            StagingDestination = action.NewPath,
            Restorable = false,
            SizeBytes = 0
        };

        switch (action.Kind)
        {
            case ActionKind.MoveFile when destinationBacked:
                // 搬家类操作：源内容在目标处已有校验通过的副本，
                // 回滚直接从目标搬回，绝不在源卷（通常是待腾空的 C 盘）再复制一份等量数据
                CaptureMoveByDestination(action, capture);
                break;

            case ActionKind.RemoveEmptyDirectoryTree:
            case ActionKind.DeleteFile when destinationBacked:
                if (Directory.Exists(action.Target))
                {
                    CapturePathOnly(action, capture);
                }
                else
                {
                    await CaptureFileAsync(action, capture, snapshotDir, ct);
                }
                break;

            case ActionKind.DeleteFile:
            case ActionKind.MoveFile:
                await CaptureFileAsync(action, capture, snapshotDir, ct);
                break;

            case ActionKind.CreateJunction:
                capture.OriginalPath = action.Target;
                capture.ExpectedLinkTarget = action.NewPath;
                capture.Restorable = action.Target is not null && action.NewPath is not null;
                break;

            case ActionKind.CopyFile:
                capture.OriginalPath = action.NewPath;
                capture.SourceSha256 = action.Sha256;

                capture.Restorable = action.NewPath is not null && !PathExists(action.NewPath)
                    && !string.IsNullOrWhiteSpace(action.Sha256);
                break;

            case ActionKind.CreateDirectory:
                capture.OriginalPath = action.Target;
                capture.Restorable = action.Target is not null && !Directory.Exists(action.Target) && !File.Exists(action.Target);
                if (action.Target is not null && Directory.Exists(action.Target))
                {
                    EnsureNoPathLinks(action.Target);
                    capture.ExistingFiles = [];
                    capture.ExistingDirectories = [];
                    foreach (var entry in new DirectoryInfo(action.Target).EnumerateFileSystemInfos())
                    {
                        ct.ThrowIfCancellationRequested();
                        (entry.Attributes.HasFlag(FileAttributes.Directory) ? capture.ExistingDirectories : capture.ExistingFiles).Add(entry.Name);
                    }
                    capture.OriginalDirectoryIdentity = _fileIdentity?.GetIdentity(action.Target);
                    capture.ExistingDirectoryStreams = _fileStreams?.Enumerate(action.Target).Where(name => name != "::$DATA").ToList();
                }
                break;

            case ActionKind.DeleteRegistry:
                await CaptureRegistryTreeAsync(action, capture, snapshotDir, ct);
                break;

            case ActionKind.SetRegistry:
                CaptureRegistryValue(action, capture);
                break;

            case ActionKind.RedirectKnownFolder:
                CaptureKnownFolderRedirect(action, capture);
                break;

            case ActionKind.SetStartupEnabled:
                CaptureStartupToggle(action, capture);
                break;

            case ActionKind.SetScheduledTaskEnabled:
                CaptureScheduledTaskToggle(action, capture);
                break;

            case ActionKind.CopyDirectoryStreams:
                if (_fileIdentity is not null && _fileStreams is not null && action.OriginalValue is not null && action.NewPath is not null)
                {
                    FileSystemLinkGuard.EnsureNoLinks(action.NewPath);
                    if (Directory.Exists(action.NewPath) && _fileStreams.Enumerate(action.NewPath).Any(name => name != "::$DATA"))
                        throw new IOException("目录流目标已有内容，未建立撤回记录");
                    capture.OriginalPath = action.NewPath;
                    capture.AlternateStreamHashes = await CaptureStreamHashesAsync(action.Target, ct);
                    capture.Restorable = true;
                }
                break;

            case ActionKind.RemoveVerifiedDirectoryStreams:
                if (_directoryStreamRestore is not null && _fileIdentity is not null && _fileStreams is not null
                    && action.Target is not null && action.NewPath is not null && action.OriginalValue is not null)
                {
                    EnsureNoPathLinks(action.Target);
                    capture.OriginalPath = action.Target;
                    capture.RestoreFromPath = action.NewPath;
                    capture.AlternateStreamHashes = await CaptureStreamHashesAsync(action.Target, ct);
                    capture.OriginalDirectoryIdentity = _fileIdentity.GetIdentity(action.Target);
                    capture.Restorable = capture.OriginalDirectoryIdentity is not null;
                }
                break;

            case ActionKind.StopService:
            case ActionKind.DisableService:
            case ActionKind.DisableStartup:
            case ActionKind.DeleteScheduledTask:
            case ActionKind.KillProcess:
            case ActionKind.RunExternalUninstaller:
            case ActionKind.SetDirectoryMetadata:
            case ActionKind.Shred:
            case ActionKind.Purge:
                // 不可逆或无状态可恢复，仅记录（垃圾清理不复制文件，避免占用等量磁盘空间）
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }

        if (action.Kind == ActionKind.MoveFile && destinationBacked && string.IsNullOrWhiteSpace(capture.SourceSha256)
            && action.Target is not null)
        {
            await using var source = File.OpenRead(action.Target);
            capture.SourceSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(source, ct));
        }
        if (action.Kind is ActionKind.CopyFile or ActionKind.MoveFile)
            capture.AlternateStreamHashes = await CaptureStreamHashesAsync(action.Target, ct);
        return capture;
    }

    private void CapturePathOnly(OperationAction action, ActionCapture capture)
    {
        var path = action.Target;
        if (path is null || !PathExists(path))
        {
            return;
        }

        // 只记录路径：目录内容由同批 MoveFile 记录负责恢复，回滚时仅重建空目录
        if (action.Kind == ActionKind.RemoveEmptyDirectoryTree && action.OriginalValue is not null)
            capture.DirectoryMetadata = JsonSerializer.Deserialize<Dictionary<string, DirectoryMetadata>>(action.OriginalValue);
        capture.OriginalPath = path;
        capture.IsDirectory = Directory.Exists(path);
        if (capture.IsDirectory)
        {
            capture.RelativeDirectories = new List<string>();
            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.Count > 0)
            {
                foreach (var sub in Directory.EnumerateDirectories(pending.Pop()))
                {
                    if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint)) continue;
                    capture.RelativeDirectories.Add(Path.GetRelativePath(path, sub));
                    pending.Push(sub);
                }
            }
        }
        capture.SizeBytes = 0;
        capture.Restorable = true;
    }

    private async Task<Dictionary<string, string>?> CaptureStreamHashesAsync(string? path, CancellationToken ct)
    {
        if (_fileStreams is null || path is null) return null;
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = _fileStreams.Enumerate(path);
        ct.ThrowIfCancellationRequested();
        foreach (var name in names.Where(name => name != "::$DATA"))
        {
            ct.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path + name);
            hashes.Add(name, Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct)));
        }
        return hashes;
    }

    private async Task<bool> StreamsMatchAsync(ActionCapture capture, string path, CancellationToken ct)
    {
        if (capture.AlternateStreamHashes is null) return true;
        if (_fileStreams is null) throw new IOException("恢复需要文件数据流查询能力");
        var actual = (await CaptureStreamHashesAsync(path, ct))!;
        return actual.Count == capture.AlternateStreamHashes.Count
            && capture.AlternateStreamHashes.All(pair => actual.TryGetValue(pair.Key, out var hash)
                && string.Equals(hash, pair.Value, StringComparison.OrdinalIgnoreCase));
    }
    private void CaptureMoveByDestination(OperationAction action, ActionCapture capture)
    {
        if (action.Target is null || action.NewPath is null)
        {
            return;
        }

        // 源内容已在目标副本中（复制时已做 SHA-256 校验），回滚从目标搬回即可
        capture.OriginalPath = action.Target;
        capture.RestoreFromPath = action.NewPath;
        capture.SourceSha256 = action.Sha256;

        capture.SizeBytes = 0;
        capture.Restorable = true;
    }

    private async Task CaptureFileAsync(OperationAction action, ActionCapture capture, string snapshotDir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = action.Target;
        if (source is null || !PathExists(source))
        {
            // 源已不存在，无可恢复内容（操作本身对它无影响）
            return;
        }

        EnsureNoPathLinks(source);
        var isDirectory = Directory.Exists(source);
        var storeDir = Path.Combine(snapshotDir, "files", capture.ActionIndex.ToString());
        Directory.CreateDirectory(storeDir);

        long size;
        string leafName;
        if (isDirectory)
        {
            if (_directoryStreamCopy is not null)
            {
                var required = DirSize(source, ct, _allocationUnit?.Invoke(storeDir) ?? 1);
                var available = _availableBytes(storeDir);
                if (available < required)
                    throw new IOException($"目录备份空间不足（含数据流估算 {required:N0} 字节，可用 {available:N0} 字节）");
            }
            leafName = new DirectoryInfo(source).Name;
            capture.DirectoryMetadata = new Dictionary<string, DirectoryMetadata>(StringComparer.OrdinalIgnoreCase);
            await CopyDirectoryAsync(source, Path.Combine(storeDir, leafName), ct, metadata: capture.DirectoryMetadata, metadataRoot: source);
            size = DirSize(Path.Combine(storeDir, leafName), ct);
            if (_directoryStreamCopy is not null)
                capture.DirectoryStreamHashes = await CaptureDirectoryStreamHashesAsync(Path.Combine(storeDir, leafName), ct);
        }
        else
        {
            leafName = Path.GetFileName(source);
            Directory.CreateDirectory(Path.Combine(storeDir));
            File.Copy(source, Path.Combine(storeDir, leafName), overwrite: true);
            size = new FileInfo(source).Length;
        }

        capture.OriginalPath = source;
        capture.StoredPath = Path.Combine("files", capture.ActionIndex.ToString(), leafName);
        capture.IsDirectory = isDirectory;
        capture.SizeBytes = size;
        capture.Restorable = true;
    }

    private async Task CaptureRegistryTreeAsync(
        OperationAction action,
        ActionCapture capture,
        string snapshotDir,
        CancellationToken ct)
    {
        if (action.Key is null || !_registry.KeyExists(action.Key))
        {
            return;
        }

        var tree = ReadRegistryNode(action.Key);
        var regDir = Path.Combine(snapshotDir, "reg");
        Directory.CreateDirectory(regDir);
        var fileName = capture.ActionIndex + ".json";
        await WriteJsonAsync(Path.Combine(regDir, fileName), tree, ct);

        capture.OriginalPath = action.Key;
        capture.ValueName = action.ValueName;
        capture.StoredPath = Path.Combine("reg", fileName);
        capture.SizeBytes = new FileInfo(Path.Combine(regDir, fileName)).Length;
        capture.Restorable = true;
    }

    private void CaptureRegistryValue(OperationAction action, ActionCapture capture)
    {
        if (action.Key is null)
        {
            return;
        }

        capture.OriginalPath = action.Key;
        capture.ValueName = action.ValueName;
        capture.OriginalValue = _registry.GetValue(action.Key, action.ValueName);
        capture.Restorable = true;
    }

    private void CaptureKnownFolderRedirect(OperationAction action, ActionCapture capture)
    {
        // Key=Known Folder ID GUID；OriginalValue 由模块在改写前填入当前路径
        if (action.Key is null)
        {
            return;
        }

        capture.OriginalPath = action.Key;
        capture.OriginalValue = action.OriginalValue;
        capture.ExpectedKnownFolderPath = action.NewValue;
        capture.Restorable = true;
    }

    private void CaptureStartupToggle(OperationAction action, ActionCapture capture)
    {
        // Key=StartupApproved 键路径；OriginalValue 由模块预填原 REG_BINARY 十六进制（null=原本无记录）
        if (action.Key is null)
        {
            return;
        }

        capture.OriginalPath = action.Key;
        capture.ValueName = action.ValueName;
        capture.OriginalValue = action.OriginalValue;
        capture.Restorable = true;
    }

    private void CaptureScheduledTaskToggle(OperationAction action, ActionCapture capture)
    {
        // TaskPath=任务路径；OriginalValue 由模块预填原启用状态（"true"/"false"）
        if (action.TaskPath is null)
        {
            return;
        }

        capture.OriginalPath = action.TaskPath;
        capture.OriginalValue = action.OriginalValue;
        capture.Restorable = true;
    }

    private RegistryNodeDto ReadRegistryNode(string keyPath)
    {
        var node = new RegistryNodeDto
        {
            Name = keyPath,
            Values = _registry
                .EnumerateValues(keyPath)
                .Select(v => new RegistryValueDto(v.Name, v.Data))
                .ToList(),
            SubKeys = new List<RegistryNodeDto>()
        };
        foreach (var subName in _registry.EnumerateSubKeyNames(keyPath))
        {
            node.SubKeys.Add(ReadRegistryNode(Path.Combine(keyPath, subName)));
        }
        return node;
    }

    private async Task PreflightActiveJunctionsAsync(IReadOnlyList<ActionCapture> captures, string snapshotDir, List<string> conflicts,
        RecoveryProgress progress, CancellationToken ct)
    {
        static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        static bool Under(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var budgets = new Dictionary<string, (string Path, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in captures.Where(action => action.Kind == nameof(ActionKind.CreateJunction)
                     && action.OriginalPath is not null && action.ExpectedLinkTarget is not null))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var directory = new DirectoryInfo(link.OriginalPath!);
                if (directory.LinkTarget is not { } actualTarget) continue;
                var source = Normalize(link.OriginalPath!);
                var target = Normalize(link.ExpectedLinkTarget!);
                var moves = captures.Where(action => action.Kind == nameof(ActionKind.MoveFile) && action.OriginalPath is not null
                    && Under(Normalize(action.OriginalPath), source)).ToArray();
                var flows = captures.Where(action => action.Kind == nameof(ActionKind.RemoveVerifiedDirectoryStreams)
                    && action.OriginalPath is not null && Under(Normalize(action.OriginalPath), source)).ToArray();
                var tree = captures.FirstOrDefault(action => action.Kind == nameof(ActionKind.RemoveEmptyDirectoryTree)
                    && action.OriginalPath is not null && Normalize(action.OriginalPath).Equals(source, StringComparison.OrdinalIgnoreCase));
                if (moves.Length == 0 && flows.Length == 0 && tree is null) continue;
                if (!Normalize(actualTarget).Equals(target, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("原路径联接目标已变化");
                FileSystemLinkGuard.EnsureNoLinks(Path.GetDirectoryName(source)!);
                EnsureNoPathLinks(target);
                var expectedFiles = moves.ToDictionary(action => Normalize(action.RestoreFromPath
                    ?? throw new IOException("缺少文件恢复副本位置")), StringComparer.OrdinalIgnoreCase);
                var expectedFlows = flows.ToDictionary(action => Normalize(action.RestoreFromPath
                    ?? throw new IOException("缺少目录流恢复副本位置")), StringComparer.OrdinalIgnoreCase);
                var expectedDirectories = tree is null ? null : (tree.RelativeDirectories ?? [])
                    .Select(relative => Normalize(Path.Combine(target, relative))).Append(target).ToHashSet(StringComparer.OrdinalIgnoreCase);
                // Query the original parent, outside the active junction, to identify the recovery volume.
                var sourceParent = Path.GetDirectoryName(source)!;
                var sourceVolume = _fileIdentity?.GetVolumeRoot(sourceParent);
                var unit = _allocationUnit?.Invoke(sourceParent) ?? 1;
                long required = 0;
                foreach (var file in expectedFiles.Keys)
                {
                    ct.ThrowIfCancellationRequested();
                    EnsureNoPathLinks(file);
                    var targetVolume = _fileIdentity?.GetVolumeRoot(file);
                    if (sourceVolume is not null && targetVolume is not null
                        && string.Equals(sourceVolume, targetVolume, StringComparison.OrdinalIgnoreCase)) continue;
                    required = checked(required + RecoveryFileSize(file, unit, ct));
                }
                foreach (var flow in expectedFlows.Keys)
                {
                    ct.ThrowIfCancellationRequested();
                    EnsureNoPathLinks(flow);
                    required = checked(required + RecoveryStreamSize(flow, unit, ct));
                }
                var budgetKey = sourceVolume ?? "path:" + Normalize(Path.GetPathRoot(sourceParent)!);
                var combined = checked((budgets.TryGetValue(budgetKey, out var prior) ? prior.Bytes : 0) + required);
                budgets[budgetKey] = (sourceParent, combined);
                var available = _availableBytes(sourceParent);
                if (available < combined)
                    throw new IOException($"恢复空间不足（含数据流估算 {combined:N0} 字节，可用 {available:N0} 字节）：{sourceParent}");
                var foundFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var foundDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var existingTargets = captures.Where(action => action.Kind == nameof(ActionKind.CreateDirectory)
                    && action.OriginalPath is not null)
                    .ToDictionary(action => Normalize(action.OriginalPath!), StringComparer.OrdinalIgnoreCase);
                foreach (var current in expectedDirectories is null ? EnumerateOrdinaryDirectories(target, ct) : expectedDirectories)
                {
                    ct.ThrowIfCancellationRequested();
                    EnsureNoPathLinks(current);
                    foundDirectories.Add(Normalize(current));
                    existingTargets.TryGetValue(Normalize(current), out var existing);
                    var retainedFiles = existing?.ExistingFiles?.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var retainedDirectories = existing?.ExistingDirectories?.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var retainedStreams = existing?.ExistingDirectoryStreams?.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (existing?.ExistingFiles is not null && _fileIdentity is not null && (existing.OriginalDirectoryIdentity is null
                        || existing.OriginalDirectoryIdentity != _fileIdentity.GetIdentity(current)))
                        throw new IOException($"原有目标目录身份已变化：{current}");
                    if (existing is { Restorable: true } && _fileIdentity is not null)
                    {
                        var receiptPath = Path.Combine(snapshotDir, "completed", existing.ActionIndex + ".json");
                        if (!File.Exists(receiptPath)) throw new IOException($"目标目录缺少创建完成记录：{current}");
                        var receipt = await ReadJsonAsync<ActionCompletion>(receiptPath, ct);
                        if (receipt.ActionIndex != existing.ActionIndex || receipt.Kind != existing.Kind || receipt.Target is null
                            || !Normalize(receipt.Target).Equals(Normalize(current), StringComparison.OrdinalIgnoreCase)
                            || receipt.FileIdentity is null || receipt.FileIdentity != _fileIdentity.GetIdentity(current))
                            throw new IOException($"新建目标目录身份已变化：{current}");
                    }
                    if (expectedDirectories is not null)
                        foreach (var child in Directory.EnumerateDirectories(current))
                            if (!expectedDirectories.Contains(Normalize(child))
                                && retainedDirectories?.Contains(Path.GetFileName(child)) != true)
                                throw new IOException($"目标出现新增目录：{child}");
                    if (expectedFlows.TryGetValue(Normalize(current), out var flow))
                    {
                        if (!await StreamsMatchAsync(flow, current, ct)) throw new IOException($"目标目录流已变化：{current}");
                    }
                    else if (_fileStreams is not null && _fileStreams.Enumerate(current).Any(name => name != "::$DATA"
                        && retainedStreams?.Contains(name) != true))
                        throw new IOException($"目标出现新增目录流：{current}");
                    foreach (var file in Directory.EnumerateFiles(current))
                    {
                        if (!expectedFiles.TryGetValue(Normalize(file), out var capture))
                        {
                            if (retainedFiles?.Contains(Path.GetFileName(file)) == true) continue;
                            throw new IOException($"目标出现新增文件：{file}");
                        }
                        EnsureNoPathLinks(file);
                        if (string.IsNullOrWhiteSpace(capture.SourceSha256)) throw new IOException($"缺少原文件摘要：{file}");
                        await using var input = File.OpenRead(file);
                        var hash = await HashRecoveryFileAsync(input, file, foundFiles.Count, expectedFiles.Count, progress, ct);
                        if (!string.Equals(hash, capture.SourceSha256, StringComparison.OrdinalIgnoreCase)
                            || !await StreamsMatchAsync(capture, file, ct))
                            throw new IOException($"目标文件内容或备用流已变化：{file}");
                        foundFiles.Add(Normalize(file));
                    }
                }
                if (!foundFiles.SetEquals(expectedFiles.Keys)) throw new IOException("部分目标文件已不存在");
                if (expectedDirectories is not null && !foundDirectories.SetEquals(expectedDirectories))
                    throw new IOException("部分目标目录已不存在");
                if (expectedFlows.Keys.Any(path => !foundDirectories.Contains(path)))
                    throw new IOException("部分目标目录流副本已不存在");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException or OverflowException)
            { conflicts.Add($"联接恢复预检失败，保留原路径与目标：{link.OriginalPath}；{error.Message}"); }
        }
        foreach (var budget in budgets.Values)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var available = _availableBytes(budget.Path);
                if (available < budget.Bytes)
                    conflicts.Add($"联接恢复预检结束时空间不足，保留原路径与目标：{budget.Path}；估算 {budget.Bytes:N0} 字节，可用 {available:N0} 字节");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { conflicts.Add($"无法复核恢复空间，保留原路径与目标：{budget.Path}；{error.Message}"); }
        }
    }

    private static async Task<string> HashRecoveryFileAsync(Stream input, string file, int index, int count,
        RecoveryProgress progress, CancellationToken ct)
    {
        var description = $"正在校验恢复副本：{file}";
        var total = input.Length;
        long bytes = 0;
        progress.Report(description, index, count, bytes, total, force: index == 0);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, 128 * 1024), ct)) != 0)
            {
                hash.AppendData(buffer, 0, read);
                bytes = checked(bytes + read);
                progress.Report(description, index, count, bytes, total);
            }
            ct.ThrowIfCancellationRequested();
            progress.Report(description, index, count, bytes, total, force: index == count - 1);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private sealed class RecoveryProgress(Guid opId, IProgress<OperationProgress>? observer)
    {
        private long? _lastReport;
        private bool _reportedCopyBytes;
        public void ReportCopy(string description, long bytes, long? total, bool complete = false)
        {
            var firstBytes = !_reportedCopyBytes && bytes > 0;
            if (bytes > 0) _reportedCopyBytes = true;
            Report(description, 0, 1, bytes, total, force: firstBytes || complete);
        }
        public void Report(string description, int index, int count, long? bytes = null, long? total = null, bool force = false)
        {
            if (observer is null || (!force && _lastReport is { } last
                && System.Diagnostics.Stopwatch.GetElapsedTime(last) < TimeSpan.FromMilliseconds(200))) return;
            _lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
            try { observer.Report(new OperationProgress(opId, OperationStage.RollingBack, index, count, description, bytes, total)); }
            catch (Exception) { /* A presentation observer cannot interrupt recovery. */ }
        }
        public void Complete(string description, int count)
        {
            if (observer is null) return;
            try { observer.Report(new OperationProgress(opId, OperationStage.Done, count, count, description)); }
            catch (Exception) { }
        }
    }

    private async Task RestoreCaptureAsync(ActionCapture capture, string snapshotDir, List<string> conflicts,
        Dictionary<string, string> recreatedDirectories, RecoveryProgress recoveryProgress, CancellationToken ct)
    {
        if (capture.RestoreFromPath is not null) FileSystemLinkGuard.EnsureNoLinks(capture.RestoreFromPath);
        if (capture.StagingPath is not null) FileSystemLinkGuard.EnsureNoLinks(capture.StagingPath);
        if (capture.OriginalPath is not null && (capture.Kind is nameof(ActionKind.DeleteFile) or nameof(ActionKind.CopyFile)
            or nameof(ActionKind.MoveFile) or nameof(ActionKind.CreateDirectory) or nameof(ActionKind.RemoveEmptyDirectoryTree)))
            FileSystemLinkGuard.EnsureNoLinks(capture.OriginalPath);
        if (capture.StagingPath is not null && File.Exists(capture.StagingPath))
        {
            File.SetAttributes(capture.StagingPath, FileAttributes.Normal);
            File.Delete(capture.StagingPath);
        }
        if (!capture.Restorable)
        {
            return;
        }

        if (capture.Kind == ActionKind.RemoveVerifiedDirectoryStreams.ToString() && capture.OriginalPath is not null)
        {
            EnsureNoPathLinks(capture.OriginalPath);
            var currentIdentity = _fileIdentity?.GetIdentity(capture.OriginalPath);
            if (currentIdentity is null || (capture.OriginalDirectoryIdentity != currentIdentity
                && (!recreatedDirectories.TryGetValue(Path.GetFullPath(capture.OriginalPath), out var recreatedIdentity)
                    || recreatedIdentity != currentIdentity)))
                throw new IOException("源目录身份已变化，未补回目录流");
            if (await StreamsMatchAsync(capture, capture.OriginalPath, ct)) return;
            if (_directoryStreamRestore is null || capture.RestoreFromPath is null || capture.AlternateStreamHashes is null)
                throw new IOException("缺少源目录流恢复能力或校验信息");
            await _directoryStreamRestore.RestoreMissingAsync(capture.RestoreFromPath, capture.OriginalPath, capture.AlternateStreamHashes, ct);
            return;
        }

        if (capture.Kind == ActionKind.CopyDirectoryStreams.ToString() && capture.OriginalPath is not null)
        {
            if (!Directory.Exists(capture.OriginalPath))
            {
                if (File.Exists(capture.OriginalPath)) conflicts.Add($"目录流目标已变为文件，保留：{capture.OriginalPath}");
                return;
            }
            EnsureNoPathLinks(capture.OriginalPath);
            var actual = await CaptureStreamHashesAsync(capture.OriginalPath, ct)
                ?? throw new IOException("目录流撤回需要流查询能力");
            if (actual.Count == 0) return;
            var receiptPath = Path.Combine(snapshotDir, "completed", capture.ActionIndex + ".json");
            if (!File.Exists(receiptPath)) { conflicts.Add($"目录流步骤未确认完成，保留：{capture.OriginalPath}"); return; }
            var receipt = await ReadJsonAsync<ActionCompletion>(receiptPath, ct);
            if (receipt.ActionIndex != capture.ActionIndex || receipt.Kind != capture.Kind || receipt.Target != capture.OriginalPath
                || receipt.FileIdentity is null || _fileIdentity is null || receipt.FileIdentity != _fileIdentity.GetIdentity(capture.OriginalPath)
                || capture.AlternateStreamHashes is null || actual.Any(pair => !capture.AlternateStreamHashes.TryGetValue(pair.Key, out var hash)
                    || !string.Equals(hash, pair.Value, StringComparison.OrdinalIgnoreCase)))
            { conflicts.Add($"目录流目标身份或内容已变化，保留：{capture.OriginalPath}"); return; }
            foreach (var name in actual.Keys) { ct.ThrowIfCancellationRequested(); File.Delete(capture.OriginalPath + name); }
            return;
        }

        if (capture.Kind == ActionKind.CopyFile.ToString() && capture.OriginalPath is not null)
        {
            if (Directory.Exists(capture.OriginalPath))
            { conflicts.Add($"目标副本已变为目录，保留：{capture.OriginalPath}"); return; }
            if (!File.Exists(capture.OriginalPath)) return;
            var completionPath = Path.Combine(snapshotDir, "completed", capture.ActionIndex + ".json");
            if (!File.Exists(completionPath))
            { conflicts.Add($"无法确认目标副本由本操作发布，保留：{capture.OriginalPath}"); return; }
            ActionCompletion completion;
            try { completion = await ReadJsonAsync<ActionCompletion>(completionPath, ct); }
            catch (JsonException ex) { throw new IOException("复制完成记录无法读取，未删除目标副本", ex); }
            if (completion.ActionIndex != capture.ActionIndex || completion.Kind != capture.Kind
                || !string.Equals(completion.Target, capture.OriginalPath, StringComparison.OrdinalIgnoreCase))
            { conflicts.Add($"复制完成记录不匹配，保留：{capture.OriginalPath}"); return; }
            if ((completion.FileIdentity is not null || _fileIdentity is not null) && (completion.FileIdentity is null
                || _fileIdentity is null || completion.FileIdentity != _fileIdentity.GetIdentity(capture.OriginalPath)))
            { conflicts.Add($"目标文件身份已变化或无法验证，保留：{capture.OriginalPath}"); return; }
            if (File.GetAttributes(capture.OriginalPath).HasFlag(FileAttributes.ReparsePoint))
            { conflicts.Add($"目标副本已替换为链接，保留：{capture.OriginalPath}"); return; }
            string actual;
            using (var stream = File.OpenRead(capture.OriginalPath))
                actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
            if (!string.Equals(actual, capture.SourceSha256, StringComparison.OrdinalIgnoreCase) || !(await StreamsMatchAsync(capture, capture.OriginalPath, ct)))
            { conflicts.Add($"目标副本已变化，保留：{capture.OriginalPath}"); return; }
            File.SetAttributes(capture.OriginalPath, FileAttributes.Normal);
            File.Delete(capture.OriginalPath);
            return;
        }
        if (capture.Kind == ActionKind.CreateJunction.ToString() && capture.OriginalPath is not null)
        {
            try
            {
                var directory = new DirectoryInfo(capture.OriginalPath);
                if (!directory.Exists && directory.LinkTarget is null) return;
                if ((directory.Attributes & FileAttributes.ReparsePoint) == 0) return;
                var target = directory.LinkTarget;
                if (target is null || capture.ExpectedLinkTarget is null
                    || !string.Equals(Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar),
                        Path.GetFullPath(capture.ExpectedLinkTarget).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                {
                    conflicts.Add($"原路径链接目标已变化，保留现有链接：{capture.OriginalPath}");
                    return;
                }
                Directory.Delete(capture.OriginalPath, recursive: false);
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                conflicts.Add($"无法移除迁移联接：{capture.OriginalPath}；{ex.Message}");
            }
            return;
        }
        if (capture.Kind == ActionKind.CreateDirectory.ToString() && capture.OriginalPath is not null)
        {
            try
            {
                if (File.Exists(capture.OriginalPath))
                { conflicts.Add($"新建目录位置已变为文件，保留：{capture.OriginalPath}"); return; }
                var directory = new DirectoryInfo(capture.OriginalPath);
                if (directory.LinkTarget is not null || (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                { conflicts.Add($"新建目录位置已变为链接，保留：{capture.OriginalPath}"); return; }
                if (directory.Exists && _fileIdentity is not null)
                {
                    var recordPath = Path.Combine(snapshotDir, "completed", capture.ActionIndex + ".json");
                    if (!File.Exists(recordPath))
                    { conflicts.Add($"新建目录缺少完成记录，保留：{capture.OriginalPath}"); return; }
                    ActionCompletion completion;
                    try { completion = await ReadJsonAsync<ActionCompletion>(recordPath, ct); }
                    catch (JsonException ex) { throw new IOException("新建目录完成记录无法读取", ex); }
                    if (completion.ActionIndex != capture.ActionIndex || completion.Kind != capture.Kind
                        || !string.Equals(completion.Target, capture.OriginalPath, StringComparison.OrdinalIgnoreCase)
                        || completion.FileIdentity is null || completion.FileIdentity != _fileIdentity.GetIdentity(capture.OriginalPath))
                    { conflicts.Add($"新建目录身份已变化或无法验证，保留：{capture.OriginalPath}"); return; }
                }
                if (directory.Exists && _fileStreams is not null
                    && _fileStreams.Enumerate(capture.OriginalPath).Any(name => name != "::$DATA"))
                { conflicts.Add($"新建目录仍有备用数据流，保留：{capture.OriginalPath}"); return; }
                if (directory.Exists) Directory.Delete(capture.OriginalPath, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                conflicts.Add($"新建目录未能移除：{capture.OriginalPath}；{ex.Message}");
            }
            return;
        }
        if (capture.StoredPath is not null && capture.OriginalPath is not null)
        {
            var storedFull = Path.Combine(snapshotDir, capture.StoredPath);
            FileSystemLinkGuard.EnsureNoLinks(storedFull, requireExists: true);
            if (capture.IsDirectory)
            {
                if (PathExists(capture.OriginalPath))
                {
                    conflicts.Add($"目标位置已存在文件或目录，跳过恢复：{capture.OriginalPath}");
                }
                else
                {
                    if (capture.DirectoryStreamHashes is { } expected)
                    {
                        var actual = await CaptureDirectoryStreamHashesAsync(storedFull, ct);
                        if (actual.Count != expected.Count || actual.Any(pair => !expected.TryGetValue(pair.Key, out var hashes)
                            || hashes is null || hashes.Count != pair.Value.Count
                            || pair.Value.Any(stream => !hashes.TryGetValue(stream.Key, out var hash) || hash != stream.Value)))
                            throw new IOException("目录备份数据流已变化，已停止恢复并保留备份");
                    }
                    await RestoreDirectoryAsync(storedFull, capture.OriginalPath, capture.DirectoryMetadata, ct, capture.DirectoryStreamHashes, recoveryProgress);
                }
            }
            else if (capture.StoredPath.StartsWith("reg" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                RestoreRegistryTree(storedFull, conflicts);
            }
            else
            {
                if (PathExists(capture.OriginalPath))
                {
                    conflicts.Add($"目标位置已存在文件或目录，跳过恢复：{capture.OriginalPath}");
                }
                else
                {
                    RestoreFile(storedFull, capture.OriginalPath, ct, recoveryProgress);
                }
            }
        }
        else if (capture.RestoreFromPath is not null && capture.OriginalPath is not null)
        {
            // 搬家回滚：从目标副本搬回源位置（源卷无需预留等量空间）
            if (File.Exists(capture.OriginalPath) && !PathExists(capture.RestoreFromPath)
                && !string.IsNullOrWhiteSpace(capture.SourceSha256))
            {
                using var source = File.OpenRead(capture.OriginalPath);
                var actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(source, ct));
                if (string.Equals(actual, capture.SourceSha256, StringComparison.OrdinalIgnoreCase) && await StreamsMatchAsync(capture, capture.OriginalPath, ct)) return;
            }
            if (PathExists(capture.OriginalPath))
            {
                conflicts.Add($"目标位置已存在，跳过恢复：{capture.OriginalPath}");
            }
            else if (File.Exists(capture.RestoreFromPath))
            {
                if (File.GetAttributes(capture.RestoreFromPath).HasFlag(FileAttributes.ReparsePoint)
                    || string.IsNullOrWhiteSpace(capture.SourceSha256))
                {
                    conflicts.Add($"目标副本类型已变化或缺少原内容记录，保留副本：{capture.RestoreFromPath}");
                    return;
                }
                var verifiedIdentity = _fileIdentity?.GetIdentity(capture.RestoreFromPath);
                string actual;
                await using (var target = File.OpenRead(capture.RestoreFromPath))
                    actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(target, ct));
                if (!string.Equals(actual, capture.SourceSha256, StringComparison.OrdinalIgnoreCase)
                    || !await StreamsMatchAsync(capture, capture.RestoreFromPath, ct))
                {
                    conflicts.Add($"目标副本内容或备用数据流已变化，未作为原文件恢复：{capture.RestoreFromPath}");
                    return;
                }
                if (_fileIdentity is not null && (verifiedIdentity is null || verifiedIdentity != _fileIdentity.GetIdentity(capture.RestoreFromPath)))
                {
                    conflicts.Add($"目标副本身份已变化，未作为原文件恢复：{capture.RestoreFromPath}");
                    return;
                }
                ct.ThrowIfCancellationRequested();
                await RestoreMovedFileAsync(capture, verifiedIdentity, recoveryProgress, ct);
            }
            else
            {
                conflicts.Add($"副本已不存在，无法恢复：{capture.OriginalPath}");
            }
        }
        else if ((capture.Kind == ActionKind.DeleteFile.ToString() || capture.Kind == ActionKind.RemoveEmptyDirectoryTree.ToString())
                 && capture.IsDirectory
                 && capture.OriginalPath is not null)
        {
            // 仅重建被删除的空目录（其内容由 MoveFile 记录逐文件恢复）
            await RestoreEmptyDirectoryTreeAsync(capture, snapshotDir, recreatedDirectories, ct);
        }
        else if (capture.Kind == ActionKind.SetRegistry.ToString()
                 && capture.OriginalPath is not null)
        {
            // 原值恢复（原值为 null 表示原本不存在，删除当前值）
            if (capture.OriginalValue is null)
            {
                _registry.DeleteValue(capture.OriginalPath, capture.ValueName ?? string.Empty);
            }
            else
            {
                _registry.SetValue(capture.OriginalPath, capture.ValueName ?? string.Empty, capture.OriginalValue);
            }
        }
        else if (capture.Kind == ActionKind.SetStartupEnabled.ToString()
                 && capture.OriginalPath is not null)
        {
            // StartupApproved 原状态恢复（原值为 null 表示原本无记录，删除当前值）
            if (capture.OriginalValue is null)
            {
                _registry.DeleteValue(capture.OriginalPath, capture.ValueName ?? string.Empty);
            }
            else
            {
                _registry.SetBinaryValue(
                    capture.OriginalPath,
                    capture.ValueName ?? string.Empty,
                    Convert.FromHexString(capture.OriginalValue));
            }
        }
        else if (capture.Kind == ActionKind.SetScheduledTaskEnabled.ToString()
                 && capture.OriginalPath is not null)
        {
            // 计划任务状态回滚：恢复原启用状态；未注入 ITaskQuery（如旧测试）则记为冲突
            if (_tasks is null)
            {
                conflicts.Add($"无法自动恢复计划任务状态（缺少 ITaskQuery）：{capture.OriginalPath}");
            }
            else if (capture.OriginalValue is not null)
            {
                _tasks.SetTaskEnabled(capture.OriginalPath, bool.Parse(capture.OriginalValue));
            }
        }
        else if (capture.Kind == ActionKind.RedirectKnownFolder.ToString()
                 && capture.OriginalPath is not null)
        {
            // Known Folder 回滚：恢复原路径；未注入 IKnownFolder（如旧测试）则记为冲突
            if (_knownFolder is null)
            {
                conflicts.Add($"无法自动恢复 Known Folder（缺少 IKnownFolder）：{capture.OriginalPath}");
            }
            else if (capture.OriginalValue is not null
                     && Guid.TryParse(capture.OriginalPath, out var folderId))
            {
                var current = _knownFolder.GetPath(folderId);
                if (KnownFolderPaths.AreEquivalent(current, capture.OriginalValue)) return;
                var receiptPath = Path.Combine(snapshotDir, "completed", capture.ActionIndex + ".json");
                if (!File.Exists(receiptPath))
                {
                    conflicts.Add($"缺少保存路径改写完成记录，保留当前设置：{capture.OriginalPath}");
                    return;
                }
                ActionCompletion receipt;
                try { receipt = await ReadJsonAsync<ActionCompletion>(receiptPath, ct); }
                catch (JsonException)
                {
                    conflicts.Add($"保存路径改写完成记录损坏：{capture.OriginalPath}");
                    return;
                }
                if (receipt.ActionIndex != capture.ActionIndex || receipt.Kind != capture.Kind
                    || !KnownFolderPaths.AreEquivalent(receipt.Target, capture.ExpectedKnownFolderPath))
                {
                    conflicts.Add($"保存路径改写完成记录不匹配：{capture.OriginalPath}");
                    return;
                }
                current = _knownFolder.GetPath(folderId);
                if (!KnownFolderPaths.AreEquivalent(current, capture.ExpectedKnownFolderPath))
                {
                    conflicts.Add($"保存路径在操作后已变化或无法确认，保留当前设置：{capture.OriginalPath}");
                    return;
                }
                _knownFolder.SetPath(folderId, capture.OriginalValue);
            }
            else conflicts.Add($"保存路径恢复记录不完整：{capture.OriginalPath}");
        }
    }

    private void RestoreRegistryTree(string storedJsonPath, List<string> conflicts)
    {
        var tree = ReadJsonAsync<RegistryNodeDto>(storedJsonPath, CancellationToken.None)
            .GetAwaiter().GetResult();
        WriteRegistryNode(tree, conflicts);
    }

    private void WriteRegistryNode(RegistryNodeDto node, List<string> conflicts)
    {
        if (!_registry.KeyExists(node.Name))
        {
            _registry.CreateKey(node.Name);
        }
        else
        {
            conflicts.Add($"注册表键已存在，合并写入：{node.Name}");
        }
        foreach (var value in node.Values)
        {
            if (value.Data is not null)
            {
                _registry.SetValue(node.Name, value.Name, value.Data);
            }
        }
        foreach (var sub in node.SubKeys)
        {
            WriteRegistryNode(sub, conflicts);
        }
    }

    private static void ValidateManifest(SnapshotManifest manifest, string snapshotDirectory)
    {
        if (manifest.Actions is null || manifest.Actions.Any(a => a is null) || !Enum.IsDefined(manifest.Status))
            throw new JsonException("快照操作清单不完整或状态无效");
        foreach (var action in manifest.Actions)
        {
            if (action.SizeBytes < 0 || (action.Restorable && string.IsNullOrWhiteSpace(action.OriginalPath)))
                throw new JsonException("快照容量或恢复目标无效");
            if (action.StagingPath is not null)
            {
                var prefix = action.StagingDestination + ".";
                if (action.StagingDestination is null || action.StagingPath.Length != prefix.Length + 40
                    || !action.StagingPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || !action.StagingPath.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
                    || !Guid.TryParseExact(action.StagingPath[prefix.Length..^8], "N", out _))
                    throw new JsonException("快照暂存路径无效");
            }
            if (!Enum.TryParse<ActionKind>(action.Kind, out var kind) || !Enum.IsDefined(kind))
                throw new JsonException("快照包含未知操作类型");
            if (action.AlternateStreamHashes?.Keys.Any(name => !name.StartsWith(":", StringComparison.Ordinal)
                || !name.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase)
                || name.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0) == true)
                throw new JsonException("快照数据流名称无效");
            if (action.StoredPath is not null) ValidateRelativePath(snapshotDirectory, action.StoredPath);
            if (action.DirectoryMetadata is not null)
                foreach (var pair in action.DirectoryMetadata)
                {
                    if (action.OriginalPath is null || pair.Value is null) throw new JsonException("目录元数据不完整");
                    if (pair.Key != ".") ValidateRelativePath(action.OriginalPath, pair.Key);
                }
            if (action.RelativeDirectories is not null)
            {
                if (action.OriginalPath is null) throw new JsonException("目录快照缺少原路径");
                foreach (var relative in action.RelativeDirectories) ValidateRelativePath(action.OriginalPath, relative);
            }
        }
        if (string.IsNullOrWhiteSpace(manifest.ModuleId) || manifest.Description is null || manifest.TotalSizeBytes < 0)
            throw new JsonException("快照模块、描述或容量无效");
    }

    private static void ValidateRelativePath(string root, string relative)
    {
        try
        {
            var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)
                || !Path.GetFullPath(Path.Combine(root, relative)).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new JsonException("快照相对路径越界");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new JsonException("快照路径无效", ex);
        }
    }
    private async Task<SnapshotManifest> LoadManifestAsync(SnapshotHandle handle, CancellationToken ct)
    {
        return await ReadJsonAsync<SnapshotManifest>(Path.Combine(handle.SnapshotDir, "manifest.json"), ct);
    }

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct)
    {
        FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true);
        var text = await File.ReadAllTextAsync(path, ct);
        return JsonSerializer.Deserialize<T>(text) ?? throw new JsonException("快照内容为空");
    }

    private async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 16384, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, ct);
                await stream.FlushAsync(ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task RestoreMovedFileAsync(ActionCapture capture, string? verifiedIdentity, RecoveryProgress progress, CancellationToken ct)
    {
        var copy = capture.RestoreFromPath!;
        var destination = capture.OriginalPath!;
        var parent = Path.GetDirectoryName(destination) ?? throw new IOException("恢复文件缺少父目录");
        FileSystemLinkGuard.EnsureNoLinks(parent);
        Directory.CreateDirectory(parent);
        var fromVolume = _fileIdentity?.GetVolumeRoot(copy);
        var toVolume = _fileIdentity?.GetVolumeRoot(parent);
        if (fromVolume is not null && toVolume is not null && string.Equals(fromVolume, toVolume, StringComparison.OrdinalIgnoreCase))
        {
            EnsureNoPathLinks(copy);
            FileSystemLinkGuard.EnsureNoLinks(destination);
            if (_fileIdentity is not null && (verifiedIdentity is null || verifiedIdentity != _fileIdentity.GetIdentity(copy)))
                throw new IOException("搬回前目标副本身份已变化，保留副本");
            File.Move(copy, destination, overwrite: false);
            return;
        }
        var required = RecoveryFileSize(copy, _allocationUnit?.Invoke(parent) ?? 1, ct);
        var available = _availableBytes(parent);
        if (available < required) throw new IOException($"文件恢复空间不足（含数据流估算 {required:N0} 字节，可用 {available:N0} 字节），保留目标副本");
        var copyIdentity = verifiedIdentity;
        var staging = Path.Combine(parent, ".sysmgr-move-restore-" + Guid.NewGuid().ToString("N") + ".partial");
        var published = false;
        try
        {
            CopyFile(copy, staging, ct, progress, completeProgress: true);
            EnsureNoPathLinks(staging);
            var stagingIdentity = _fileIdentity?.GetIdentity(staging);
            string hash;
            await using (var input = File.OpenRead(staging))
                hash = await HashRecoveryFileAsync(input, destination, 0, 1, progress, ct);
            if (!string.Equals(hash, capture.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !await StreamsMatchAsync(capture, staging, ct))
                throw new IOException("恢复暂存内容与历史摘要不一致");
            ct.ThrowIfCancellationRequested();
            EnsureNoPathLinks(staging);
            FileSystemLinkGuard.EnsureNoLinks(destination);
            if (_fileIdentity is not null && (stagingIdentity is null || stagingIdentity != _fileIdentity.GetIdentity(staging)))
                throw new IOException("恢复暂存文件身份已变化");
            File.Move(staging, destination, overwrite: false);
            published = true;
            EnsureNoPathLinks(copy);
            if (_fileIdentity is not null && copyIdentity != _fileIdentity.GetIdentity(copy))
                throw new IOException("目标副本身份已变化，保留副本");
            await using (var input = File.OpenRead(copy))
                hash = await HashRecoveryFileAsync(input, copy, 0, 1, progress, ct);
            if (!string.Equals(hash, capture.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !await StreamsMatchAsync(capture, copy, ct))
                throw new IOException("目标副本内容已变化，保留副本");
            ct.ThrowIfCancellationRequested();
            EnsureNoPathLinks(copy);
            if (_fileIdentity is not null && copyIdentity != _fileIdentity.GetIdentity(copy))
                throw new IOException("移除前目标副本身份已变化，保留副本");
            File.Delete(copy);
        }
        catch (OperationCanceledException error) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException($"搬回已取消，{(published ? "源文件已完整发布，目标副本保留" : "源文件未发布")}；请检查暂存位置：{staging}", error, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"搬回未完成，{(published ? "源文件已完整发布" : "源文件未发布")}；目标副本与暂存位置保留供检查：{staging}；{error.Message}", error);
        }
    }

    private long RecoveryFileSize(string file, long unit, CancellationToken ct)
    {
        if (unit <= 0) throw new IOException("恢复卷分配单元无效");
        long Allocated(long length) => checked((length / unit + (length % unit == 0 ? 0 : 1)) * unit);
        return checked(Allocated(new FileInfo(file).Length) + RecoveryStreamSize(file, unit, ct));
    }

    private long RecoveryStreamSize(string path, long unit, CancellationToken ct)
    {
        if (unit <= 0) throw new IOException("恢复卷分配单元无效");
        long Allocated(long length) => checked((length / unit + (length % unit == 0 ? 0 : 1)) * unit);
        long bytes = 0;
        if (_fileStreams is not null)
            foreach (var name in _fileStreams.Enumerate(path).Where(name => name != "::$DATA").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(path + name);
                bytes = checked(bytes + Allocated(stream.Length));
            }
        return bytes;
    }

    private void RestoreFile(string source, string destination, CancellationToken ct, RecoveryProgress? progress = null)
    {
        var parent = Path.GetDirectoryName(destination) ?? throw new IOException("文件恢复目标缺少父目录");
        FileSystemLinkGuard.EnsureNoLinks(parent);
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, ".sysmgr-restore-" + Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            CopyFile(source, staging, ct, progress, completeProgress: true);
            FileSystemLinkGuard.EnsureNoLinks(destination);
            FileSystemLinkGuard.EnsureNoLinks(staging, requireExists: true);
            ct.ThrowIfCancellationRequested();
            File.Move(staging, destination, overwrite: false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException($"文件恢复已取消，原位置未发布；请检查暂存位置：{staging}", ex, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"文件恢复未发布，暂存内容保留供检查：{staging}；{ex.Message}", ex);
        }
    }

    private static void ApplyDirectoryMetadata(string path, DirectoryMetadata metadata)
    {
        FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true);
        try
        {
            Directory.SetCreationTimeUtc(path, metadata.CreationTimeUtc);
            Directory.SetLastWriteTimeUtc(path, metadata.LastWriteTimeUtc);
            if (OperatingSystem.IsWindows())
            {
                var acl = new System.Security.AccessControl.DirectorySecurity();
                acl.SetSecurityDescriptorSddlForm(metadata.AccessSddl, System.Security.AccessControl.AccessControlSections.Access);
                acl.SetAccessRuleProtection(metadata.ProtectedAccess, true);
                FileSystemAclExtensions.SetAccessControl(new DirectoryInfo(path), acl);
            }
        }
        catch (ArgumentException ex) { throw new IOException($"目录元数据无效：{path}", ex); }
    }

    private async Task RestoreEmptyDirectoryTreeAsync(ActionCapture capture, string snapshotDir,
        Dictionary<string, string> recreatedDirectories, CancellationToken ct)
    {
        var paths = new[] { capture.OriginalPath! }.Concat((capture.RelativeDirectories ?? [])
            .Select(relative => Path.Combine(capture.OriginalPath!, relative)))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var allowed = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var receiptPath = Path.Combine(snapshotDir, "recreated-directories", capture.ActionIndex + ".json");
        var verified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await LoadReceiptAsync(receiptPath, null); // Compatibility with aggregate receipts from earlier versions.
        for (var i = 0; i < paths.Length; i++)
            await LoadReceiptAsync(IndividualReceipt(i), paths[i]);
        foreach (var pair in verified) recreatedDirectories[pair.Key] = pair.Value;
        for (var i = 0; i < paths.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var path = paths[i];
            if (RecreateDirectory(path, recreatedDirectories) && recreatedDirectories.TryGetValue(path, out var identity))
            {
                var individual = IndividualReceipt(i);
                FileSystemLinkGuard.EnsureNoLinks(individual);
                await WriteJsonAsync(individual, new Dictionary<string, string> { [path] = identity }, ct);
            }
        }

        string IndividualReceipt(int index) => Path.Combine(snapshotDir, "recreated-directories",
            capture.ActionIndex.ToString(), index + ".json");

        async Task LoadReceiptAsync(string file, string? expectedPath)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(file)) return;
            Dictionary<string, string> receipt;
            try { receipt = await ReadJsonAsync<Dictionary<string, string>>(file, ct); }
            catch (JsonException ex) { throw new IOException("重建目录身份记录无法读取", ex); }
            if (expectedPath is not null && (receipt.Count != 1 || !receipt.ContainsKey(expectedPath)))
                throw new IOException("重建目录身份记录与目录序号不匹配");
            foreach (var pair in receipt)
            {
                if (!allowed.Contains(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                    throw new IOException("重建目录身份记录超出原目录范围");
                FileSystemLinkGuard.EnsureNoLinks(pair.Key);
                if (!Directory.Exists(pair.Key)) continue;
                if (_fileIdentity?.GetIdentity(pair.Key) != pair.Value)
                    throw new IOException("已重建目录身份发生变化，未继续恢复");
                verified[pair.Key] = pair.Value;
            }
        }
    }

    private bool RecreateDirectory(string path, Dictionary<string, string> recreatedDirectories)
    {
        path = Path.GetFullPath(path);
        FileSystemLinkGuard.EnsureNoLinks(path);
        if (Directory.Exists(path)) return false;
        if (_fileIdentity is null) { Directory.CreateDirectory(path); return false; }
        var parent = Path.GetDirectoryName(path) ?? throw new IOException("恢复目录缺少父路径");
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, ".sysmgr-directory-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var identity = _fileIdentity.GetIdentity(staging);
        try
        {
            if (identity is null) throw new IOException("无法确认恢复目录身份");
            FileSystemLinkGuard.EnsureNoLinks(path);
            Directory.Move(staging, path); // Fails if another object already occupies the destination.
            if (_fileIdentity.GetIdentity(path) != identity) throw new IOException("恢复目录发布后身份变化");
            recreatedDirectories.Add(path, identity);
            return true;
        }
        finally
        {
            if (identity is not null && Directory.Exists(staging) && _fileIdentity.GetIdentity(staging) == identity)
                Directory.Delete(staging, recursive: false);
        }
    }

    private async Task RestoreDirectoryAsync(string source, string destination, Dictionary<string, DirectoryMetadata>? metadata, CancellationToken ct,
        Dictionary<string, Dictionary<string, string>>? expectedStreams = null, RecoveryProgress? progress = null)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(destination));
        if (parent is null) throw new IOException("不能将卷根作为目录恢复目标");
        FileSystemLinkGuard.EnsureNoLinks(parent);
        Directory.CreateDirectory(parent);
        if (_directoryStreamCopy is not null)
        {
            var required = DirSize(source, ct, _allocationUnit?.Invoke(parent) ?? 1);
            var available = _availableBytes(parent);
            if (available < required)
                throw new IOException($"目录恢复空间不足（含数据流估算 {required:N0} 字节，可用 {available:N0} 字节）");
        }
        var staging = Path.Combine(parent, ".sysmgr-restore-" + Guid.NewGuid().ToString("N"));
        if (PathExists(staging)) throw new IOException("恢复暂存位置已被占用");
        try
        {
            await CopyDirectoryAsync(source, staging, ct, recoveryProgress: progress);
            if (expectedStreams is not null)
            {
                var actual = await CaptureDirectoryStreamHashesAsync(staging, ct);
                if (actual.Count != expectedStreams.Count || actual.Any(pair => !expectedStreams.TryGetValue(pair.Key, out var hashes)
                    || hashes is null || hashes.Count != pair.Value.Count
                    || pair.Value.Any(stream => !hashes.TryGetValue(stream.Key, out var hash) || hash != stream.Value)))
                    throw new IOException("目录恢复暂存数据流与快照不一致，未发布源目录");
            }
            if (metadata is not null)
                foreach (var pair in metadata.OrderByDescending(pair => pair.Key == "." ? -1 : pair.Key.Length))
                {
                    ct.ThrowIfCancellationRequested();
                    ApplyDirectoryMetadata(Path.Combine(staging, pair.Key), pair.Value);
                }
            ct.ThrowIfCancellationRequested();
            FileSystemLinkGuard.EnsureNoLinks(destination);
            FileSystemLinkGuard.EnsureNoLinks(staging, requireExists: true);
            Directory.Move(staging, destination);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException($"目录恢复已取消，原位置未发布；请检查暂存位置：{staging}", ex, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 保留暂存内容，避免误删同时写入的新数据；原位置不发布部分目录。
            throw new IOException($"目录恢复未发布，暂存内容保留供检查：{staging}；{ex.Message}", ex);
        }
    }

    private async Task CopyDirectoryAsync(string source, string destination, CancellationToken ct = default,
        Dictionary<string, DirectoryMetadata>? metadata = null, string? metadataRoot = null, RecoveryProgress? recoveryProgress = null)
    {
        ct.ThrowIfCancellationRequested();
        EnsureNoPathLinks(source);
        if (_directoryStreamCopy is null && _fileStreams is not null && _fileStreams.Enumerate(source).Any(name => name != "::$DATA"))
            throw new IOException($"目录包含备用数据流，无法完整复制备份或恢复，已停止：{source}");
        ct.ThrowIfCancellationRequested();
        if (metadata is not null)
        {
            var info = new DirectoryInfo(source);
            var accessSddl = string.Empty;
            var protectedAccess = false;
            if (OperatingSystem.IsWindows())
            {
                var access = FileSystemAclExtensions.GetAccessControl(info);
                accessSddl = access.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
                protectedAccess = access.AreAccessRulesProtected;
            }
            metadata.Add(Path.GetRelativePath(metadataRoot!, source), new DirectoryMetadata(info.CreationTimeUtc,
                info.LastWriteTimeUtc, accessSddl, protectedAccess));
        }
        FileSystemLinkGuard.EnsureNoLinks(destination);
        Directory.CreateDirectory(destination);
        if (_directoryStreamCopy is not null)
            await _directoryStreamCopy.CopyAsync(source, destination, ct);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            ct.ThrowIfCancellationRequested();
            EnsureNoPathLinks(file);
            var target = Path.Combine(destination, Path.GetFileName(file));
            FileSystemLinkGuard.EnsureNoLinks(target);
            CopyFile(file, target, ct, recoveryProgress);
        }
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            await CopyDirectoryAsync(dir, Path.Combine(destination, Path.GetFileName(dir)), ct, metadata, metadataRoot, recoveryProgress);
        }
    }

    private void CopyFile(string source, string destination, CancellationToken ct, RecoveryProgress? progress = null, bool completeProgress = false)
    {
        ct.ThrowIfCancellationRequested();
        var description = progress is null ? null : $"正在复制恢复文件：{source}";
        Action<long, long>? report = progress is null ? null : (bytes, total) =>
            progress.ReportCopy(description!, bytes, total, completeProgress && bytes == total);
        if (_fileCopy is not null) _fileCopy.Copy(source, destination, ct, report);
        else File.Copy(source, destination, overwrite: false);
        ct.ThrowIfCancellationRequested();
    }

    private static void EnsureNoPathLinks(string path) => FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true);

    private async Task<Dictionary<string, Dictionary<string, string>>> CaptureDirectoryStreamHashesAsync(string root, CancellationToken ct)
    {
        if (_fileStreams is null) throw new IOException("目录流快照需要数据流查询能力");
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in EnumerateOrdinaryDirectories(root, ct))
        {
            ct.ThrowIfCancellationRequested();
            FileSystemLinkGuard.EnsureNoLinks(directory, requireExists: true);
            result.Add(Path.GetRelativePath(root, directory), (await CaptureStreamHashesAsync(directory, ct))!);
        }
        return result;
    }

    private long DirSize(string directory, CancellationToken ct, long allocationUnit = 1)
    {
        if (allocationUnit <= 0) throw new IOException("备份或恢复卷分配单元无效");
        long Allocated(long bytes) => checked((bytes / allocationUnit + (bytes % allocationUnit == 0 ? 0 : 1)) * allocationUnit);
        long total = 0;
        foreach (var dir in EnumerateOrdinaryDirectories(directory, ct))
        {
            if (_fileStreams is not null)
                foreach (var name in _fileStreams.Enumerate(dir).Where(name => name != "::$DATA").Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    using var stream = File.OpenRead(dir + name);
                    total = checked(total + Allocated(stream.Length));
                }
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            ct.ThrowIfCancellationRequested();
            EnsureNoPathLinks(file);
            total = checked(total + Allocated(new FileInfo(file).Length));
            if (_fileStreams is not null)
                foreach (var name in _fileStreams.Enumerate(file).Where(name => name != "::$DATA").Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    using var stream = File.OpenRead(file + name);
                    total = checked(total + Allocated(stream.Length));
                }
        }
        }
        return total;
    }

    private static IEnumerable<string> EnumerateOrdinaryDirectories(string root, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            EnsureNoPathLinks(directory);
            yield return directory;
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                ct.ThrowIfCancellationRequested();
                EnsureNoPathLinks(child);
                pending.Push(child);
            }
        }
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>快照清单（manifest.json 持久化模型）。</summary>
    private sealed class SnapshotManifest
    {
        public DateTimeOffset CreatedAt { get; set; }
        public string ModuleId { get; set; } = string.Empty;
        public string? FrId { get; set; }
        public string Description { get; set; } = string.Empty;
        public long TotalSizeBytes { get; set; }
        public SnapshotStatus Status { get; set; }
        public List<ActionCapture> Actions { get; set; } = new();
    }

    /// <summary>单个动作的捕获记录。</summary>
    private sealed class ActionCapture
    {
        public int ActionIndex { get; set; }
        public string Kind { get; set; } = string.Empty;
        public bool Restorable { get; set; }
        public long SizeBytes { get; set; }
        public string? OriginalPath { get; set; }
        public string? StoredPath { get; set; }
        public string? RestoreFromPath { get; set; }
        public string? ValueName { get; set; }
        public string? OriginalValue { get; set; }
        public bool IsDirectory { get; set; }
        public string? SourceSha256 { get; set; }
        public Dictionary<string, string>? AlternateStreamHashes { get; set; }
        public string? StagingPath { get; set; }
        public string? StagingDestination { get; set; }
        public Dictionary<string, DirectoryMetadata>? DirectoryMetadata { get; set; }
        public string? OriginalDirectoryIdentity { get; set; }
        public Dictionary<string, Dictionary<string, string>>? DirectoryStreamHashes { get; set; }
        public string? ExpectedLinkTarget { get; set; }
        public string? ExpectedKnownFolderPath { get; set; }
        public List<string>? RelativeDirectories { get; set; }
        public List<string>? ExistingFiles { get; set; }
        public List<string>? ExistingDirectories { get; set; }
        public List<string>? ExistingDirectoryStreams { get; set; }
    }

    private sealed record ActionCompletion(int ActionIndex, string Kind, string? Target, string? FileIdentity = null);

    private sealed record RegistryNodeDto
    {
        public string Name { get; init; } = string.Empty;
        public List<RegistryValueDto> Values { get; init; } = new();
        public List<RegistryNodeDto> SubKeys { get; init; } = new();
    }

    private sealed record RegistryValueDto(string Name, string? Data);
}
