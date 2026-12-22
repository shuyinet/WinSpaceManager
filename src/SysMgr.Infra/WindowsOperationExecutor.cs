using System.Diagnostics;
using System.Security.Cryptography;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.SystemAccess;
using SysMgr.Core.Config;

namespace SysMgr.Infra;

/// <summary>
/// Windows 动作执行器（IOperationExecutor 端口实现）。
/// 队列只编排；本类按 ActionKind 把动作落到文件/注册表/服务/任务/进程等 Facade。
/// </summary>
public sealed class WindowsOperationExecutor : IOperationExecutor
{
    private readonly IRegistry _registry;
    private readonly IServiceQuery _services;
    private readonly ITaskQuery _tasks;
    private readonly IRecycleBin _recycleBin;
    private readonly ILinkManager _links;
    private readonly IProcessQuery _processes;
    private readonly IKnownFolder _knownFolders;
    private readonly IFileStreams _fileStreams;
    private readonly IConfigStore? _pathConfig;
    private readonly IFileIdentity _fileIdentity;

    /// <summary>回收站虚拟目标（与 Cleanup 模块约定，队列执行时识别）。</summary>
    public const string RecycleBinTarget = "$RecycleBin";

    public WindowsOperationExecutor(
        IRegistry registry,
        IServiceQuery services,
        ITaskQuery tasks,
        IRecycleBin recycleBin,
        ILinkManager links,
        IProcessQuery processes,
        IKnownFolder knownFolders, IFileStreams? fileStreams = null, IConfigStore? cleanupConfig = null, IFileIdentity? fileIdentity = null)
    {
        _registry = registry;
        _services = services;
        _tasks = tasks;
        _recycleBin = recycleBin;
        _links = links;
        _processes = processes;
        _knownFolders = knownFolders;
        _fileStreams = fileStreams ?? new FileStreamQuery();
        _pathConfig = cleanupConfig;
        _fileIdentity = fileIdentity ?? new FileIdentityQuery();
    }

    /// <inheritdoc />
    public Task ExecuteAsync(
        OperationAction action,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ExecuteWithGuardsAsync(action, progress, ct);
    }

    private async Task ExecuteWithGuardsAsync(OperationAction action, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (action.RequiredStoppedProcessImages is { Count: > 0 } requiredImages)
        {
            var requiredNames = requiredImages.Select(NormalizeProcessImageName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var processes = await Task.Run(() => _processes.Enumerate(), ct);
            var active = processes.Where(process => requiredNames.Contains(NormalizeProcessImageName(process.ProcessName)))
                .Select(process => process.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (active.Length > 0) throw new OperationPreconditionFailedException($"相关程序仍在运行，未执行清理：{string.Join("、", active)}。请关闭后重新扫描。");
        }
        if (action.RequiredStoppedServices is { Count: > 0 } required)
        {
            var services = await Task.Run(() => _services.EnumerateServices(), ct);
            var active = services.Where(service => required.Contains(service.Name, StringComparer.OrdinalIgnoreCase)
                && service.State != ServiceState.Stopped).Select(service => service.DisplayName).ToArray();
            if (active.Length > 0) throw new OperationPreconditionFailedException($"相关系统服务未停止，未执行清理：{string.Join("、", active)}");
        }
        ct.ThrowIfCancellationRequested();
        await VerifyPathExclusionsAsync(action, ct);
        ct.ThrowIfCancellationRequested();
        await ExecuteCoreAsync(action, progress, ct);
    }

    private async Task VerifyPathExclusionsAsync(OperationAction action, CancellationToken ct)
    {
        if (_pathConfig is not null && action.Kind is (ActionKind.Purge or ActionKind.CopyFile or ActionKind.MoveFile or ActionKind.CopyDirectoryStreams or ActionKind.RemoveVerifiedDirectoryStreams or ActionKind.RemoveEmptyDirectoryTree)
            && action.Target is { } target && target != RecycleBinTarget)
        {
            string[] latest;
            try { latest = await PathExclusionSettings.LoadAsync(_pathConfig, ct); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                or System.Text.Json.JsonException or NotSupportedException or System.Security.SecurityException)
            { throw new OperationPreconditionFailedException($"无法复核最新排除设置，未执行此操作：{ex.Message}"); }
            if (action.Kind == ActionKind.Purge && latest.Any(path => (IsExcluded(path, [target]) || IsExcluded(target, [path]))
                && !IsExcluded(path, action.ExcludedPaths)))
                throw new OperationPreconditionFailedException("排队期间排除范围已变化，未执行此目标清理；请重新扫描并预演");
            if (action.Kind != ActionKind.Purge && (IsExcluded(target, latest)
                || (action.Kind == ActionKind.RemoveEmptyDirectoryTree && latest.Any(path => IsExcluded(path, [target])))))
                throw new OperationPreconditionFailedException("源位置已加入排除范围，未执行此搬家步骤；请重新扫描并预演");
        }
    }

    private Task ExecuteCoreAsync(OperationAction action, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        return action.Kind switch
        {
            ActionKind.DeleteFile => DeleteFileAsync(action, ct),
            ActionKind.Purge => PurgeAsync(action, ct, progress),
            ActionKind.MoveFile => MoveFileAsync(action, ct, progress),
            ActionKind.DeleteRegistry => DeleteRegistryAsync(action),
            ActionKind.SetRegistry => SetRegistry(action),
            ActionKind.StopService => StopService(action),
            ActionKind.DisableService => DisableService(action),
            ActionKind.DisableStartup => DisableStartup(action),
            ActionKind.DeleteScheduledTask => DeleteScheduledTask(action),
            ActionKind.KillProcess => KillProcessAsync(action, ct),
            ActionKind.RunExternalUninstaller => RunExternalUninstallerAsync(action, ct),
            ActionKind.CreateJunction => CreateJunction(action),
            ActionKind.RedirectKnownFolder => RedirectKnownFolder(action),
            ActionKind.SetStartupEnabled => SetStartupEnabled(action),
            ActionKind.SetScheduledTaskEnabled => SetScheduledTaskEnabled(action),
            ActionKind.CopyFile => CopyFileAsync(action, ct, progress),
            ActionKind.SetDirectoryMetadata => SetDirectoryMetadataAsync(action, ct),
            ActionKind.CreateDirectory => CreateDirectoryAsync(action, ct),
            ActionKind.RemoveEmptyDirectoryTree => RemoveEmptyDirectoryTreeAsync(action, ct),
            ActionKind.CopyDirectoryStreams => CopyDirectoryStreamsAsync(action, progress, ct),
            ActionKind.RemoveVerifiedDirectoryStreams => RemoveDirectoryStreamsAsync(action, ct),
            ActionKind.Shred => Shred(action),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }

    private static Task SetDirectoryMetadataAsync(OperationAction action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = action.Target ?? throw new InvalidOperationException("缺少目标目录");
        var metadata = System.Text.Json.JsonSerializer.Deserialize<DirectoryMetadata>(action.NewValue ?? "null")
            ?? throw new InvalidOperationException("缺少目录元数据");
        Directory.SetCreationTimeUtc(path, metadata.CreationTimeUtc);
        Directory.SetLastWriteTimeUtc(path, metadata.LastWriteTimeUtc);
        var acl = new System.Security.AccessControl.DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm(metadata.AccessSddl, System.Security.AccessControl.AccessControlSections.Access);
        acl.SetAccessRuleProtection(metadata.ProtectedAccess, true);
        FileSystemAclExtensions.SetAccessControl(new DirectoryInfo(path), acl);
        return Task.CompletedTask;
    }
    private sealed class DirectoryCopyProgress(IProgress<OperationProgress> progress) : IProgress<long>
    {
        private readonly Stopwatch _feedback = Stopwatch.StartNew();
        private bool _reported;
        private long _lastBytes;
        public void Report(long bytes)
        {
            _lastBytes = bytes;
            if (_reported && _feedback.ElapsedMilliseconds < 200) return;
            _reported = true;
            _feedback.Restart();
            progress.Report(new OperationProgress(Guid.Empty, OperationStage.Executing, 0, 1,
                $"正在复制目录备用数据流：已处理 {bytes:N0} 字节", bytes));
        }
        public void Complete() => progress.Report(new OperationProgress(Guid.Empty, OperationStage.Executing, 0, 1,
            $"目录备用数据流复制校验完成：{_lastBytes:N0} 字节", _lastBytes, _lastBytes));
    }

    private Task RemoveDirectoryStreamsAsync(OperationAction action, CancellationToken ct)
    {
        Dictionary<string, string> expected;
        try { expected = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(action.OriginalValue ?? "null")
            ?? throw new System.Text.Json.JsonException("缺少流摘要"); }
        catch (System.Text.Json.JsonException ex) { throw new OperationPreconditionFailedException($"源目录流移除计划无效：{ex.Message}"); }
        return new DirectoryStreamCopy().RemoveVerifiedSourceAsync(
            action.Target ?? throw new InvalidOperationException("缺少源目录"),
            action.NewPath ?? throw new InvalidOperationException("缺少已校验副本目录"), expected, ct);
    }

    private async Task CopyDirectoryStreamsAsync(OperationAction action, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var feedback = progress is null ? null : new DirectoryCopyProgress(progress);
        var source = action.Target ?? throw new InvalidOperationException("缺少目录流源路径");
        var destination = action.NewPath ?? throw new InvalidOperationException("缺少目录流目标路径");
        var copier = new DirectoryStreamCopy();
        Dictionary<string, string>? expected = null;
        if (action.OriginalValue is not null)
        {
            try { expected = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(action.OriginalValue)
                ?? throw new System.Text.Json.JsonException("缺少流摘要"); }
            catch (System.Text.Json.JsonException ex) { throw new OperationPreconditionFailedException($"目录流计划摘要无效：{ex.Message}"); }
            if (!await copier.MatchesAsync(source, expected, ct))
                throw new OperationPreconditionFailedException("目录流内容在计划后发生变化，尚未写入目标，请重新预检");
        }
        await copier.CopyAsync(source, destination, ct, feedback);
        if (expected is not null && !await copier.MatchesAsync(destination, expected, ct))
            throw new IOException("目录流副本与计划摘要不一致，已保留源与目标，请检查后重试");
        ct.ThrowIfCancellationRequested();
        feedback?.Complete();
    }

    private Task RemoveEmptyDirectoryTreeAsync(OperationAction action, CancellationToken ct)
    {
        var root = action.Target ?? throw new InvalidOperationException("缺少源目录路径");
        var directories = new List<string> { root };
        for (var i = 0; i < directories.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var dir = directories[i];
            EnsureRemovableDirectory(dir);
            if (Directory.EnumerateFiles(dir).Any())
                throw new IOException($"源目录仍有文件，可能被软件重新写入，已保留：{dir}");
            directories.AddRange(Directory.EnumerateDirectories(dir));
        }
        for (var i = directories.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            EnsureRemovableDirectory(directories[i]);
            ct.ThrowIfCancellationRequested();
            Directory.Delete(directories[i], recursive: false);
        }
        return Task.CompletedTask;
    }

    private void EnsureRemovableDirectory(string path)
    {
        FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true);
        if (_fileStreams.Enumerate(path).Any(name => name != "::$DATA"))
            throw new IOException($"源目录包含备用数据流，已保留，未移除：{path}");
    }
    private static Task CreateDirectoryAsync(OperationAction action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = action.Target ?? throw new InvalidOperationException("缺少目录路径");
        if (action.DirectoryExistedAtPlanning == true)
        {
            var attributes = File.GetAttributes(target);
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"原目标目录类型已变化：{target}");
        }
        else if (action.DirectoryExistedAtPlanning == false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
            ct.ThrowIfCancellationRequested();
            Native.DirectoryCreationNative.CreateNew(target);
        }
        else Directory.CreateDirectory(target);
        return Task.CompletedTask;
    }
    private Task DeleteFileAsync(OperationAction action, CancellationToken ct)
    {
        if (RecycleBinTarget.Equals(action.Target, StringComparison.Ordinal))
        {
            _recycleBin.Empty();
            return Task.CompletedTask;
        }

        ct.ThrowIfCancellationRequested();
        try { FileSystemLinkGuard.EnsureNoLinks(action.Target ?? string.Empty); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new OperationPreconditionFailedException($"删除前路径检查未通过，尚未修改目标：{ex.Message}"); }
        ct.ThrowIfCancellationRequested();

        if (Directory.Exists(action.Target))
        {
            Directory.Delete(action.Target, recursive: true);
        }
        else if (File.Exists(action.Target))
        {
            ct.ThrowIfCancellationRequested();
            File.Delete(action.Target);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 垃圾清理：尽最大努力删除，跳过被进程占用/无权限的文件与目录；
    /// 未删掉的部分由 UI 重新测量并以「剩余体积」展示，不会让整批清理失败。
    /// </summary>
    private Task PurgeAsync(OperationAction action, CancellationToken ct, IProgress<OperationProgress>? progress)
    {
        if (RecycleBinTarget.Equals(action.Target, StringComparison.Ordinal))
        {
            _recycleBin.Empty();
            return Task.CompletedTask;
        }

        var target = action.Target;
        if (string.IsNullOrWhiteSpace(target))
        {
            return Task.CompletedTask;
        }

        var skipped = new PurgeSkipped();
        void ReportSkipped()
        {
            if (skipped.Count > 0)
                progress?.Report(new OperationProgress(Guid.Empty, OperationStage.Executing, 0, 1, "部分项目保留",
                    Warning: $"{target}：{skipped.Count} 个项目未删除；{string.Join("；", skipped.Samples)}"));
        }

        if (IsExcluded(target, action.ExcludedPaths)) return Task.CompletedTask;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(target); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Task.CompletedTask; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add(target, ex.Message);
            ReportSkipped();
            return Task.CompletedTask;
        }

        if (action.RequireFileTarget && attributes.HasFlag(FileAttributes.Directory))
            throw new OperationPreconditionFailedException($"原文件位置已变成目录，未执行清理，请重新扫描：{target}");
        if (action.ExpectedFileIdentity is { } expectedIdentity)
        {
            string identity;
            try { identity = _fileIdentity.GetIdentity(target); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw new OperationPreconditionFailedException($"无法核对文件身份，未执行清理：{target}；{error.Message}"); }
            if (identity != expectedIdentity) throw new OperationPreconditionFailedException($"原文件已被替换，未执行清理，请重新扫描：{target}");
        }
        var ancestryRoot = attributes.HasFlag(FileAttributes.Directory) ? target : Path.GetDirectoryName(Path.GetFullPath(target));
        for (var directory = ancestryRoot is null ? null : new DirectoryInfo(ancestryRoot); directory is not null; directory = directory.Parent)
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                skipped.Add(target, "路径包含目录链接，已保留");
                ReportSkipped();
                return Task.CompletedTask;
            }

        try
        {
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                PurgeDirectory(target, ct, action.ExcludedPaths, skipped);
            }
            else if (action.ExpectedFileIdentity is not null || File.Exists(target))
            {
                if (!IsExcluded(target, action.ExcludedPaths))
                {
                    if (action.ExpectedFileIdentity is { } expected)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if (!Native.FileIdentityNative.DeleteFileIfIdentityMatches(target, expected, ct))
                                throw new OperationPreconditionFailedException($"删除前文件身份、类型或祖先目录已变化，已保留，请重新扫描：{target}");
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        { skipped.Add(target, error.Message); }
                    }
                    else TryDeleteFile(target, ct, skipped);
                }
            }
        }
        finally { ReportSkipped(); }
        return Task.CompletedTask;
    }

    private sealed class PurgeSkipped
    {
        public int Count { get; private set; }
        public List<string> Samples { get; } = new();
        public void Add(string path, string reason)
        {
            Count++;
            if (Samples.Count < 5) Samples.Add($"{path}（{reason}）");
        }
    }

    private void PurgeDirectory(string root, CancellationToken ct, IReadOnlyList<string>? exclusions, PurgeSkipped skipped)
    {
        var pending = new Stack<string>();
        var visited = new List<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            if (IsExcluded(dir, exclusions)) continue;
            try
            {
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                {
                    skipped.Add(dir, "目录链接已保留");
                    continue;
                }
                FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped.Add(dir, ex.Message); continue; }
            visited.Add(dir);

            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsExcluded(entry.FullName, exclusions)) continue;
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                    else TryDeleteFile(entry.FullName, ct, skipped);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(dir, ex.Message);
                continue;
            }
        }

        // 自底向上删除空目录；被占用文件所在目录删除失败则保留
        foreach (var dir in visited.OrderByDescending(d => d.Length))
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                FileSystemLinkGuard.EnsureNoLinks(dir, requireExists: true);
                if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                if (_fileStreams.Enumerate(dir).Any(name => name != "::$DATA"))
                {
                    skipped.Add(dir, "目录包含未计量的备用数据流，已保留");
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                Directory.Delete(dir, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(dir, ex.Message);
            }
        }
    }

    private static bool IsExcluded(string path, IReadOnlyList<string>? exclusions)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        return exclusions?.Any(excluded =>
        {
            var root = Path.GetFullPath(excluded).TrimEnd(Path.DirectorySeparatorChar);
            return full.Equals(root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }) == true;
    }
    private static void TryDeleteFile(string path, CancellationToken ct, PurgeSkipped skipped)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add(path, ex.Message);
        }
    }

    private async Task MoveFileAsync(OperationAction action, CancellationToken ct, IProgress<OperationProgress>? progress)
    {
        try
        {
            await CopyAndVerifyAsync(action, ct, progress);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException(
                $"复制或校验权限不足：源 {action.Target}；目标 {action.NewPath}。请检查目录权限及安全软件拦截。", ex);
        }
        var source = action.Target!;
        if (!string.IsNullOrWhiteSpace(action.Sha256))
        {
            ReportFileStage(progress, ct, $"正在复查源文件内容：{source}");
            var currentHash = await ComputeSha256Async(source, ct);
            if (!string.Equals(currentHash, action.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"源文件在复制后发生变化，已保留源文件与目标副本，请检查后重新扫描：{source}");
            ReportFileStage(progress, ct, $"正在复查目标副本内容：{action.NewPath}");
            var targetHash = await ComputeSha256Async(action.NewPath!, ct);
            if (!string.Equals(targetHash, action.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"目标副本在发布后发生变化，已保留源文件，请检查后重新扫描：{action.NewPath}");
        }
        await VerifyAlternateStreamsAsync(source, action.NewPath!, ct, progress);
        ReportFileStage(progress, ct, $"正在移除已校验源文件：{source}");
        try
        {
            await VerifyPathExclusionsAsync(action, ct);
            FileSystemLinkGuard.EnsureNoLinks(source, requireExists: true);
            FileSystemLinkGuard.EnsureNoLinks(action.NewPath!, requireExists: true);
        }
        catch (Exception ex) when (ex is OperationPreconditionFailedException or IOException or UnauthorizedAccessException)
        { throw new IOException($"副本已保留，未删除源文件：{source}；{ex.Message}", ex); }
        ct.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(source);
        try
        {
            // Windows refuses to delete read-only files even when elevated.
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(source, attributes & ~FileAttributes.ReadOnly);
            File.Delete(source);
        }
        catch (Exception ex)
        {
            if (File.Exists(source))
                File.SetAttributes(source, attributes);
            if (ex is UnauthorizedAccessException)
                throw new UnauthorizedAccessException(
                    $"副本已校验，但无法删除源文件：{source}。请检查文件权限或退出占用该文件的软件。", ex);
            throw;
        }
    }

    private Task CopyFileAsync(OperationAction action, CancellationToken ct, IProgress<OperationProgress>? progress)
        => CopyAndVerifyAsync(action, ct, progress);

    /// <summary>
    /// 复制 + SHA-256 校验核心（MoveFile/CopyFile 共用）。
    /// 目标先落 .partial，校验通过才改名，防半成品被误用。
    /// </summary>
    private async Task CopyAndVerifyAsync(OperationAction action, CancellationToken ct, IProgress<OperationProgress>? progress)
    {
        var source = action.Target ?? throw new InvalidOperationException("缺少源路径");
        var destination = action.NewPath ?? throw new InvalidOperationException("缺少目标路径");

        ct.ThrowIfCancellationRequested();
        var sourceInfo = new FileInfo(source);
        var accessControl = FileSystemAclExtensions.GetAccessControl(sourceInfo, System.Security.AccessControl.AccessControlSections.Access);
        var creationTime = sourceInfo.CreationTimeUtc;
        var lastWriteTime = sourceInfo.LastWriteTimeUtc;
        var attributes = sourceInfo.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
        if (action.SizeBytes is long expectedSize && sourceInfo.Length != expectedSize)
            throw new IOException($"源文件大小在预检后发生变化：{source}");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partialPath = action.StagingPath ?? destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        var stagingPrefix = destination + ".";
        if (partialPath.Length != stagingPrefix.Length + 40 || !partialPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase)
            || !partialPath.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(partialPath[stagingPrefix.Length..^8], "N", out _))
            throw new IOException("文件暂存路径无效");
        if (File.Exists(partialPath) || Directory.Exists(partialPath)) throw new IOException("文件暂存位置已被占用，请重新生成迁移计划");
        try
        {

            var feedback = Stopwatch.StartNew();
            await Task.Run(() => SysMgr.Infra.Native.Kernel32Native.CopyFilePreservingStreams(source, partialPath, ct, (copied, total) =>
            {
                if (progress is null || (feedback.ElapsedMilliseconds < 200 && copied != total)) return;
                feedback.Restart();
                var percent = total <= 0 ? 100 : Math.Clamp(copied * 100.0 / total, 0, 100);
                progress.Report(new OperationProgress(Guid.Empty, OperationStage.Executing, 0, 1,
                    $"复制 {percent:F0}%（{copied:N0}/{total:N0} 字节）：{source}", copied, total));
            }), ct);

            // 校验目标哈希
            if (!string.IsNullOrEmpty(action.Sha256))
            {
                ReportFileStage(progress, ct, $"正在校验目标内容：{source}");
                var actual = await ComputeSha256Async(partialPath, ct);
                if (!string.Equals(actual, action.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"文件校验失败：{source}");
                }
            }

            await VerifyAlternateStreamsAsync(source, partialPath, ct, progress);
            ReportFileStage(progress, ct, $"正在保留文件属性与权限：{source}");
            File.SetCreationTimeUtc(partialPath, creationTime);
            File.SetLastWriteTimeUtc(partialPath, lastWriteTime);
            File.SetAttributes(partialPath, attributes == 0 ? FileAttributes.Normal : attributes);
            var targetAccess = new System.Security.AccessControl.FileSecurity();
            targetAccess.SetSecurityDescriptorSddlForm(
                accessControl.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access),
                System.Security.AccessControl.AccessControlSections.Access);
            targetAccess.SetAccessRuleProtection(accessControl.AreAccessRulesProtected, true);
            FileSystemAclExtensions.SetAccessControl(new FileInfo(partialPath), targetAccess);
            ReportFileStage(progress, ct, $"正在发布已校验副本：{destination}");
            File.Move(partialPath, destination, overwrite: false);
        }
        finally
        {
            try
            {
                if (File.Exists(partialPath))
                {
                    File.SetAttributes(partialPath, FileAttributes.Normal);
                    File.Delete(partialPath);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private Task DeleteRegistryAsync(OperationAction action)
    {
        if (action.Key is null)
        {
            throw new InvalidOperationException("DeleteRegistry 缺少键路径");
        }
        if (action.ValueName is not null)
        {
            _registry.DeleteValue(action.Key, action.ValueName);
        }
        else
        {
            _registry.DeleteKeyTree(action.Key);
        }
        return Task.CompletedTask;
    }

    private Task SetRegistry(OperationAction action)
    {
        if (action.Key is null || action.NewValue is null)
        {
            throw new InvalidOperationException("SetRegistry 缺少键路径或新值");
        }
        _registry.SetValue(action.Key, action.ValueName ?? string.Empty, action.NewValue);
        return Task.CompletedTask;
    }

    private Task StopService(OperationAction action)
    {
        _services.Stop(action.ServiceName ?? throw new InvalidOperationException("StopService 缺少服务名"));
        return Task.CompletedTask;
    }

    private Task DisableService(OperationAction action)
    {
        var name = action.ServiceName ?? throw new InvalidOperationException("DisableService 缺少服务名");
        _services.Stop(name);
        // Start=4 (Disabled)
        _registry.SetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{name}", "Start", "4");
        return Task.CompletedTask;
    }

    private Task DisableStartup(OperationAction action)
    {
        // V1 与 Run 键值删除同语义（目标=键路径，ValueName 携带值名）
        if (action.Target is null)
        {
            throw new InvalidOperationException("DisableStartup 缺少启动项目标");
        }
        _registry.DeleteValue(action.Target, action.ValueName ?? string.Empty);
        return Task.CompletedTask;
    }

    private Task DeleteScheduledTask(OperationAction action)
    {
        _tasks.DeleteTask(action.TaskPath ?? throw new InvalidOperationException("DeleteScheduledTask 缺少任务路径"));
        return Task.CompletedTask;
    }

    private Task KillProcessAsync(OperationAction action, CancellationToken ct)
    {
        var target = action.Target ?? throw new InvalidOperationException("KillProcess 缺少目标");
        var byPath = target.Contains(Path.DirectorySeparatorChar) || target.Contains(Path.AltDirectorySeparatorChar);
        var targetPath = byPath ? Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar) : null;
        var imageName = byPath ? null : NormalizeProcessImageName(target);

        var victims = _processes.Enumerate()
            .Where(p => byPath
                ? p.ExecutablePath is not null
                  && (Path.GetFullPath(p.ExecutablePath).Equals(targetPath, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFullPath(p.ExecutablePath).StartsWith(targetPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                : NormalizeProcessImageName(p.ProcessName).Equals(imageName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var victim in victims)
        {
            ct.ThrowIfCancellationRequested();
            _processes.Kill(victim.Id, entireProcessTree: true);
        }
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    private static string NormalizeProcessImageName(string image)
    {
        var name = Path.GetFileName(image);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private async Task RunExternalUninstallerAsync(OperationAction action, CancellationToken ct)
    {
        var commandLine = action.Target ?? throw new InvalidOperationException("缺少卸载命令行");

        // 经 cmd /c 兼容 "MsiExec.exe /X{...}" 等完整命令行写法
        var psi = new ProcessStartInfo("cmd.exe", $"/d /s /c \"{commandLine}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = false
        };
        using var process = Process.Start(psi)!;
        using var registration = ct.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 已退出
            }
        });

        await process.WaitForExitAsync(ct);
        // Windows Installer reports successful removal requiring a restart with these codes.
        if (process.ExitCode is not (0 or 1641 or 3010))
        {
            throw new InvalidOperationException($"卸载程序退出码：{process.ExitCode}");
        }
    }

    private Task CreateJunction(OperationAction action)
    {
        if (action.Target is null || action.NewPath is null)
        {
            throw new InvalidOperationException("CreateJunction 缺少源或目标路径");
        }
        _links.CreateJunction(action.Target, action.NewPath);
        return Task.CompletedTask;
    }

    private Task RedirectKnownFolder(OperationAction action)
    {
        if (action.Key is null || !Guid.TryParse(action.Key, out var folderId))
        {
            throw new InvalidOperationException("RedirectKnownFolder 缺少合法的 Known Folder ID");
        }
        if (action.NewValue is null)
        {
            throw new InvalidOperationException("RedirectKnownFolder 缺少新路径");
        }
        if (!KnownFolderPaths.AreEquivalent(action.NewValue, action.NewValue)
            || !KnownFolderPaths.AreEquivalent(_knownFolders.GetPath(folderId), action.OriginalValue))
            throw new OperationPreconditionFailedException("保存路径已变化或无法确认，请重新获取建议后再执行");
        _knownFolders.SetPath(folderId, action.NewValue);
        return Task.CompletedTask;
    }

    private Task SetStartupEnabled(OperationAction action)
    {
        // Key=StartupApproved 键路径，ValueName=启动项名，NewValue=12 字节 REG_BINARY 十六进制
        if (action.Key is null || action.NewValue is null)
        {
            throw new InvalidOperationException("SetStartupEnabled 缺少键路径或新状态");
        }
        _registry.SetBinaryValue(
            action.Key, action.ValueName ?? string.Empty, Convert.FromHexString(action.NewValue));
        return Task.CompletedTask;
    }

    private Task SetScheduledTaskEnabled(OperationAction action)
    {
        if (action.TaskPath is null || action.NewValue is null)
        {
            throw new InvalidOperationException("SetScheduledTaskEnabled 缺少任务路径或新状态");
        }
        _tasks.SetTaskEnabled(action.TaskPath, bool.Parse(action.NewValue));
        return Task.CompletedTask;
    }

    private Task Shred(OperationAction action)
    {
        // FR-SHRED-01/02：清只读/隐藏属性强制删除；按 ShredPasses 多遍覆写后删除，不可回滚
        if (action.Target is null)
        {
            throw new InvalidOperationException("Shred 缺少目标");
        }
        if (Directory.Exists(action.Target))
        {
            // 目录粉碎由模块层展开为逐文件 action；执行器拒绝裸目录目标
            throw new InvalidOperationException("Shred 不接受目录目标，须逐文件入队");
        }
        if (!File.Exists(action.Target))
        {
            return Task.CompletedTask;
        }

        // 强制删除前置：清只读/隐藏/系统属性
        var attributes = File.GetAttributes(action.Target);
        if ((attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
        {
            File.SetAttributes(action.Target, attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System));
        }

        var length = new FileInfo(action.Target).Length;
        if (length > 0)
        {
            var passes = action.ShredPasses is >= 1 ? action.ShredPasses.Value : 1;
            var buffer = new byte[(int)Math.Min(length, 1024 * 1024)];
            for (var pass = 0; pass < passes; pass++)
            {
                FillPassBuffer(buffer, pass, passes);
                using (var stream = new FileStream(
                    action.Target, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    var written = 0L;
                    while (written < length)
                    {
                        var chunk = (int)Math.Min(buffer.Length, length - written);
                        stream.Write(buffer, 0, chunk);
                        written += chunk;
                    }
                    stream.Flush(true);
                }
            }
        }
        File.Delete(action.Target);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 覆写数据模式（FR-SHRED-02）：1 遍=零写（快速）；
    /// 3 遍=0x00/0xFF/随机；7 遍参考 DoD 5220.22-M=0xF6/0x00/0xFF/随机/0x00/0xFF/随机。
    /// 末遍恒为随机。
    /// </summary>
    private static void FillPassBuffer(byte[] buffer, int pass, int totalPasses)
    {
        if (totalPasses >= 7)
        {
            switch (pass)
            {
                case 0: Array.Fill(buffer, (byte)0xF6); return;
                case 1: Array.Fill(buffer, (byte)0x00); return;
                case 2: Array.Fill(buffer, (byte)0xFF); return;
                case 4: Array.Fill(buffer, (byte)0x00); return;
                case 5: Array.Fill(buffer, (byte)0xFF); return;
                default: RandomNumberGenerator.Fill(buffer); return;
            }
        }
        if (totalPasses == 3)
        {
            switch (pass)
            {
                case 0: Array.Fill(buffer, (byte)0x00); return;
                case 1: Array.Fill(buffer, (byte)0xFF); return;
                default: RandomNumberGenerator.Fill(buffer); return;
            }
        }
        // 快速粉碎：1 遍零写
        Array.Fill(buffer, (byte)0x00);
    }

    private async Task VerifyAlternateStreamsAsync(string source, string target, CancellationToken ct, IProgress<OperationProgress>? progress)
    {
        ReportFileStage(progress, ct, $"正在核对备用数据流：{source}");
        var sourceStreams = _fileStreams.Enumerate(source).Where(name => name != "::$DATA").OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var targetStreams = _fileStreams.Enumerate(target).Where(name => name != "::$DATA").OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!sourceStreams.SequenceEqual(targetStreams, StringComparer.OrdinalIgnoreCase))
            throw new IOException($"备用数据流集合不一致，已保留源文件：{source}");
        foreach (var streamName in sourceStreams)
        {
            ReportFileStage(progress, ct, $"正在校验备用数据流 {streamName}：{source}");
            var originalHash = await ComputeSha256Async(source + streamName, ct);
            var copiedHash = await ComputeSha256Async(target + streamName, ct);
            if (!string.Equals(originalHash, copiedHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"备用数据流校验失败，已保留源文件：{source}{streamName}");
        }
    }

    private static void ReportFileStage(IProgress<OperationProgress>? progress, CancellationToken ct, string description)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Report(new OperationProgress(Guid.Empty, OperationStage.Executing, 0, 1, description));
        ct.ThrowIfCancellationRequested();
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            BufferSize = 1, Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, 128 * 1024), ct);
                if (read == 0) break;
                sha.AppendData(buffer, 0, read);
            }
            ct.ThrowIfCancellationRequested();
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }
}
