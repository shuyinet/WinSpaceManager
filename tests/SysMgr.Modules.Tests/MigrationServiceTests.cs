using SysMgr.Modules.Tests.Fakes;
using SysMgr.Core.Operations;
using SysMgr.Modules;
using SysMgr.Modules.Migration;
using SysMgr.Modules.Migration.Errors;
using Xunit;

namespace SysMgr.Modules.Tests;

public class MigrationServiceTests
{
    [Theory]
    [InlineData(@"\\?\C:\apps\worker.exe", @"C:\apps\worker.exe")]
    [InlineData(@"\\?\UNC\server\share\apps\worker.exe", @"\\server\share\apps\worker.exe")]
    public void ActivityComparisonNormalizesOnlySupportedExtendedPrefixes(string input, string expected)
        => Assert.Equal(expected, MigrationService.NormalizeActivityComparisonPath(input));

    [Theory]
    [InlineData(@"\\?\C:\apps.\worker.exe")]
    [InlineData(@"\\?\C:\apps \worker.exe")]
    [InlineData(@"\\?\C:\apps\..\worker.exe")]
    [InlineData(@"\\?\C:\apps/worker.exe")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume1\worker.exe")]
    [InlineData(@"\\.\PhysicalDrive0")]
    public void ActivityComparisonRejectsAmbiguousExtendedOrDevicePaths(string input)
        => Assert.Throws<ArgumentException>(() => MigrationService.NormalizeActivityComparisonPath(input));

    [Theory]
    [InlineData("process", "进程", false)]
    [InlineData("service", "服务", false)]
    [InlineData("task", "计划任务", false)]
    [InlineData("process", "进程", true)]
    [InlineData("service", "服务", true)]
    [InlineData("task", "计划任务", true)]
    public async Task ActivityQueryFailureBlocksInitialOrFinalPrecheck(string kind, string phase, bool late)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var retained = ws.CreateFile("source/data.txt", "source retained");
        var queries = new FailingActivityQueries(kind, late ? 2 : 1);
        var service = new MigrationService(queries, queries, queries);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], Path.Combine(ws.Root, "target"), true, true);
        if (!late)
        {
            var validation = await service.ValidateAsync(request, null, CancellationToken.None);
            Assert.False(validation.CanMigrate);
            Assert.Contains(validation.Issues, issue => issue.Contains("无法完整读取" + phase) && issue.Contains("query failed"));
        }
        var error = await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(request, null, CancellationToken.None));
        Assert.Contains(error.Issues, issue => issue.Contains("无法完整读取" + phase) && issue.Contains("query failed"));
        Assert.Empty(context.Queue.Plans);
        Assert.False(Directory.Exists(request.Destination));
        Assert.Equal("source retained", File.ReadAllText(retained));
    }

    private sealed class FailingActivityQueries(string kind, int failAt) : SysMgr.Core.SystemAccess.IProcessQuery,
        SysMgr.Core.SystemAccess.IServiceQuery, SysMgr.Core.SystemAccess.ITaskQuery
    {
        private int _calls;
        private void Check(string query)
        {
            if (query != kind || ++_calls < failAt) return;
            if (kind == "process") throw new System.ComponentModel.Win32Exception("query failed");
            if (kind == "service") throw new UnauthorizedAccessException("query failed");
            throw new IOException("query failed");
        }
        IReadOnlyCollection<SysMgr.Core.SystemAccess.ProcessInfo> SysMgr.Core.SystemAccess.IProcessQuery.Enumerate() { Check("process"); return []; }
        public IReadOnlyCollection<SysMgr.Core.SystemAccess.ServiceInfo> EnumerateServices() { Check("service"); return []; }
        IReadOnlyCollection<SysMgr.Core.SystemAccess.ScheduledTaskInfo> SysMgr.Core.SystemAccess.ITaskQuery.Enumerate() { Check("task"); return []; }
        public void Kill(int processId, bool entireProcessTree) => throw new NotSupportedException();
        public void Stop(string serviceName) => throw new NotSupportedException();
        public void DeleteTask(string taskPath) => throw new NotSupportedException();
        public void SetTaskEnabled(string taskPath, bool enabled) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("process", "1 个进程")]
    [InlineData("service", "1 个未停止服务")]
    [InlineData("task", "1 个已启用任务")]
    [InlineData("task-unresolved", "1 个已启用任务")]
    [InlineData("process-relative", "1 个进程")]
    [InlineData("service-relative", "1 个未停止服务")]
    [InlineData("task-relative", "1 个已启用任务")]
    [InlineData("task-mixed-relative", "1 个已启用任务")]
    public async Task MissingActivityPathsRemainExplicitInPreviewAndExecutionWarnings(string kind, string countText)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var retained = ws.CreateFile("source/data.txt", "source retained");
        var processes = new FakeProcessQuery();
        var services = new FakeServiceQuery();
        var tasks = new FakeTaskQuery();
        if (kind == "process") processes.Processes.Add(new(12, "unknown", null));
        if (kind == "process-relative") processes.Processes.Add(new(13, "worker", "worker.exe"));
        if (kind == "service-relative") services.Services.Add(new("relative", "Relative", "worker.exe --background", SysMgr.Core.SystemAccess.ServiceState.Running));
        if (kind == "task-relative") tasks.Tasks.Add(new("\\Relative", "Relative", "worker.exe", true));
        if (kind == "task-mixed-relative")
        {
            var outside = Path.Combine(ws.Root, "outside.exe");
            tasks.Tasks.Add(new("\\Mixed", "Mixed", outside, true, ExecutablePaths: [outside, "worker.exe"]));
        }
        if (kind == "service")
        {
            services.Services.Add(new("unknown", "Unknown", null, SysMgr.Core.SystemAccess.ServiceState.Running));
            services.Services.Add(new("stopped", "Stopped", null, SysMgr.Core.SystemAccess.ServiceState.Stopped));
        }
        if (kind == "task")
        {
            tasks.Tasks.Add(new("\\Unknown", "Unknown", "", true));
            tasks.Tasks.Add(new("\\Disabled", "Disabled", "", false));
        }
        if (kind == "task-unresolved")
        {
            var outside = Path.Combine(ws.Root, "outside.exe");
            tasks.Tasks.Add(new("\\Mixed", "Mixed", outside, true, ExecutablePaths: [outside], HasUnresolvedActions: true));
            tasks.Tasks.Add(new("\\Disabled", "Disabled", outside, false, ExecutablePaths: [outside], HasUnresolvedActions: true));
        }
        var context = new FakeModuleContext();
        var service = new MigrationService(processes, services, tasks);
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], Path.Combine(ws.Root, "target"), true, true);
        var validation = await service.ValidateAsync(request, null, CancellationToken.None);
        Assert.True(validation.CanMigrate);
        Assert.Contains(validation.Warnings, warning => warning.Contains("运行检测不完整") && warning.Contains(countText));
        var result = await service.EnqueueMigrationAsync(request, null, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains(countText, Assert.Single(result.Warnings!.Where(warning => warning.Contains("运行检测不完整"))));
        Assert.Contains(countText, Assert.Single(context.Queue.Plans).Description);
        Assert.Equal("source retained", File.ReadAllText(retained));
        Assert.Empty(processes.Killed);
        Assert.Empty(services.Stopped);
        Assert.Empty(tasks.EnabledChanges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EquivalentFilePathsAreCountedAndPlannedOnce(bool parentAlias)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source/data.txt", "one file");
        var sourceDirectory = Path.GetDirectoryName(source)!;
        ws.CreateDirectory("source/sub");
        var alias = parentAlias ? sourceDirectory + @"\sub\..\data.txt" : sourceDirectory + @"\.\data.txt";
        var destination = ws.CreateDirectory("target");
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var request = FileRequest([source, alias, source.ToUpperInvariant()], destination);
        var validation = await service.ValidateAsync(request, null, CancellationToken.None);
        Assert.True(validation.CanMigrate, string.Join("; ", validation.Issues));
        Assert.Equal(new FileInfo(source).Length, validation.RequiredBytes);
        var result = await service.EnqueueMigrationAsync(request, null, CancellationToken.None);
        Assert.True(result.Success);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions.Where(action => action.Kind is ActionKind.CopyFile or ActionKind.MoveFile));
        Assert.Equal(Path.GetFullPath(source), action.Target, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(destination, "data.txt"), action.NewPath);
        Assert.Equal("one file", File.ReadAllText(source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    [Theory]
    [InlineData(MigrationKind.File, "")]
    [InlineData(MigrationKind.File, "relative/data.txt")]
    [InlineData(MigrationKind.File, @"C:data.txt")]
    [InlineData(MigrationKind.File, @"\data.txt")]
    [InlineData(MigrationKind.Folder, " ")]
    [InlineData(MigrationKind.Folder, ".")]
    [InlineData(MigrationKind.Folder, @"C:folder")]
    [InlineData(MigrationKind.Folder, @"\folder")]
    public async Task RelativeOrEmptySourcesFailPrecheckAndNeverReachQueue(MigrationKind kind, string source)
    {
        using var ws = new TempWorkspace();
        var retained = ws.CreateFile("retained.txt", "unchanged");
        var destination = Path.Combine(ws.Root, "not-created");
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), kind, [source], destination, false, false);
        var validation = await service.ValidateAsync(request, null, CancellationToken.None);
        Assert.False(validation.CanMigrate);
        Assert.Contains(validation.Issues, issue => issue.Contains("源位置必须为绝对路径"));
        var failure = await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(request, null, CancellationToken.None));
        Assert.Contains(failure.Issues, issue => issue.Contains("源位置必须为绝对路径"));
        Assert.Empty(context.Queue.Plans);
        Assert.False(Directory.Exists(destination));
        Assert.Equal("unchanged", File.ReadAllText(retained));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConflictSearchHonorsCancellationBeforeAndDuringLookup(bool duringLookup)
    {
        using var cancellation = new CancellationTokenSource();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var calls = 0;
        if (!duringLookup) cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => MigrationService.ResolveConflict(@"F:\target\data.txt", reserved,
            cancellation.Token, _ =>
            {
                if (++calls == 5000) cancellation.Cancel();
                return calls < 5000;
            }));
        Assert.Equal(duringLookup ? 5000 : 0, calls);
        Assert.Empty(reserved);
    }

    [Fact]
    public void ConflictSearchDoesNotTreatAccessFailureAsAvailableDestination()
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Throws<UnauthorizedAccessException>(() => MigrationService.ResolveConflict(@"F:\target\data.txt", reserved,
            CancellationToken.None, _ => throw new UnauthorizedAccessException("lookup failed")));
        Assert.Empty(reserved);
    }

    [Fact]
    public async Task FileConflictSearchPreservesExistingFilesDirectoriesAndBatchReservations()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source/data.txt", "source retained");
        var destination = ws.CreateDirectory("target");
        var existing = ws.CreateFile("target/data.txt", "target retained");
        var directory = ws.CreateDirectory("target/data (1).txt");
        var other = ws.CreateFile("other/data.txt", "second source retained");
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var result = await service.EnqueueMigrationAsync(FileRequest([source, other], destination), null, CancellationToken.None);
        Assert.True(result.Success);
        var paths = Assert.Single(context.Queue.Plans).Actions.Where(action => action.Kind is ActionKind.MoveFile or ActionKind.CopyFile)
            .Select(action => action.NewPath).ToArray();
        Assert.Equal(new[] { Path.Combine(destination, "data (2).txt"), Path.Combine(destination, "data (3).txt") }, paths);
        Assert.Equal("target retained", File.ReadAllText(existing));
        Assert.True(Directory.Exists(directory));
        Assert.Equal("source retained", File.ReadAllText(source));
        Assert.Equal("second source retained", File.ReadAllText(other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JunctionRecoveryReportsVerifiedBytesAndToleratesObserverFailure(bool observerFails)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var file = ws.CreateFile("source/application.dat", new string('x', 1024 * 1024));
        var target = Path.Combine(ws.Root, "target");
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        Assert.True((await service.EnqueueMigrationAsync(new(Guid.NewGuid(), MigrationKind.Folder, [source], target, true, true), null, CancellationToken.None)).Success);
        var plan = Assert.Single(context.Queue.Plans);
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new SysMgr.Infra.FileStreamQuery(), fileIdentity: new SysMgr.Infra.FileIdentityQuery(),
            fileCopy: new SysMgr.Infra.WindowsFileCopy(), directoryStreamCopy: new SysMgr.Infra.DirectoryStreamCopy());
        var executor = new SysMgr.Infra.WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), new SysMgr.Infra.LinkManager(), null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        Assert.True((await queue.EnqueueAsync(plan, null, CancellationToken.None)).Success);
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var restored = await queue.RestoreAsync(plan.PlanId, new RecoveryObserver(value =>
        {
            reports.Add(value);
            if (observerFails) throw new IOException("observer failed");
        }), CancellationToken.None);
        Assert.True(restored.Success, string.Join("; ", restored.Conflicts));
        Assert.All(reports, value => Assert.Equal(plan.PlanId, value.PlanId));
        Assert.Contains(reports, value => value.Stage == SysMgr.Core.Queue.OperationStage.RollingBack
            && value.BytesTransferred == 1024 * 1024 && value.TotalBytes == 1024 * 1024
            && value.CurrentActionDescription!.Contains("正在校验恢复副本"));
        Assert.Equal(SysMgr.Core.Queue.OperationStage.Done, reports.Last().Stage);
        Assert.Equal("恢复完成", reports.Last().CurrentActionDescription);
        Assert.Equal(new string('x', 1024 * 1024), File.ReadAllText(file));
        Assert.False(Directory.Exists(target));
    }

    private sealed class RecoveryObserver(Action<SysMgr.Core.Queue.OperationProgress> report) : IProgress<SysMgr.Core.Queue.OperationProgress>
    {
        public void Report(SysMgr.Core.Queue.OperationProgress value) => report(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JunctionRecoveryPreservesPreexistingDestinationData(bool nestedFile)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/shared");
        var file = ws.CreateFile(nestedFile ? "source/shared/app.bin" : "source/app.bin", "application");
        File.WriteAllText(file + ":metadata", "file metadata");
        var target = ws.CreateDirectory("target");
        var kept = new[] { ws.CreateFile("target/user.txt", "root user data"), ws.CreateFile("target/shared/keep.txt", "shared user data"),
            ws.CreateFile("target/unrelated/nested/keep.txt", "unrelated user data") };
        File.WriteAllText(target + ":user", "existing directory stream");
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        Assert.True((await service.EnqueueMigrationAsync(new(Guid.NewGuid(), MigrationKind.Folder, [source], target, true, true), null, CancellationToken.None)).Success);
        var plan = Assert.Single(context.Queue.Plans);
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new SysMgr.Infra.FileStreamQuery(), fileIdentity: new SysMgr.Infra.FileIdentityQuery(),
            fileCopy: new SysMgr.Infra.WindowsFileCopy(), directoryStreamCopy: new SysMgr.Infra.DirectoryStreamCopy());
        var executor = new SysMgr.Infra.WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), new SysMgr.Infra.LinkManager(), null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var executed = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(executed.Success, executed.Error);
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.True(restored.Success, string.Join("; ", restored.Conflicts));
        Assert.False(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal("application", File.ReadAllText(file));
        Assert.Equal("file metadata", File.ReadAllText(file + ":metadata"));
        Assert.Equal("root user data", File.ReadAllText(kept[0]));
        Assert.Equal("shared user data", File.ReadAllText(kept[1]));
        Assert.Equal("unrelated user data", File.ReadAllText(kept[2]));
        Assert.Equal("existing directory stream", File.ReadAllText(target + ":user"));
    }

    [Theory]
    [InlineData("changed-file")]
    [InlineData("new-file")]
    [InlineData("new-directory")]
    [InlineData("new-directory-stream")]
    [InlineData("changed-directory-stream")]
    [InlineData("changed-file-stream")]
    [InlineData("missing-file")]
    [InlineData("missing-directory")]
    [InlineData("replaced-directory")]
    public async Task ChangedMovedContentKeepsWorkingJunctionUntilRecoveryCanProceed(string mode)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/empty");
        var file = ws.CreateFile("source/data", "original");
        File.WriteAllText(file + ":metadata", "original metadata");
        File.WriteAllText(source + ":payload", "original directory stream");
        var target = Path.Combine(ws.Root, "target");
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        Assert.True((await service.EnqueueMigrationAsync(new(Guid.NewGuid(), MigrationKind.Folder, [source], target, true, true), null, CancellationToken.None)).Success);
        var plan = Assert.Single(context.Queue.Plans);
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new SysMgr.Infra.FileStreamQuery(), fileIdentity: new SysMgr.Infra.FileIdentityQuery(),
            fileCopy: new SysMgr.Infra.WindowsFileCopy(), directoryStreamCopy: new SysMgr.Infra.DirectoryStreamCopy());
        var executor = new SysMgr.Infra.WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), new SysMgr.Infra.LinkManager(), null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        var targetFile = Path.Combine(target, "data");
        switch (mode)
        {
            case "changed-file": File.WriteAllText(targetFile, "updated app"); break;
            case "new-file": File.WriteAllText(Path.Combine(target, "user.txt"), "new user content"); break;
            case "new-directory": Directory.CreateDirectory(Path.Combine(target, "new-user-directory")); break;
            case "new-directory-stream": File.WriteAllText(target + ":user", "new user stream"); break;
            case "changed-directory-stream": File.WriteAllText(target + ":payload", "updated directory stream"); break;
            case "changed-file-stream": File.WriteAllText(targetFile + ":metadata", "updated file stream"); break;
            case "missing-file": File.Delete(targetFile); break;
            case "missing-directory":
            case "replaced-directory":
                Assert.StartsWith(ws.Root + Path.DirectorySeparatorChar, Path.GetFullPath(Path.Combine(target, "empty")));
                Directory.Move(Path.Combine(target, "empty"), Path.Combine(ws.Root, "held-empty"));
                if (mode == "replaced-directory") Directory.CreateDirectory(Path.Combine(target, "empty"));
                break;
        }
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.False(restored.Success);
        Assert.Contains(restored.Conflicts, conflict => conflict.Contains("联接恢复预检失败"));
        Assert.True(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
        if (mode == "missing-file") Assert.False(File.Exists(file));
        else Assert.Equal(mode == "changed-file" ? "updated app" : "original", File.ReadAllText(file));
        if (mode == "changed-file")
            Assert.DoesNotContain(":metadata:$DATA", new SysMgr.Infra.FileStreamQuery().Enumerate(file));
        else if (mode != "missing-file") Assert.Equal(mode == "changed-file-stream" ? "updated file stream" : "original metadata", File.ReadAllText(file + ":metadata"));
        Assert.Equal(mode == "changed-directory-stream" ? "updated directory stream" : "original directory stream", File.ReadAllText(source + ":payload"));
        if (mode == "new-file") { Assert.Equal("new user content", File.ReadAllText(Path.Combine(source, "user.txt"))); File.Delete(Path.Combine(target, "user.txt")); }
        if (mode == "new-directory") { Assert.True(Directory.Exists(Path.Combine(source, "new-user-directory"))); Directory.Delete(Path.Combine(target, "new-user-directory"), false); }
        if (mode == "new-directory-stream") { Assert.Equal("new user stream", File.ReadAllText(source + ":user")); File.Delete(target + ":user"); }
        if (mode is "changed-file" or "missing-file") { File.WriteAllText(targetFile, "original"); File.WriteAllText(targetFile + ":metadata", "original metadata"); }
        if (mode is "missing-directory" or "replaced-directory")
        {
            if (mode == "replaced-directory") Directory.Delete(Path.Combine(target, "empty"), false);
            Assert.StartsWith(ws.Root + Path.DirectorySeparatorChar, Path.GetFullPath(Path.Combine(target, "empty")));
            Directory.Move(Path.Combine(ws.Root, "held-empty"), Path.Combine(target, "empty"));
        }
        if (mode == "changed-file-stream") File.WriteAllText(targetFile + ":metadata", "original metadata");
        if (mode == "changed-directory-stream") File.WriteAllText(target + ":payload", "original directory stream");
        var retry = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.True(retry.Success, string.Join("; ", retry.Conflicts));
        Assert.False(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(Directory.Exists(target));
        Assert.Equal("original", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task DirectoryStreamMoveRestoresAllContentAfterDestructivePhaseInterruption(bool afterTree, bool cancel, bool conflict)
    {
        using var ws = new TempWorkspace();
        using var cancellation = new CancellationTokenSource();
        var source = ws.CreateDirectory("source");
        var child = ws.CreateDirectory("source/empty");
        var file = ws.CreateFile("source/data.bin", "ordinary content");
        File.WriteAllText(file + ":metadata", "file stream");
        File.WriteAllText(source + ":root", "root stream");
        File.WriteAllText(child + ":child", "child stream");
        var destination = Path.Combine(ws.Root, "target");
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, false, true);
        Assert.True((await service.EnqueueMigrationAsync(request, null, CancellationToken.None)).Success);
        var plan = Assert.Single(context.Queue.Plans);
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new SysMgr.Infra.FileStreamQuery(), fileIdentity: new SysMgr.Infra.FileIdentityQuery(),
            fileCopy: new SysMgr.Infra.WindowsFileCopy(), directoryStreamCopy: new SysMgr.Infra.DirectoryStreamCopy());
        var native = new SysMgr.Infra.WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var executor = new InterruptAfterAction(native, afterTree ? ActionKind.RemoveEmptyDirectoryTree : ActionKind.RemoveVerifiedDirectoryStreams,
            () =>
            {
                if (conflict)
                {
                    Directory.CreateDirectory(source);
                    File.WriteAllText(Path.Combine(source, "user.txt"), "user content");
                    File.WriteAllText(source + ":user", "user stream");
                }
                if (cancel) { cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); }
                throw new IOException("injected destructive-phase failure");
            });
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor,
            new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var result = await queue.EnqueueAsync(plan, null, cancellation.Token);
        Assert.True(executor.Interrupted);
        Assert.False(result.Success);
        if (conflict)
        {
            Assert.True(result.RequiresManualRecovery);
            Assert.Equal("user content", File.ReadAllText(Path.Combine(source, "user.txt")));
            Assert.Equal("user stream", File.ReadAllText(source + ":user"));
            Assert.Equal("root stream", File.ReadAllText(destination + ":root"));
            Assert.DoesNotContain(":root:$DATA", new SysMgr.Infra.FileStreamQuery().Enumerate(source));
        }
        else Assert.Equal("root stream", File.ReadAllText(source + ":root"));
        Assert.Equal("child stream", File.ReadAllText(child + ":child"));
        Assert.Equal("ordinary content", File.ReadAllText(file));
        Assert.Equal("file stream", File.ReadAllText(file + ":metadata"));
        Assert.Equal(conflict, Directory.Exists(destination));
    }

    private sealed class InterruptAfterAction(IOperationExecutor inner, ActionKind kind, Action interrupt) : IOperationExecutor
    {
        public bool Interrupted { get; private set; }
        public async Task ExecuteAsync(OperationAction action, IProgress<SysMgr.Core.Queue.OperationProgress>? progress, CancellationToken ct)
        {
            await inner.ExecuteAsync(action, progress, ct);
            if (!Interrupted && action.Kind == kind) { Interrupted = true; interrupt(); }
        }
    }

    [Theory]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("changed")]
    [InlineData("target-stream")]
    public async Task PreviewDirectoryStreamChangesPreventQueueSubmission(string mode)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var destination = Path.Combine(ws.Root, "target");
        if (mode != "added") File.WriteAllText(source + ":payload", "original");
        var context = new FakeModuleContext();
        context.TrustStub.PreviewHandler = (_, _) =>
        {
            if (mode == "removed") File.Delete(source + ":payload");
            else if (mode == "target-stream")
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(destination + ":user", "user target content");
            }
            else File.WriteAllText(source + ":payload", "modified");
            return Task.FromResult(new SysMgr.Core.Trust.PreviewResult(true, [], null));
        };
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
            new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, false, false), null, CancellationToken.None));
        Assert.Single(context.TrustStub.PreviewPlans);
        Assert.Empty(context.Queue.Plans);
        if (mode == "target-stream") Assert.Equal("user target content", File.ReadAllText(destination + ":user"));
        else Assert.False(Directory.Exists(destination));
        if (mode != "removed") Assert.Equal(mode is "added" or "changed" ? "modified" : "original", File.ReadAllText(source + ":payload"));
    }

    [Theory]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("changed")]
    public async Task DirectoryStreamFinalPlanCheckRejectsChanges(string mode)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = Path.Combine(ws.Root, "target");
        if (mode != "added") File.WriteAllText(source + ":payload", "original");
        var service = new MigrationService();
        var action = await service.BuildDirectoryStreamActionAsync(source, target, CancellationToken.None);
        OperationAction[] actions = action is null ? [] : [action];
        await service.VerifyDirectoryStreamPlanAsync(source, ["."], actions, CancellationToken.None);
        if (mode == "removed") File.Delete(source + ":payload");
        else File.WriteAllText(source + ":payload", "modified");
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.VerifyDirectoryStreamPlanAsync(source, ["."], actions, CancellationToken.None));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public async Task DirectoryStreamActionBuilderProducesVerifiedSizeAndHashes()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = ws.CreateDirectory("target");
        var service = new MigrationService();
        Assert.Null(await service.BuildDirectoryStreamActionAsync(source, target, CancellationToken.None));
        File.WriteAllBytes(source + ":one", new byte[17]);
        File.WriteAllBytes(source + ":two", new byte[31]);
        var action = await service.BuildDirectoryStreamActionAsync(source, target, CancellationToken.None);
        Assert.NotNull(action);
        Assert.Equal(ActionKind.CopyDirectoryStreams, action.Kind);
        Assert.Equal(48, action.SizeBytes);
        var hashes = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(action.OriginalValue!)!;
        Assert.Equal(2, hashes.Count);
        Assert.True(await new SysMgr.Infra.DirectoryStreamCopy().MatchesAsync(source, hashes, CancellationToken.None));
        Assert.Empty(new SysMgr.Infra.FileStreamQuery().Enumerate(target).Where(name => name != "::$DATA"));
    }

    [Fact]
    public void DirectoryStreamBudgetCountsRootAndEmptyChildSeparately()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var child = ws.CreateDirectory("source/child");
        File.WriteAllBytes(source + ":first", new byte[1]);
        File.WriteAllBytes(source + ":second", new byte[4097]);
        File.WriteAllBytes(child + ":third", new byte[2]);
        var budget = new MigrationService().MeasureDirectoryStreams(source, 4096, CancellationToken.None);
        Assert.Equal(4100, budget.Logical);
        Assert.Equal(16384, budget.Allocated);
        var file = ws.CreateFile("source/data", "abc");
        File.WriteAllBytes(file + ":payload", new byte[4]);
        var destination = Path.Combine(ws.Root, "target");
        var total = new MigrationService().MeasureRequiredBytes([new MigratedFileEntry(file, Path.Combine(destination, "data"), 3, null)],
            4096, CancellationToken.None, new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, false, false));
        Assert.Equal(4107, total.Logical);
        Assert.Equal(24576, total.Allocated);
        Assert.Throws<IOException>(() => new MigrationService().MeasureDirectoryStreams(source, 0, CancellationToken.None));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("ancestor")]
    [InlineData("folder-child")]
    [InlineData("prefix-sibling")]
    public async Task ExclusionsAddedDuringPreviewAreRecheckedBeforeMigrationSubmission(string mode)
    {
        using var ws = new TempWorkspace();
        var sourceDirectory = ws.CreateDirectory("source");
        var file = ws.CreateFile("source/data", "source content");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        var context = new FakeModuleContext { Config = config };
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var destination = Path.Combine(ws.Root, "target");
        var request = mode == "folder-child"
            ? new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [sourceDirectory], destination, false, true)
            : FileRequest([file], destination);
        var excluded = mode == "ancestor" ? sourceDirectory : mode == "prefix-sibling" ? file + "-other" : file;
        context.TrustStub.PreviewHandler = async (_, token) =>
        {
            await config.UpdateAsync("app", new { ExcludePaths = excluded }, token);
            return new SysMgr.Core.Trust.PreviewResult(true, [], null);
        };
        if (mode == "prefix-sibling")
        {
            Assert.True((await service.EnqueueMigrationAsync(request, null, CancellationToken.None)).Success);
            Assert.Single(context.Queue.Plans);
        }
        else
        {
            var error = await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(request, null, CancellationToken.None));
            Assert.Contains(error.Issues, issue => issue.Contains("被加入排除范围"));
            Assert.Empty(context.Queue.Plans);
        }
        Assert.Single(context.TrustStub.PreviewPlans);
        Assert.Equal("source content", File.ReadAllText(file));
        Assert.False(Directory.Exists(destination));
    }

    [Theory]
    [InlineData("正在复核空间与目标结构")]
    [InlineData("正在复核源文件与目录")]
    [InlineData("准备检查完成")]
    public async Task CancellationFromFinalPreparationPhaseNeverSubmitsPlan(string phase)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "source content");
        var target = Path.Combine(ws.Root, "target");
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var observed = false;
        var progress = new ImmediateProgress(value =>
        {
            if (value.CurrentActionDescription?.Contains(phase) != true) return;
            observed = true;
            cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EnqueueMigrationAsync(
            FileRequest([source], target), progress, cancellation.Token));
        Assert.True(observed);
        Assert.Empty(context.Queue.Plans);
        Assert.False(Directory.Exists(target));
        Assert.Equal("source content", File.ReadAllText(source));
    }

    [Fact]
    public async Task FinalDestinationCheckRejectsDanglingDirectoryLink()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "source content");
        var destination = ws.CreateDirectory("destination");
        var collision = Path.Combine(destination, "source.txt");
        var linkTarget = ws.CreateDirectory("link-target");
        var linked = false;
        var progress = new ImmediateProgress(_ =>
        {
            if (linked) return;
            new SysMgr.Infra.LinkManager().CreateJunction(collision, linkTarget);
            linked = true;
            Directory.Delete(linkTarget);
        });
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        try
        {
            await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
                FileRequest([source], destination), progress, CancellationToken.None));
            Assert.True(linked);
            Assert.False(File.Exists(collision));
            Assert.False(Directory.Exists(linkTarget));
            Assert.True(File.GetAttributes(collision).HasFlag(FileAttributes.ReparsePoint));
            Assert.Empty(context.Queue.Plans);
            Assert.Equal("source content", File.ReadAllText(source));
        }
        finally { if (linked) Directory.Delete(collision); }
    }

    [Theory]
    [InlineData("root-file")]
    [InlineData("child-file")]
    [InlineData("root-link")]
    public async Task EmptyFolderMigrationRechecksDestinationStructureBeforeSubmission(string change)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/empty");
        var destination = Path.Combine(ws.Root, "destination");
        var external = ws.CreateDirectory("external");
        var kept = ws.CreateFile("external/keep", "external content");
        var checks = 0;
        var linked = false;
        var service = new MigrationService(null, null, null, null, _ =>
        {
            if (++checks == 2)
            {
                if (change == "root-file") File.WriteAllText(destination, "new root content");
                else if (change == "child-file")
                {
                    Directory.CreateDirectory(destination);
                    File.WriteAllText(Path.Combine(destination, "empty"), "new child content");
                }
                else { new SysMgr.Infra.LinkManager().CreateJunction(destination, external); linked = true; }
            }
            return long.MaxValue;
        }, _ => 1);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        try
        {
            await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
                new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, false, true), null, CancellationToken.None));
            Assert.Equal(2, checks);
            Assert.Empty(context.Queue.Plans);
            Assert.True(Directory.Exists(Path.Combine(source, "empty")));
            Assert.Equal("external content", File.ReadAllText(kept));
            if (change == "root-file") Assert.Equal("new root content", File.ReadAllText(destination));
            if (change == "child-file") Assert.Equal("new child content", File.ReadAllText(Path.Combine(destination, "empty")));
        }
        finally { if (linked) Directory.Delete(destination); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateFolderTargetDuringPlanPreparationIsRejectedWithoutRenaming(bool directory)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var file = ws.CreateFile("source/data", "source content");
        var target = Path.Combine(ws.Root, "target");
        var collision = Path.Combine(target, "data");
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue, _ => 1, _ =>
        {
            Directory.CreateDirectory(target);
            if (directory) Directory.CreateDirectory(collision);
            else File.WriteAllText(collision, "new content");
            return new DirectoryMetadata(DateTime.UtcNow, DateTime.UtcNow, "D:(A;;FA;;;SY)", false);
        });
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
            new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], target, false, true), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        Assert.Empty(context.TrustStub.PreviewPlans);
        Assert.Equal("source content", File.ReadAllText(file));
        if (directory) Assert.True(Directory.Exists(collision));
        else Assert.Equal("new content", File.ReadAllText(collision));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DestinationAppearingAfterPreviewRejectsCopyOrMoveSubmission(bool move, bool directory)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "source content");
        var target = ws.CreateDirectory("target");
        var collision = Path.Combine(target, "source.txt");
        var changed = false;
        var progress = new ImmediateProgress(_ =>
        {
            if (changed) return;
            changed = true;
            if (directory) Directory.CreateDirectory(collision);
            else File.WriteAllText(collision, "new content");
        });
        var service = new MigrationService();
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
            FileRequest([source], target) with { DeleteSourceAfterVerify = move }, progress, CancellationToken.None));
        Assert.True(changed);
        Assert.Single(context.TrustStub.PreviewPlans);
        Assert.Empty(context.Queue.Plans);
        Assert.Equal("source content", File.ReadAllText(source));
        if (directory) Assert.True(Directory.Exists(collision));
        else Assert.Equal("new content", File.ReadAllText(collision));
    }

    [Fact]
    public async Task PreparationUsesSubmittedSourceSnapshotWhenCallerChangesList()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var outside = ws.CreateFile("outside.txt", "keep outside");
        var sources = new List<string> { source };
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var changed = false;
        var progress = new ImmediateProgress(_ =>
        {
            if (changed) return;
            changed = true;
            sources.Clear();
            sources.Add(outside);
        });
        var result = await service.EnqueueMigrationAsync(FileRequest(sources, Path.Combine(ws.Root, "target")), progress, CancellationToken.None);
        Assert.True(changed);
        Assert.True(result.Success);
        var fileAction = Assert.Single(Assert.Single(context.Queue.Plans).Actions.Where(action => action.Kind is ActionKind.MoveFile or ActionKind.CopyFile));
        Assert.Equal(source, fileAction.Target);
        Assert.DoesNotContain(context.Queue.Plans[0].Actions, action => action.Target == outside);
        Assert.Equal("keep outside", File.ReadAllText(outside));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrecheckWarningsReachPreviewAndDoNotReplaceQueueRecoveryState(bool success)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source/file.txt", "data");
        var destination = ws.CreateDirectory("destination");
        ws.CreateFile("destination/file.txt", "existing");
        var recovery = Guid.NewGuid();
        var expected = new SysMgr.Core.Queue.OperationResult(Guid.NewGuid(), success, TimeSpan.FromSeconds(2),
            success ? null : "execution failed", recovery, ["queue warning"], RequiresManualRecovery: !success);
        var queue = new FixedMigrationResultQueue(expected);
        var context = new FakeModuleContext { OpQueue = queue };
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var result = await service.EnqueueMigrationAsync(FileRequest([source], destination), null, CancellationToken.None);
        Assert.Contains("迁移不释放该盘空间", Assert.Single(context.TrustStub.PreviewPlans).Description);
        Assert.Contains("将改名避免覆盖", context.TrustStub.PreviewPlans[0].Description);
        Assert.Contains(result.Warnings!, warning => warning.Contains("迁移不释放该盘空间"));
        Assert.Contains(result.Warnings!, warning => warning.Contains("将改名避免覆盖"));
        Assert.Contains("queue warning", result.Warnings!);
        Assert.Equal("queue warning", result.Warnings![0]);
        Assert.Equal(expected with { Warnings = result.Warnings }, result);
        Assert.Equal("existing", File.ReadAllText(Path.Combine(destination, "file.txt")));
    }

    private sealed class FixedMigrationResultQueue(SysMgr.Core.Queue.OperationResult result) : SysMgr.Core.Queue.IDestructiveOpQueue
    {
        public Task<SysMgr.Core.Queue.OperationResult> EnqueueAsync(OperationPlan plan,
            IProgress<SysMgr.Core.Queue.OperationProgress>? progress, CancellationToken ct) => Task.FromResult(result);
    }

    [Fact]
    public async Task CancelledPreviewRetainsPrecheckWarningsWithoutQueueSubmission()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "data");
        var context = new FakeModuleContext();
        context.TrustStub.Confirmed = false;
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var result = await service.EnqueueMigrationAsync(FileRequest([source], Path.Combine(ws.Root, "target")), null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Null(result.RollbackOpId);
        Assert.Contains(result.Warnings!, warning => warning.Contains("迁移不释放该盘空间"));
        Assert.Empty(context.Queue.Plans);
        Assert.Equal("data", File.ReadAllText(source));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task PreparationFeedbackIsRateLimitedAndAlwaysReportsFinalCount(int count)
    {
        using var ws = new TempWorkspace();
        var files = Enumerable.Range(0, count).Select(index => ws.CreateFile("source/" + index, "data")).ToArray();
        var service = new MigrationService();
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await service.EnqueueMigrationAsync(FileRequest(files, Path.Combine(ws.Root, "target")),
            new ImmediateProgress(reports.Add), CancellationToken.None);
        timer.Stop();
        Assert.InRange(reports.Count, 3, 5 + (int)Math.Ceiling(timer.Elapsed.TotalMilliseconds / 200));
        Assert.Equal(0, reports[0].CurrentActionIndex);
        Assert.Equal(count, reports[^1].CurrentActionIndex);
        Assert.Equal(count, reports[^1].TotalActions);
        Assert.Contains(reports, report => report.CurrentActionDescription?.Contains("源文件校验完成") == true);
        Assert.Contains("准备检查完成", reports[^1].CurrentActionDescription);
        for (var i = 1; i < reports.Count; i++) Assert.True(reports[i].CurrentActionIndex >= reports[i - 1].CurrentActionIndex);
        Assert.Equal(count, Assert.Single(context.Queue.Plans).Actions.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(131071)]
    [InlineData(131072)]
    [InlineData(131073)]
    [InlineData(262151)]
    public async Task PreparationHashesRemainCorrectAcrossPooledReadBoundaries(int size)
    {
        using var ws = new TempWorkspace();
        var file = Path.Combine(ws.Root, "source");
        var payload = new byte[size];
        new Random(1729).NextBytes(payload);
        await File.WriteAllBytesAsync(file, payload);
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        await service.EnqueueMigrationAsync(FileRequest([file], Path.Combine(ws.Root, "target")), null, CancellationToken.None);
        var action = Assert.Single(Assert.Single(context.Queue.Plans).Actions);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)), action.Sha256);
        Assert.Equal(payload, await File.ReadAllBytesAsync(file));
        Assert.False(Directory.Exists(Path.Combine(ws.Root, "target")));
    }

    [Fact]
    public async Task CancellationFromHashReadFeedbackDoesNotSubmitPlan()
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("source", "source content");
        using var cancellation = new CancellationTokenSource();
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        var observed = false;
        var progress = new ImmediateProgress(value =>
        {
            if (value.CurrentActionDescription?.StartsWith("正在校验 ", StringComparison.Ordinal) == true)
            { observed = true; cancellation.Cancel(); }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EnqueueMigrationAsync(
            FileRequest([file], Path.Combine(ws.Root, "target")), progress, cancellation.Token));
        Assert.True(observed);
        Assert.Empty(context.Queue.Plans);
        Assert.Equal("source content", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false, "add-file")]
    [InlineData(true, "add-file")]
    [InlineData(false, "rename-file")]
    [InlineData(true, "rename-file")]
    [InlineData(false, "grow-file")]
    [InlineData(true, "grow-file")]
    [InlineData(false, "add-directory")]
    [InlineData(true, "add-directory")]
    [InlineData(false, "remove-directory")]
    [InlineData(true, "remove-directory")]
    public async Task SourceManifestChangesAfterHashingPreventCopyOrMoveSubmission(bool move, string change)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var file = ws.CreateFile("source/data", "original");
        var empty = ws.CreateDirectory("source/empty");
        var destination = Path.Combine(ws.Root, "target");
        var checks = 0;
        var service = new MigrationService(null, null, null, null, _ =>
        {
            if (++checks == 2)
            {
                switch (change)
                {
                    case "add-file": File.WriteAllText(Path.Combine(source, "new"), "new content"); break;
                    case "rename-file": File.Move(file, Path.Combine(source, "renamed")); break;
                    case "grow-file": File.AppendAllText(file, " larger"); break;
                    case "add-directory": Directory.CreateDirectory(Path.Combine(source, "new-empty")); break;
                    case "remove-directory": Directory.Delete(empty); break;
                }
            }
            return long.MaxValue;
        }, _ => 1);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, false, move);
        var error = await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(request, null, CancellationToken.None));
        Assert.Contains("清单已变化", error.Message);
        Assert.Equal(2, checks);
        Assert.Empty(context.Queue.Plans);
        Assert.False(Directory.Exists(destination));
        Assert.True(Directory.Exists(source));
        var retainedFile = change == "rename-file" ? Path.Combine(source, "renamed") : file;
        Assert.StartsWith("original", File.ReadAllText(retainedFile));
        if (change == "add-file") Assert.Equal("new content", File.ReadAllText(Path.Combine(source, "new")));
        if (change == "add-directory") Assert.True(Directory.Exists(Path.Combine(source, "new-empty")));
        if (change == "remove-directory") Assert.False(Directory.Exists(empty));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("cancel")]
    [InlineData("failure")]
    public async Task DirectoryMetadataPreparationKeepsCallerResponsiveAndNeverQueuesIncompletePlan(string outcome)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var content = ws.CreateFile("source/nested/file", "source content");
        var destination = Path.Combine(ws.Root, "destination");
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var metadata = new DirectoryMetadata(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc), "D:(A;;FA;;;SY)", false);
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue, _ => 1, _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("metadata not released");
                if (outcome == "failure") throw new IOException("metadata unavailable");
            }
            return metadata;
        });
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, false, false);
        var schedulers = new ConcurrentExclusiveSchedulerPair();
        var operation = Task.Factory.StartNew(() => service.EnqueueMigrationAsync(request, null, cancellation.Token),
            CancellationToken.None, TaskCreationOptions.None, schedulers.ExclusiveScheduler).Unwrap();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.None,
                schedulers.ExclusiveScheduler).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(operation.IsCompleted);
            if (outcome == "cancel") cancellation.Cancel();
            release.Set();
            if (outcome == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(3)));
            else if (outcome == "failure") await Assert.ThrowsAsync<IOException>(() => operation.WaitAsync(TimeSpan.FromSeconds(3)));
            else
            {
                Assert.True((await operation.WaitAsync(TimeSpan.FromSeconds(3))).Success);
                var plan = Assert.Single(context.Queue.Plans);
                Assert.Equal(2, plan.Actions.Count(action => action.Kind == ActionKind.CreateDirectory));
                var attributes = plan.Actions.Where(action => action.Kind == ActionKind.SetDirectoryMetadata).ToArray();
                Assert.Equal(2, attributes.Length);
                Assert.All(attributes, action => Assert.Equal(metadata, System.Text.Json.JsonSerializer.Deserialize<DirectoryMetadata>(action.NewValue!)));
                Assert.Single(plan.Actions.Where(action => action.Kind == ActionKind.CopyFile));
            }
            if (outcome != "success") Assert.Empty(context.Queue.Plans);
            Assert.Equal("source content", File.ReadAllText(content));
            Assert.False(Directory.Exists(destination));
        }
        finally { release.Set(); schedulers.Complete(); await schedulers.Completion.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task DirectoryAlternateStreamsSurviveFolderMigrationAndRollback(bool nested, bool move, bool junction)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var directory = nested ? ws.CreateDirectory("source/empty") : source;
        var streamPath = directory + ":payload";
        File.WriteAllText(streamPath, "directory stream content");
        var sourceFile = ws.CreateFile("source/data.bin", "ordinary file content");
        File.WriteAllBytes(sourceFile + ":metadata", new byte[64]);
        var destination = Path.Combine(ws.Root, "target");
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, junction, move);
        var validation = await service.ValidateAsync(request, null, CancellationToken.None);
        {
            Assert.True(validation.CanMigrate, string.Join("; ", validation.Issues));
            Assert.Equal(new FileInfo(sourceFile).Length + 64 + File.ReadAllBytes(streamPath).LongLength, validation.RequiredBytes);
            Assert.True((await service.EnqueueMigrationAsync(request, null, CancellationToken.None)).Success);
            var plan = Assert.Single(context.Queue.Plans);
            Assert.Single(plan.Actions.Where(action => action.Kind == ActionKind.CopyDirectoryStreams));
            Assert.Equal(move ? 1 : 0, plan.Actions.Count(action => action.Kind == ActionKind.RemoveVerifiedDirectoryStreams));
            var fileAction = Assert.Single(plan.Actions.Where(action => action.Kind == (move ? ActionKind.MoveFile : ActionKind.CopyFile)));
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sourceFile))), fileAction.Sha256);
            var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
                fileStreams: new SysMgr.Infra.FileStreamQuery(), fileIdentity: new SysMgr.Infra.FileIdentityQuery(),
                fileCopy: new SysMgr.Infra.WindowsFileCopy(), directoryStreamCopy: new SysMgr.Infra.DirectoryStreamCopy());
            var executor = new SysMgr.Infra.WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), new SysMgr.Infra.LinkManager(), null!, null!);
            var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor,
                new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
            var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
            Assert.True(result.Success, result.Error);
            var copiedDirectory = nested ? Path.Combine(destination, "empty") : destination;
            Assert.Equal("directory stream content", File.ReadAllText(copiedDirectory + ":payload"));
            if (junction)
            {
                Assert.True(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
                Assert.Equal("directory stream content", File.ReadAllText(streamPath));
            }
            else if (move) Assert.False(Directory.Exists(source));
            else Assert.Equal("directory stream content", File.ReadAllText(streamPath));
            Assert.Equal("ordinary file content", File.ReadAllText(Path.Combine(destination, "data.bin")));
            Assert.Equal(new byte[64], File.ReadAllBytes(Path.Combine(destination, "data.bin") + ":metadata"));
            var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
            Assert.True(restored.Success, string.Join("; ", restored.Conflicts));
            Assert.False(Directory.Exists(destination));
            Assert.False(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal("directory stream content", File.ReadAllText(streamPath));
            Assert.Equal("ordinary file content", File.ReadAllText(sourceFile));
            Assert.Equal(new byte[64], File.ReadAllBytes(sourceFile + ":metadata"));
        }
    }

    [Theory]
    [InlineData(false, 5000, false)]
    [InlineData(true, 5000, false)]
    [InlineData(true, 8192, true)]
    public async Task AllocationBudgetRoundsEachFileAndAlternateStream(bool alternateStream, long available, bool allowed)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("one.txt", "x");
        var sources = new List<string> { source };
        if (alternateStream) File.WriteAllText(source + ":payload", "y");
        else sources.Add(ws.CreateFile("two.txt", "y"));
        var service = new MigrationService(null, null, null, new SysMgr.Infra.FileStreamQuery(), _ => available, _ => 4096);
        var result = await service.ValidateAsync(FileRequest(sources, Path.Combine(ws.Root, "target")), null, CancellationToken.None);
        Assert.Equal(allowed, result.CanMigrate);
        Assert.Equal(2, result.RequiredBytes);
        Assert.Equal(8192, result.EstimatedAllocationBytes);
        Assert.False(Directory.Exists(Path.Combine(ws.Root, "target")));
    }

    [Fact]
    public async Task DirectoryStreamAddedDuringPreparationPreventsQueueSubmission()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateFile("source/data", "main content");
        var directory = ws.CreateDirectory("source/empty");
        var destination = Path.Combine(ws.Root, "target");
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, new SysMgr.Infra.FileStreamQuery(), _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        var added = false;
        var progress = new ImmediateProgress(_ =>
        {
            if (added) return;
            added = true;
            File.WriteAllText(directory + ":payload", "late directory stream");
        });
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
            new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], destination, false, true),
            progress, CancellationToken.None));
        Assert.True(added);
        Assert.Empty(context.Queue.Plans);
        Assert.False(Directory.Exists(destination));
        Assert.Equal("late directory stream", File.ReadAllText(directory + ":payload"));
        Assert.Equal("main content", File.ReadAllText(Path.Combine(source, "data")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceGrowthDuringPreparationPreventsQueueSubmission(bool alternateStream)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "data");
        var service = new MigrationService(null, null, null, new SysMgr.Infra.FileStreamQuery(), _ => 100, _ => 1);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var changed = false;
        var progress = new ImmediateProgress(_ =>
        {
            if (changed) return;
            changed = true;
            File.WriteAllBytes(alternateStream ? source + ":payload" : source, new byte[512]);
        });
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
            FileRequest([source], Path.Combine(ws.Root, "target")), progress, CancellationToken.None));
        Assert.True(changed);
        Assert.Empty(context.Queue.Plans);
        Assert.True(File.Exists(source));
        Assert.False(Directory.Exists(Path.Combine(ws.Root, "target")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrecheckIncludesAlternateDataStreamsInRequiredBytes(bool explicitQuery)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "data");
        File.WriteAllBytes(source + ":payload", new byte[512]);
        var service = new MigrationService(null, null, null, explicitQuery ? new SysMgr.Infra.FileStreamQuery() : null, _ => 100);
        var result = await service.ValidateAsync(FileRequest([source], Path.Combine(ws.Root, "target")), null, CancellationToken.None);
        Assert.False(result.CanMigrate);
        Assert.Equal(516, result.RequiredBytes);
        Assert.Contains(result.Issues, issue => issue.Contains("空间不足"));
        using var payload = new FileStream(source + ":payload", FileMode.Open, FileAccess.Read);
        Assert.Equal(512, payload.Length);
    }

    [Fact]
    public async Task SpaceLostDuringPreparationPreventsQueueSubmission()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "data");
        var checks = 0;
        var service = new MigrationService(null, null, null, null, _ => ++checks == 1 ? 1024 : 0, _ => 1);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(
            FileRequest([source], Path.Combine(ws.Root, "target")), null, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        Assert.Equal("data", File.ReadAllText(source));
        Assert.False(Directory.Exists(Path.Combine(ws.Root, "target")));
        Assert.Equal(2, checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderPlanRecordsWhetherTargetDirectoriesAlreadyExist(bool existingRoot)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/empty");
        var target = Path.Combine(ws.Root, "target");
        if (existingRoot) Directory.CreateDirectory(target);
        var context = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(context, CancellationToken.None);
        await service.EnqueueMigrationAsync(new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], target, false, false), null, CancellationToken.None);
        var directories = Assert.Single(context.Queue.Plans).Actions.Where(action => action.Kind == ActionKind.CreateDirectory).ToArray();
        Assert.Equal(2, directories.Length);
        Assert.Equal(existingRoot, directories[0].DirectoryExistedAtPlanning);
        Assert.Equal(false, directories[1].DirectoryExistedAtPlanning);
    }

    [Theory]
    [InlineData("process", true)]
    [InlineData("service", true)]
    [InlineData("task", true)]
    [InlineData("secondTaskAction", true)]
    [InlineData("stopped", false)]
    [InlineData("disabled", false)]
    [InlineData("sibling", false)]
    [InlineData("process-normalized", true)]
    [InlineData("service-normalized", true)]
    [InlineData("service-unquoted-normalized", true)]
    [InlineData("task-normalized", true)]
    [InlineData("process-escaped", false)]
    [InlineData("service-escaped", false)]
    [InlineData("service-unquoted-escaped", false)]
    [InlineData("task-escaped", false)]
    [InlineData("process-extended", true)]
    [InlineData("service-extended", true)]
    [InlineData("task-extended", true)]
    [InlineData("process-extended-sibling", false)]
    public async Task FolderMoveChecksBackgroundActivityWithDirectoryBoundaries(string kind, bool blocked)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("app with spaces");
        ws.CreateFile("app with spaces/data.txt", "data");
        var processes = new FakeProcessQuery();
        var services = new FakeServiceQuery();
        var tasks = new FakeTaskQuery();
        var executable = Path.Combine(source, "worker.exe");
        var extended = @"\\?\" + Path.GetFullPath(executable);
        if (kind == "process-extended") processes.Processes.Add(new(15, "worker", extended));
        if (kind == "process-extended-sibling") processes.Processes.Add(new(16, "outside", @"\\?\" + Path.GetFullPath(source + @"-other\worker.exe")));
        if (kind == "service-extended") services.Services.Add(new("extended", "Extended", $"\"{extended}\" --background", SysMgr.Core.SystemAccess.ServiceState.Running));
        if (kind == "task-extended") tasks.Tasks.Add(new("\\Extended", "Extended", extended, true));
        var alias = Path.Combine(ws.Root, "neighbor", "..", "app with spaces", "worker.exe").Replace('\\', '/');
        var escaped = source + @"\..\outside\worker.exe";
        if (kind == "process-escaped") processes.Processes.Add(new(14, "outside", escaped));
        if (kind is "service-escaped" or "service-unquoted-escaped")
            services.Services.Add(new("outside", "Outside", kind == "service-escaped" ? $"\"{escaped}\" --background" : escaped + " --background",
                SysMgr.Core.SystemAccess.ServiceState.Running));
        if (kind == "task-escaped") tasks.Tasks.Add(new("\\Outside", "Outside", escaped, true));
        if (kind == "process-normalized") processes.Processes.Add(new(13, "worker", alias));
        if (kind is "service-normalized" or "service-unquoted-normalized")
            services.Services.Add(new("worker", "Worker", kind == "service-normalized" ? $"\"{alias}\" --background" : alias + " --background",
                SysMgr.Core.SystemAccess.ServiceState.Running));
        if (kind == "task-normalized") tasks.Tasks.Add(new("\\Worker", "Worker", alias, true));
        if (kind == "process") processes.Processes.Add(new(12, "worker", executable));
        if (kind is "service" or "stopped" or "sibling")
            services.Services.Add(new("worker", "Worker", $"\"{(kind == "sibling" ? source + "-other" : source)}\\worker.exe\" --background",
                kind == "stopped" ? SysMgr.Core.SystemAccess.ServiceState.Stopped : SysMgr.Core.SystemAccess.ServiceState.Running));
        if (kind is "task" or "disabled") tasks.Tasks.Add(new("\\Worker", "Worker", executable, kind != "disabled"));
        if (kind == "secondTaskAction") tasks.Tasks.Add(new("\\Worker", "Worker", @"C:\Other\first.exe", true,
            ExecutablePaths: [@"C:\Other\first.exe", executable]));
        var service = new MigrationService(processes, services, tasks);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], Path.Combine(ws.Root, "target"), true, true);
        var result = await service.ValidateAsync(request, null, CancellationToken.None);
        Assert.Equal(!blocked, result.CanMigrate);
        Assert.Equal(blocked, result.Issues.Count > 0);
        Assert.Empty(processes.Killed);
        Assert.Empty(services.Stopped);
        Assert.Empty(tasks.EnabledChanges);
        Assert.False(Directory.Exists(request.Destination));
    }

    [Fact]
    public async Task ProcessStartedDuringPreparationPreventsQueueSubmission()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("app");
        ws.CreateFile("app/data.txt", "data");
        var processes = new FakeProcessQuery();
        var service = new MigrationService(processes);
        var context = new FakeModuleContext();
        await service.InitializeAsync(context, CancellationToken.None);
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], Path.Combine(ws.Root, "target"), true, true);
        var progress = new ImmediateProgress(_ =>
        {
            if (processes.Processes.Count == 0) processes.Processes.Add(new(14, "late worker", Path.Combine(source, "worker.exe")));
        });
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(request, progress, CancellationToken.None));
        Assert.Empty(context.Queue.Plans);
        Assert.Equal("data", File.ReadAllText(Path.Combine(source, "data.txt")));
        Assert.False(Directory.Exists(request.Destination));
    }

    private static MigrationRequest FileRequest(
        IReadOnlyList<string> sources,
        string destination,
        bool deleteSource = false)
        => new(
            Guid.NewGuid(),
            MigrationKind.File,
            sources,
            destination,
            CreateJunction: false,
            DeleteSourceAfterVerify: deleteSource);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateRejectsDirectoryAliasesWithoutTouchingTargets(bool aliasIsDestination)
    {
        using var ws = new TempWorkspace();
        var real = ws.CreateDirectory("real");
        ws.CreateFile("real/source.txt", "must survive");
        var alias = Path.Combine(ws.Root, "alias");
        new SysMgr.Infra.LinkManager().CreateJunction(alias, real);
        var ordinary = ws.CreateFile("ordinary.txt", "source");
        var source = aliasIsDestination ? ordinary : Path.Combine(alias, "source.txt");
        var destination = aliasIsDestination ? Path.Combine(alias, "new") : Path.Combine(ws.Root, "target");
        var result = await new MigrationService().ValidateAsync(FileRequest(new[] { source }, destination), null, CancellationToken.None);
        Assert.False(result.CanMigrate);
        Assert.False(Directory.Exists(destination));
        Assert.Equal("must survive", File.ReadAllText(Path.Combine(real, "source.txt")));
    }
    private sealed class ImmediateProgress(Action<SysMgr.Core.Queue.OperationProgress> report) : IProgress<SysMgr.Core.Queue.OperationProgress>
    {
        public void Report(SysMgr.Core.Queue.OperationProgress value) => report(value);
    }

    [Fact]
    public async Task SourceVerificationReportsPreparationBeforeQueueSubmission()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "data");
        var ctx = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        await service.EnqueueMigrationAsync(FileRequest(new[] { source }, ws.CreateDirectory("target")),
            new ImmediateProgress(reports.Add), CancellationToken.None);
        Assert.All(reports, report => Assert.Equal(SysMgr.Core.Queue.OperationStage.Preparing, report.Stage));
        Assert.Equal(0, reports[0].CurrentActionIndex);
        Assert.Equal(1, reports[^1].CurrentActionIndex);
        Assert.All(reports, report => Assert.Equal(Assert.Single(ctx.Queue.Plans).PlanId, report.PlanId));
        Assert.NotNull(Assert.Single(Assert.Single(ctx.Queue.Plans).Actions).Sha256);
    }
    [Fact]
    public async Task NewlyExcludedSourceCannotBeSubmittedFromOldScanResults()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "data");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        var ctx = new FakeModuleContext { Config = config };
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);
        var request = FileRequest(new[] { source }, ws.CreateDirectory("target"));
        Assert.True((await service.ValidateAsync(request, null, CancellationToken.None)).CanMigrate);
        await config.UpdateAsync("app", new { ExcludePaths = source }, CancellationToken.None);
        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(() => service.EnqueueMigrationAsync(request, null, CancellationToken.None));
        Assert.Empty(ctx.Queue.Plans);
    }
    [Fact]
    public async Task EmptyFolderMigrationIncludesNestedDirectories()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/empty/deep");
        var destination = Path.Combine(ws.Root, "target");
        var ctx = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);
        await service.EnqueueMigrationAsync(new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, new[] { source }, destination, false, false), null, CancellationToken.None);
        var actions = Assert.Single(ctx.Queue.Plans).Actions;
        Assert.Equal(6, actions.Count);
        Assert.Equal(3, actions.Count(a => a.Kind == ActionKind.CreateDirectory));
        Assert.Equal(3, actions.Count(a => a.Kind == ActionKind.SetDirectoryMetadata));
        Assert.Contains(actions, a => a.Target == Path.Combine(destination, "empty", "deep"));
    }
    [Fact]
    public async Task ValidateDoesNotCreateDestinationDirectory()
    {
        using var ws = new TempWorkspace();
        var destination = Path.Combine(ws.Root, "not-created");
        var service = new MigrationService();
        var validation = await service.ValidateAsync(FileRequest(new[] { ws.CreateFile("source.txt", "data") }, destination), null, CancellationToken.None);
        Assert.True(validation.CanMigrate);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task ValidateRejectsJunctionWhenSourceWillBeKept()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateFile("source/data.txt", "data");
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, new[] { source }, Path.Combine(ws.Root, "dest"), true, false);
        var validation = await new MigrationService().ValidateAsync(request, null, CancellationToken.None);
        Assert.False(validation.CanMigrate);
    }
    [Fact]
    public async Task Validate_FolderCollisionCannotRenameApplicationFiles()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("application");
        ws.CreateFile("application/settings.json", "source");
        var destination = ws.CreateDirectory("target");
        ws.CreateFile("target/settings.json", "existing");
        var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, new[] { source }, destination, true, true);
        var service = new MigrationService();
        var validation = await service.ValidateAsync(request, null, CancellationToken.None);
        Assert.False(validation.CanMigrate);
        Assert.Contains(validation.Issues, issue => issue.Contains("settings.json"));
    }
    [Fact]
    public async Task Enqueue_SameNamesReserveDistinctDestinations()
    {
        using var ws = new TempWorkspace();
        var first = ws.CreateFile("one/shared.txt", "first");
        var second = ws.CreateFile("two/shared.txt", "second");
        var ctx = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);
        await service.EnqueueMigrationAsync(FileRequest(new[] { first, second }, ws.CreateDirectory("dest")), null, CancellationToken.None);
        var actions = Assert.Single(ctx.Queue.Plans).Actions;
        Assert.Equal(2, actions.Select(a => a.NewPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Validate_MissingSourceDoesNotSilentlyMigrateSubset()
    {
        using var ws = new TempWorkspace();
        var service = new MigrationService();
        var validation = await service.ValidateAsync(FileRequest(new[] { ws.CreateFile("exists.txt", "data"), Path.Combine(ws.Root, "missing.txt") }, ws.CreateDirectory("dest")), null, CancellationToken.None);
        Assert.False(validation.CanMigrate);
    }
    [Fact]
    public async Task Validate_File_ReturnsCanMigrateAndSizes()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("a.txt", "hello");
        var destination = ws.CreateDirectory("dest");
        var service = new MigrationService();
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var validation = await service.ValidateAsync(
            FileRequest(new[] { source }, destination), null, CancellationToken.None);

        Assert.True(validation.CanMigrate);
        Assert.Equal(new FileInfo(source).Length, validation.RequiredBytes);
    }

    [Fact]
    public async Task Validate_EmptySources_AddsIssue()
    {
        using var ws = new TempWorkspace();
        var service = new MigrationService();
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var request = new MigrationRequest(
            Guid.NewGuid(),
            MigrationKind.File,
            Array.Empty<string>(),
            ws.Root,
            false,
            false);

        var validation = await service.ValidateAsync(request, null, CancellationToken.None);

        Assert.False(validation.CanMigrate);
        Assert.Contains(validation.Issues, i => i.Contains("迁移源为空"));
    }

    [Fact]
    public async Task Validate_SystemCriticalSource_Blocked()
    {
        using var ws = new TempWorkspace();
        var notepad = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var service = new MigrationService();
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var validation = await service.ValidateAsync(
            FileRequest(new string[] { notepad }, ws.CreateDirectory("dest")),
            null,
            CancellationToken.None);

        Assert.False(validation.CanMigrate);
        Assert.Contains(validation.Issues, i => i.Contains("系统关键路径"));
    }

    [Fact]
    public async Task Validate_NestedFolder_Blocked()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("root");
        ws.CreateFile("root/f1.txt");
        var nested = ws.CreateDirectory("root/inside");
        var service = new MigrationService();
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var request = new MigrationRequest(
            Guid.NewGuid(),
            MigrationKind.Folder,
            new[] { source },
            nested,
            CreateJunction: false,
            DeleteSourceAfterVerify: true);

        var validation = await service.ValidateAsync(request, null, CancellationToken.None);

        Assert.False(validation.CanMigrate);
        Assert.Contains(validation.Issues, i => i.Contains("嵌套关系"));
    }

    [Fact]
    public async Task Validate_ExistingDestinationFile_ReportsRenameWarning()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("src/a.txt", "1");
        var destination = ws.CreateDirectory("dest");
        // 目标已存在同名文件
        File.WriteAllText(Path.Combine(destination, "a.txt"), "old");
        var service = new MigrationService();
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var validation = await service.ValidateAsync(
            FileRequest(new[] { source }, destination), null, CancellationToken.None);

        Assert.True(validation.CanMigrate);
        Assert.Contains(validation.Warnings, w => w.Contains("改名"));
    }

    [Fact]
    public async Task Enqueue_UserCancelsPreview_ReturnsFalseAndSkipsQueue()
    {
        using var ws = new TempWorkspace();
        var ctx = new FakeModuleContext();
        ctx.TrustStub.Confirmed = false;
        var source = ws.CreateFile("a.txt");
        var destination = ws.CreateDirectory("dest");
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);

        var result = await service.EnqueueMigrationAsync(
            FileRequest(new[] { source }, destination), null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(ctx.Queue.Plans);
    }

    [Fact]
    public async Task Enqueue_CopyMode_PlanContainsCopyFile()
    {
        using var ws = new TempWorkspace();
        var ctx = new FakeModuleContext();
        var source = ws.CreateFile("a.txt");
        var destination = ws.CreateDirectory("dest");
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);

        await service.EnqueueMigrationAsync(
            FileRequest(new[] { source }, destination, deleteSource: false),
            null,
            CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(ActionKind.CopyFile, action.Kind);
        Assert.Equal(source, action.Target);
        Assert.True(plan.UserConfirmed);
    }

    [Fact]
    public async Task Enqueue_FolderMoveWithJunction_ActionOrderIsMoveDeleteJunction()
    {
        using var ws = new TempWorkspace();
        var ctx = new FakeModuleContext();
        var source = ws.CreateDirectory("root");
        ws.CreateFile("root/f1.txt");
        ws.CreateFile("root/sub/f2.txt");
        var destination = ws.CreateDirectory("dest");
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);

        var request = new MigrationRequest(
            Guid.NewGuid(),
            MigrationKind.Folder,
            new[] { source },
            destination,
            CreateJunction: true,
            DeleteSourceAfterVerify: true);

        await service.EnqueueMigrationAsync(request, null, CancellationToken.None);

        var plan = Assert.Single(ctx.Queue.Plans);
        Assert.Equal(
            new[]
            {
                ActionKind.CreateDirectory,
                ActionKind.CreateDirectory,
                ActionKind.MoveFile,
                ActionKind.MoveFile,
                ActionKind.SetDirectoryMetadata,
                ActionKind.RemoveEmptyDirectoryTree,
                ActionKind.CreateJunction
            },
            plan.Actions.Select(a => a.Kind));

        var junction = plan.Actions[^1];
        Assert.Equal(source, junction.Target);
        Assert.Equal(destination, junction.NewPath);
    }

    [Fact]
    public async Task Enqueue_PrecheckFailure_Throws()
    {
        using var ws = new TempWorkspace();
        var service = new MigrationService();
        await service.InitializeAsync(new FakeModuleContext(), CancellationToken.None);

        var request = new MigrationRequest(
            Guid.NewGuid(),
            MigrationKind.File,
            Array.Empty<string>(),
            ws.Root,
            false,
            false);

        await Assert.ThrowsAsync<MigrationPrecheckFailedException>(
            () => service.EnqueueMigrationAsync(request, null, CancellationToken.None));
    }
}
