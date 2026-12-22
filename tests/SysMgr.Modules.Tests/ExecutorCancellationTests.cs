using SysMgr.Core.Operations;
using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using SysMgr.Modules;
using SysMgr.Modules.Migration;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class ExecutorCancellationTests
{
    [Theory]
    [InlineData(8192, false, false)]
    [InlineData(16384, false, true)]
    [InlineData(16384, true, false)]
    public async Task MultipleJunctionsShareRecoveryBudgetAndRecheckBeforeMutation(long freeBytes, bool spaceDrops, bool allowed)
    {
        using var ws = new TempWorkspace();
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        var sources = new List<string>();
        var targets = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var source = ws.CreateDirectory("source-" + i);
            var file = ws.CreateFile("source-" + i + "/data", "data");
            File.WriteAllText(file + ":metadata", "s");
            var target = Path.Combine(ws.Root, "target-" + i);
            sources.Add(source);
            targets.Add(target);
            Assert.True((await service.EnqueueMigrationAsync(new(Guid.NewGuid(), MigrationKind.Folder, [source], target, true, true), null, CancellationToken.None)).Success);
        }
        var plan = new OperationPlan(Guid.NewGuid(), "test", "combined-recovery-space", "combined recovery volume",
            SysMgr.Core.Safety.SafetyLevel.Medium, context.Queue.Plans.SelectMany(item => item.Actions).ToArray(), false, true, DestinationBackedRollback: true);
        var checking = false;
        var reads = 0;
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new UnknownVolumeIdentity(), fileCopy: new WindowsFileCopy(), directoryStreamCopy: new DirectoryStreamCopy(),
            availableBytes: _ => !checking ? long.MaxValue : spaceDrops && ++reads >= 3 ? 0 : freeBytes, allocationUnit: _ => 4096);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), new LinkManager(), null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var executed = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(executed.Success, executed.Error);
        checking = true;
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(allowed, restored.Success);
        Assert.All(sources, source => Assert.Equal(!allowed, File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)));
        Assert.All(sources, source => Assert.Equal("data", File.ReadAllText(Path.Combine(source, "data"))));
        if (!allowed)
        {
            Assert.Contains(restored.Conflicts, value => value.Contains("空间不足"));
            if (spaceDrops) Assert.Contains(restored.Conflicts, value => value.Contains("结束时空间不足"));
            Assert.All(targets, target => Assert.Equal("s", File.ReadAllText(Path.Combine(target, "data") + ":metadata")));
            checking = false;
            Assert.True((await queue.RestoreAsync(plan.PlanId, CancellationToken.None)).Success);
        }
        Assert.All(sources, source => Assert.False(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)));
        Assert.All(targets, target => Assert.False(Directory.Exists(target)));
    }

    [Theory]
    [InlineData(false, false, 1, 8191, false)]
    [InlineData(false, false, 1, 8192, true)]
    [InlineData(true, false, 1, 0, true)]
    [InlineData(true, true, 1, 4095, false)]
    [InlineData(true, true, 1, 4096, true)]
    [InlineData(false, true, 1, 12287, false)]
    [InlineData(false, true, 1, 12288, true)]
    [InlineData(false, false, 2, 8192, false)]
    public async Task JunctionRecoveryChecksCombinedSpaceBeforeUnlinking(bool knownSameVolume, bool directoryStream, int files, long freeBytes, bool allowed)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        for (var i = 0; i < files; i++)
        {
            var file = ws.CreateFile("source/data-" + i, "data");
            File.WriteAllText(file + ":metadata", "s");
        }
        if (directoryStream) File.WriteAllText(source + ":metadata", "directory stream");
        var target = ws.CreateDirectory("target");
        var retained = ws.CreateFile("target/user-content", new string('u', 100000));
        var context = new FakeModuleContext();
        var service = new MigrationService(null, null, null, null, _ => long.MaxValue);
        await service.InitializeAsync(context, CancellationToken.None);
        Assert.True((await service.EnqueueMigrationAsync(new(Guid.NewGuid(), MigrationKind.Folder, [source], target, true, true), null, CancellationToken.None)).Success);
        var plan = Assert.Single(context.Queue.Plans);
        long available = long.MaxValue;
        SysMgr.Core.SystemAccess.IFileIdentity identity = knownSameVolume ? new FileIdentityQuery() : new UnknownVolumeIdentity();
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: identity, fileCopy: new WindowsFileCopy(), directoryStreamCopy: new DirectoryStreamCopy(),
            availableBytes: _ => available, allocationUnit: _ => 4096);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), new LinkManager(), null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var executed = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(executed.Success, executed.Error);
        available = freeBytes;
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(allowed, restored.Success);
        Assert.Equal(!allowed, File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
        for (var i = 0; i < files; i++)
        {
            Assert.Equal("data", File.ReadAllText(Path.Combine(source, "data-" + i)));
            Assert.Equal("s", File.ReadAllText(Path.Combine(source, "data-" + i) + ":metadata"));
        }
        Assert.Equal(new string('u', 100000), File.ReadAllText(retained));
        if (!allowed)
        {
            Assert.Contains(restored.Conflicts, value => value.Contains("空间不足"));
            Assert.Empty(Directory.GetFiles(target, ".sysmgr-move-restore-*.partial"));
            available = long.MaxValue;
            var retry = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
            Assert.True(retry.Success, string.Join("; ", retry.Conflicts));
            Assert.False(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
        }
        if (directoryStream) Assert.Equal("directory stream", File.ReadAllText(source + ":metadata"));
        Assert.Equal(new string('u', 100000), File.ReadAllText(retained));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("same-volume")]
    [InlineData("throw")]
    [InlineData("corrupt-main")]
    [InlineData("drop-stream")]
    [InlineData("replace-copy")]
    [InlineData("modify-copy")]
    [InlineData("destination-collision")]
    [InlineData("insufficient")]
    [InlineData("cancel")]
    public async Task StagedMoveRecoveryDoesNotPublishPartialOrRemoveChangedCopy(string mode)
    {
        using var ws = new TempWorkspace();
        using var cancellation = new CancellationTokenSource();
        var source = ws.CreateFile("source/data.bin", "original main content");
        File.WriteAllText(source + ":metadata", "original stream");
        var target = Path.Combine(ws.CreateDirectory("target"), "data.bin");
        var copier = new FaultedMoveRecoveryCopy(mode, cancellation);
        SysMgr.Core.SystemAccess.IFileIdentity identity = mode == "same-volume" ? new FileIdentityQuery() : new UnknownVolumeIdentity();
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: identity, fileCopy: copier, directoryStreamCopy: new DirectoryStreamCopy(),
            availableBytes: _ => mode == "insufficient" ? 0 : long.MaxValue);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(ActionKind.MoveFile, source, target, new FileInfo(source).Length, hash, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "staged-move-recovery", "staged move recovery",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true, DestinationBackedRollback: true);
        var executed = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(executed.Success, executed.Error);
        Assert.False(File.Exists(source));
        if (mode == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RollbackAsync(plan.PlanId, cancellation.Token));
        else
        {
            var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
            Assert.Equal(mode is "success" or "same-volume", restored.Success);
            if (!restored.Success) Assert.NotEmpty(restored.Conflicts);
        }
        var published = mode is "success" or "same-volume" or "replace-copy" or "modify-copy" or "destination-collision";
        Assert.Equal(published, File.Exists(source));
        if (published)
        {
            Assert.Equal(mode == "destination-collision" ? "user created source" : "original main content", File.ReadAllText(source));
            if (mode != "destination-collision") Assert.Equal("original stream", File.ReadAllText(source + ":metadata"));
        }
        Assert.Equal(mode is not ("success" or "same-volume"), File.Exists(target));
        if (File.Exists(target))
        {
            Assert.Equal(mode == "modify-copy" ? "Xriginal main content" : "original main content", File.ReadAllText(target));
            Assert.Equal("original stream", File.ReadAllText(target + ":metadata"));
        }
        var partials = Directory.GetFiles(Path.GetDirectoryName(source)!, ".sysmgr-move-restore-*.partial");
        Assert.Equal(mode is "throw" or "corrupt-main" or "drop-stream" or "cancel" or "destination-collision" ? 1 : 0, partials.Length);
        Assert.Equal(mode is "same-volume" or "insufficient" ? 0 : 1, copier.Calls);
    }

    private sealed class UnknownVolumeIdentity : SysMgr.Core.SystemAccess.IFileIdentity
    {
        public string GetIdentity(string path) => new FileIdentityQuery().GetIdentity(path);
    }

    private sealed class FaultedMoveRecoveryCopy(string mode, CancellationTokenSource cancellation) : SysMgr.Core.SystemAccess.IFileCopy
    {
        public int Calls { get; private set; }
        public void Copy(string source, string destination, CancellationToken ct)
        {
            Calls++;
            if (mode is "throw" or "cancel")
            {
                File.WriteAllText(destination, "partial");
                if (mode == "cancel") { cancellation.Cancel(); ct.ThrowIfCancellationRequested(); }
                throw new IOException("injected recovery copy failure");
            }
            if (mode == "same-volume") throw new IOException("same-volume restore should rename");
            new WindowsFileCopy().Copy(source, destination, ct);
            if (mode == "corrupt-main")
            {
                using var output = new FileStream(destination, FileMode.Open, FileAccess.Write);
                output.WriteByte(0);
            }
            if (mode == "drop-stream") File.Delete(destination + ":metadata");
            if (mode == "modify-copy")
            {
                using var output = new FileStream(source, FileMode.Open, FileAccess.Write);
                output.WriteByte((byte)'X');
            }
            if (mode == "destination-collision") File.WriteAllText(Path.Combine(Path.GetDirectoryName(destination)!, "data.bin"), "user created source");
            if (mode == "replace-copy")
            {
                var held = source + ".held-original";
                File.Move(source, held);
                File.Copy(held, source);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeBackupRestorationReportsCopyBytesAndPreservesFileStreams(bool directory)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("source");
        var file = ws.CreateFile("source/data.bin", new string('x', 1024 * 1024));
        File.WriteAllText(file + ":metadata", "file metadata");
        var expectedBytes = SysMgr.Infra.Native.FileStreamsNative.GetTotalSize(file);
        var target = directory ? root : file;
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy(),
            directoryStreamCopy: new DirectoryStreamCopy());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var action = new OperationAction(ActionKind.DeleteFile, target, null, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "restore-copy-progress", "backup copy progress",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var executed = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(executed.Success, executed.Error);
        Assert.False(File.Exists(file));
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var restored = await queue.RestoreAsync(plan.PlanId, new DirectoryActionCancelProgress(reports.Add), CancellationToken.None);
        Assert.True(restored.Success, string.Join("; ", restored.Conflicts));
        Assert.Contains(reports, report => report.BytesTransferred > 0 && report.TotalBytes == expectedBytes
            && report.CurrentActionDescription!.StartsWith("正在复制恢复文件"));
        Assert.Equal(SysMgr.Core.Queue.OperationStage.Done, reports.Last().Stage);
        Assert.Equal(new string('x', 1024 * 1024), File.ReadAllText(file));
        Assert.Equal("file metadata", File.ReadAllText(file + ":metadata"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task RecreatedDirectoryIdentitySurvivesReopeningAndRejectsReplacement(int mode)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = ws.CreateDirectory("target");
        File.WriteAllText(source + ":payload", "original");
        await new DirectoryStreamCopy().CopyAsync(source, target, CancellationToken.None);
        var hashes = new Dictionary<string, string> { [":payload:$DATA"] = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source + ":payload"))) };
        SysMgr.Core.Rollback.FileRollbackEngine Engine() => new(Path.Combine(ws.Root, "rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), directoryStreamCopy: new DirectoryStreamCopy());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(Engine(), executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var remove = new OperationAction(ActionKind.RemoveVerifiedDirectoryStreams, source, target, 0, null, null, null,
            System.Text.Json.JsonSerializer.Serialize(hashes), null, null, null);
        var tree = new OperationAction(ActionKind.RemoveEmptyDirectoryTree, source, null, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "persist-directory-owner", "retry recreated directory",
            SysMgr.Core.Safety.SafetyLevel.Medium, [remove, tree], false, true);
        var executed = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(executed.Success, executed.Error);
        Assert.False(Directory.Exists(source));
        File.WriteAllText(target + ":payload", "changed backup");
        var first = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.False(first.Success);
        Assert.True(Directory.Exists(source));
        Assert.Empty(new FileStreamQuery().Enumerate(source).Where(name => name != "::$DATA"));
        File.WriteAllText(target + ":payload", "original");
        if (mode == 1)
        {
            Directory.Move(source, Path.Combine(ws.Root, "old-recreated-source"));
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "user.txt"), "keep");
        }
        if (mode is 2 or 3)
        {
            var receipt = Path.Combine(ws.Root, "rollback", plan.PlanId.ToString("N"), "recreated-directories", "1", "0.json");
            Assert.True(File.Exists(receipt));
            var outside = ws.CreateDirectory("outside");
            File.WriteAllText(Path.Combine(outside, "keep.txt"), "outside content");
            File.WriteAllText(receipt, mode == 2 ? "{invalid" : System.Text.Json.JsonSerializer.Serialize(
                new Dictionary<string, string> { [outside] = new FileIdentityQuery().GetIdentity(outside)! }));
        }
        if (mode == 4)
        {
            var receiptRoot = Path.Combine(ws.Root, "rollback", plan.PlanId.ToString("N"), "recreated-directories");
            var individual = Path.Combine(receiptRoot, "1", "0.json");
            File.Move(individual, Path.Combine(receiptRoot, "1.json"));
        }
        var retry = await Engine().RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(mode is 0 or 4, retry.Success);
        if (mode is not (0 or 4))
        {
            if (mode == 1) Assert.Equal("keep", File.ReadAllText(Path.Combine(source, "user.txt")));
            if (mode is 2 or 3) Assert.Equal("outside content", File.ReadAllText(Path.Combine(ws.Root, "outside", "keep.txt")));
            Assert.Empty(new FileStreamQuery().Enumerate(source).Where(name => name != "::$DATA"));
        }
        else Assert.Equal("original", File.ReadAllText(source + ":payload"));
        Assert.Equal("original", File.ReadAllText(target + ":payload"));
    }

    [Fact]
    public async Task DirectoryRecoveryWritesBoundedReceiptsAndDoesNotRewriteOnRetry()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        for (var i = 0; i < 64; i++) ws.CreateDirectory("source/child-" + i);
        var rollbackRoot = ws.CreateDirectory("rollback");
        SysMgr.Core.Rollback.FileRollbackEngine Engine() => new(rollbackRoot, new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), directoryStreamCopy: new DirectoryStreamCopy());
        var action = new OperationAction(ActionKind.RemoveEmptyDirectoryTree, source, null, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "bounded-directory-receipts", "bounded receipt writes",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        await Engine().CreateSnapshotAsync(plan, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(Directory.Exists(source));
        Assert.True((await Engine().RollbackAsync(plan.PlanId, CancellationToken.None)).Success);
        var receiptRoot = Path.Combine(rollbackRoot, plan.PlanId.ToString("N"), "recreated-directories", "0");
        var receipts = Directory.GetFiles(receiptRoot, "*.json");
        Assert.Equal(65, receipts.Length);
        foreach (var receipt in receipts)
        {
            var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(receipt))!;
            Assert.Single(data);
            Assert.Equal(new FileIdentityQuery().GetIdentity(data.Single().Key), data.Single().Value);
            File.SetLastWriteTimeUtc(receipt, new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        }
        Assert.True((await Engine().RollbackAsync(plan.PlanId, CancellationToken.None)).Success);
        Assert.Equal(64, Directory.GetDirectories(source).Length);
        Assert.All(receipts, receipt => Assert.Equal(2020, File.GetLastWriteTimeUtc(receipt).Year));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopiedDirectoryStreamsRemainUntilSourceRestorationConfirmed(bool conflict)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = ws.CreateDirectory("target");
        File.WriteAllText(source + ":payload", "original");
        var expected = new Dictionary<string, string> { [":payload:$DATA"] = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source + ":payload"))) };
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), directoryStreamCopy: new DirectoryStreamCopy());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var json = System.Text.Json.JsonSerializer.Serialize(expected);
        var copy = new OperationAction(ActionKind.CopyDirectoryStreams, source, target, 0, null, null, null, json, null, null, null);
        var remove = copy with { Kind = ActionKind.RemoveVerifiedDirectoryStreams };
        var plan = new OperationPlan(Guid.NewGuid(), "test", "preserve-recovery-copy", "restore before removing copy",
            SysMgr.Core.Safety.SafetyLevel.Medium, [copy, remove], false, true);
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        Assert.Empty(new FileStreamQuery().Enumerate(source).Where(name => name != "::$DATA"));
        if (conflict) File.WriteAllText(source + ":user", "keep");
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(!conflict, restored.Success);
        if (conflict)
        {
            Assert.Equal("keep", File.ReadAllText(source + ":user"));
            Assert.Equal("original", File.ReadAllText(target + ":payload"));
            Assert.DoesNotContain(":payload:$DATA", new FileStreamQuery().Enumerate(source));
            File.Delete(source + ":user");
            var reopenedEngine = new SysMgr.Core.Rollback.FileRollbackEngine(Path.Combine(ws.Root, "rollback"), new FakeRegistry(), null,
                fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), directoryStreamCopy: new DirectoryStreamCopy());
            var retry = await reopenedEngine.RollbackAsync(plan.PlanId, CancellationToken.None);
            Assert.True(retry.Success);
            Assert.Equal("original", File.ReadAllText(source + ":payload"));
            Assert.Empty(new FileStreamQuery().Enumerate(target).Where(name => name != "::$DATA"));
        }
        else
        {
            Assert.Equal("original", File.ReadAllText(source + ":payload"));
            Assert.Empty(new FileStreamQuery().Enumerate(target).Where(name => name != "::$DATA"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedDirectoryStreamsRestoreIntoRecoveryCreatedDirectoryOnly(bool replaced)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var child = ws.CreateDirectory("source/child");
        var target = ws.CreateDirectory("target");
        File.WriteAllText(child + ":payload", "original");
        await new DirectoryStreamCopy().CopyAsync(child, target, CancellationToken.None);
        var expected = new Dictionary<string, string> { [":payload:$DATA"] = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(child + ":payload"))) };
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), directoryStreamCopy: new DirectoryStreamCopy());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var removeStreams = new OperationAction(ActionKind.RemoveVerifiedDirectoryStreams, child, target, 0, null, null, null,
            System.Text.Json.JsonSerializer.Serialize(expected), null, null, null);
        var removeTree = new OperationAction(ActionKind.RemoveEmptyDirectoryTree, source, null, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "restore-created-source", "owned source restoration",
            SysMgr.Core.Safety.SafetyLevel.Medium, [removeStreams, removeTree], false, true);
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        Assert.False(Directory.Exists(source));
        if (replaced) { Directory.CreateDirectory(child); File.WriteAllText(Path.Combine(child, "user.txt"), "keep"); }
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(!replaced, restored.Success);
        if (replaced)
        {
            Assert.Equal("keep", File.ReadAllText(Path.Combine(child, "user.txt")));
            Assert.Empty(new FileStreamQuery().Enumerate(child).Where(name => name != "::$DATA"));
        }
        else Assert.Equal("original", File.ReadAllText(child + ":payload"));
        Assert.Equal("original", File.ReadAllText(target + ":payload"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedDirectoryStreamsRestoreOnlyIntoUnchangedSource(bool changed)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = ws.CreateDirectory("target");
        File.WriteAllText(source + ":payload", "original");
        await new DirectoryStreamCopy().CopyAsync(source, target, CancellationToken.None);
        var expected = new Dictionary<string, string> { [":payload:$DATA"] = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source + ":payload"))) };
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), directoryStreamCopy: new DirectoryStreamCopy());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var action = new OperationAction(ActionKind.RemoveVerifiedDirectoryStreams, source, target, 0, null, null, null,
            System.Text.Json.JsonSerializer.Serialize(expected), null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "restore-source-stream", "owned source restoration", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        Assert.Empty(new FileStreamQuery().Enumerate(source).Where(name => name != "::$DATA"));
        if (changed) File.WriteAllText(source + ":payload", "user content");
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(!changed, restored.Success);
        Assert.Equal(changed ? "user content" : "original", File.ReadAllText(source + ":payload"));
        Assert.Equal("original", File.ReadAllText(target + ":payload"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryStreamRestoreMissingPreservesExistingAndRejectsChanges(bool changed)
    {
        using var ws = new TempWorkspace();
        var backup = ws.CreateDirectory("backup");
        var source = ws.CreateDirectory("source");
        File.WriteAllText(backup + ":one", "first");
        File.WriteAllText(backup + ":two", "second");
        File.WriteAllText(source + ":one", changed ? "other" : "first");
        var expected = new[] { ":one:$DATA", ":two:$DATA" }.ToDictionary(name => name,
            name => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup + name))));
        var copier = new DirectoryStreamCopy();
        if (changed)
        {
            await Assert.ThrowsAsync<IOException>(() => copier.RestoreMissingAsync(backup, source, expected, CancellationToken.None));
            Assert.Equal("other", File.ReadAllText(source + ":one"));
            Assert.DoesNotContain(":two:$DATA", new FileStreamQuery().Enumerate(source));
        }
        else
        {
            await copier.RestoreMissingAsync(backup, source, expected, CancellationToken.None);
            await copier.RestoreMissingAsync(backup, source, expected, CancellationToken.None);
            Assert.Equal("first", File.ReadAllText(source + ":one"));
            Assert.Equal("second", File.ReadAllText(source + ":two"));
        }
        Assert.Equal("first", File.ReadAllText(backup + ":one"));
        Assert.Equal("second", File.ReadAllText(backup + ":two"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryStreamSourceRemovalRejectsAlternatePathToSameDirectory(bool extendedPath)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        File.WriteAllText(source + ":payload", "only copy");
        var expected = new Dictionary<string, string> { [":payload:$DATA"] = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source + ":payload"))) };
        var alias = extendedPath ? @"\\?\" + source : Path.Combine(source, ".");
        await Assert.ThrowsAsync<IOException>(() => new DirectoryStreamCopy().RemoveVerifiedSourceAsync(source, alias, expected, CancellationToken.None));
        Assert.Equal("only copy", File.ReadAllText(source + ":payload"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryStreamSourceRemovalRequiresVerifiedDestination(bool changed)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = ws.CreateDirectory("target");
        File.WriteAllText(source + ":payload", "original");
        var bytes = File.ReadAllBytes(source + ":payload");
        var expected = new Dictionary<string, string> { [":payload:$DATA"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) };
        var copier = new DirectoryStreamCopy();
        await copier.CopyAsync(source, target, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        Task RemoveSource() => executor.ExecuteAsync(new OperationAction(ActionKind.RemoveVerifiedDirectoryStreams, source, target, 0,
            null, null, null, OriginalValue: System.Text.Json.JsonSerializer.Serialize(expected), NewValue: null, ServiceName: null, TaskPath: null),
            null, CancellationToken.None);
        if (changed) File.WriteAllText(target + ":payload", "modified");
        if (changed)
        {
            await Assert.ThrowsAsync<IOException>(RemoveSource);
            Assert.Equal("original", File.ReadAllText(source + ":payload"));
        }
        else
        {
            await RemoveSource();
            Assert.Empty(new FileStreamQuery().Enumerate(source).Where(name => name != "::$DATA"));
        }
        Assert.Equal(changed ? "modified" : "original", File.ReadAllText(target + ":payload"));
        Assert.True(Directory.Exists(source));
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("changed")]
    [InlineData("partially-removed")]
    [InlineData("extra-stream")]
    [InlineData("replaced-directory")]
    public async Task PlannedDirectoryStreamActionUndoChecksContent(string mode)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        File.WriteAllText(source + ":payload", "original");
        File.WriteAllText(source + ":second", "second stream");
        var expected = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            { [":payload:$DATA"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source + ":payload"))),
              [":second:$DATA"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source + ":second"))) });
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var action = new OperationAction(ActionKind.CopyDirectoryStreams, source, stage, 0, null, null, null,
            OriginalValue: expected, NewValue: null, ServiceName: null, TaskPath: null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "undo-streams", "owned undo sample", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        Assert.True((await queue.EnqueueAsync(plan, null, CancellationToken.None)).Success);
        var changed = mode == "changed";
        if (changed) File.WriteAllText(stage + ":payload", "modified");
        if (mode == "partially-removed") File.Delete(stage + ":second");
        if (mode == "extra-stream") File.WriteAllText(stage + ":user", "new user stream");
        if (mode == "replaced-directory")
        {
            var savedStage = Path.Combine(ws.Root, "saved-stage");
            Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(stage)));
            Assert.Equal(ws.Root, Path.GetDirectoryName(Path.GetFullPath(savedStage)));
            Directory.Move(stage, savedStage);
            Directory.CreateDirectory(stage);
            File.WriteAllText(stage + ":payload", "original");
            File.WriteAllText(stage + ":second", "second stream");
        }
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        var conflict = changed || mode is "extra-stream" or "replaced-directory";
        Assert.Equal(!conflict, restored.Success);
        Assert.Equal("original", File.ReadAllText(source + ":payload"));
        Assert.Equal("second stream", File.ReadAllText(source + ":second"));
        Assert.True(Directory.Exists(stage));
        if (conflict)
        {
            Assert.Equal(changed ? "modified" : "original", File.ReadAllText(stage + ":payload"));
            Assert.Equal("second stream", File.ReadAllText(stage + ":second"));
            if (mode == "extra-stream") Assert.Equal("new user stream", File.ReadAllText(stage + ":user"));
            if (mode == "replaced-directory") Assert.Equal("original", File.ReadAllText(Path.Combine(ws.Root, "saved-stage") + ":payload"));
        }
        else Assert.Empty(new FileStreamQuery().Enumerate(stage).Where(name => name != "::$DATA"));
    }

    [Fact]
    public async Task DirectoryStreamCompletionReceiptRecordsDestinationIdentity()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        File.WriteAllText(source + ":payload", "directory data");
        var root = ws.CreateDirectory("rollback");
        var identities = new FileIdentityQuery();
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(root, new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: identities);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var action = new OperationAction(ActionKind.CopyDirectoryStreams, source, stage, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "stream-receipt", "owned receipt sample", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        using var receipt = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, plan.PlanId.ToString("N"), "completed", "0.json")));
        Assert.Equal(stage, receipt.RootElement.GetProperty("Target").GetString());
        Assert.Equal(identities.GetIdentity(stage), receipt.RootElement.GetProperty("FileIdentity").GetString());
        Assert.False(string.IsNullOrWhiteSpace(receipt.RootElement.GetProperty("FileIdentity").GetString()));
        Assert.Equal(nameof(ActionKind.CopyDirectoryStreams), receipt.RootElement.GetProperty("Kind").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1048576)]
    public async Task DirectoryStreamActionAcceptsMatchingPlanAndReportsVerifiedCompletion(int length)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        var expected = new Dictionary<string, string>();
        if (length > 0)
        {
            File.WriteAllBytes(source + ":payload", bytes);
            expected.Add(":payload:$DATA", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
        }
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var action = new OperationAction(ActionKind.CopyDirectoryStreams, source, stage, length, null, null, null,
            OriginalValue: System.Text.Json.JsonSerializer.Serialize(expected), NewValue: null, ServiceName: null, TaskPath: null);
        await executor.ExecuteAsync(action, new DirectoryActionCancelProgress(reports.Add), CancellationToken.None);
        Assert.True(await new DirectoryStreamCopy().MatchesAsync(stage, expected, CancellationToken.None));
        if (length > 0)
        {
            Assert.Equal(bytes, File.ReadAllBytes(stage + ":payload"));
            Assert.Equal(bytes, File.ReadAllBytes(source + ":payload"));
        }
        Assert.Equal(length, reports[^1].BytesTransferred);
        Assert.Equal(length, reports[^1].TotalBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryStreamActionRejectsInvalidOrChangedPlanBeforeWriting(bool malformed)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        File.WriteAllText(source + ":payload", "new content");
        var expected = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            { [":payload:$DATA"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("old content"))) });
        var action = new OperationAction(ActionKind.CopyDirectoryStreams, source, stage, 0, null, null, null,
            OriginalValue: malformed ? "{" : expected, NewValue: null, ServiceName: null, TaskPath: null);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.Empty(new FileStreamQuery().Enumerate(stage).Where(name => name != "::$DATA"));
        Assert.Equal("new content", File.ReadAllText(source + ":payload"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(1048576)]
    public async Task DirectoryStreamActionReportsExactFinalBytes(int length)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        if (length > 0) File.WriteAllBytes(source + ":payload", new byte[length]);
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.CopyDirectoryStreams, source, stage, 0, null, null, null, null, null, null, null),
            new DirectoryActionCancelProgress(reports.Add), CancellationToken.None);
        var final = reports[^1];
        Assert.Equal(length, final.BytesTransferred);
        Assert.Equal(length, final.TotalBytes);
        Assert.Contains("复制校验完成", final.CurrentActionDescription);
        Assert.Equal(1, reports.Count(report => report.TotalBytes is not null));
    }

    [Fact]
    public async Task DirectoryStreamActionProgressCanCancelWithoutChangingSource()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        File.WriteAllBytes(source + ":payload", new byte[1024 * 1024]);
        using var cancellation = new CancellationTokenSource();
        var reports = new List<SysMgr.Core.Queue.OperationProgress>();
        var progress = new DirectoryActionCancelProgress(value => { reports.Add(value); cancellation.Cancel(); });
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(new OperationAction(
            ActionKind.CopyDirectoryStreams, source, stage, 0, null, null, null, null, null, null, null), progress, cancellation.Token));
        var report = Assert.Single(reports);
        Assert.InRange(report.BytesTransferred!.Value, 1, 1024 * 1024 - 1);
        Assert.Contains("目录备用数据流", report.CurrentActionDescription);
        Assert.Equal(1024 * 1024, File.ReadAllBytes(source + ":payload").Length);
        Assert.Equal(report.BytesTransferred, File.ReadAllBytes(stage + ":payload").LongLength);
    }

    private sealed class DirectoryActionCancelProgress(Action<SysMgr.Core.Queue.OperationProgress> report) : IProgress<SysMgr.Core.Queue.OperationProgress>
    {
        public void Report(SysMgr.Core.Queue.OperationProgress value) => report(value);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("ancestor")]
    [InlineData("prefix-sibling")]
    public async Task DirectoryStreamActionReadsCurrentExclusions(string mode)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("parent/source");
        var target = ws.CreateDirectory("stage");
        File.WriteAllText(source + ":payload", "source stream");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        var excluded = mode == "source" ? source : mode == "ancestor" ? Path.GetDirectoryName(source)! : source + "-other";
        await config.UpdateAsync("app", new { ExcludePaths = excluded }, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!, cleanupConfig: config);
        var action = new OperationAction(ActionKind.CopyDirectoryStreams, source, target, 0, null, null, null, null, null, null, null);
        if (mode == "prefix-sibling")
        {
            await executor.ExecuteAsync(action, null, CancellationToken.None);
            Assert.Equal("source stream", File.ReadAllText(target + ":payload"));
        }
        else
        {
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.Empty(new FileStreamQuery().Enumerate(target).Where(name => name != "::$DATA"));
        }
        Assert.Equal("source stream", File.ReadAllText(source + ":payload"));
    }

    [Fact]
    public async Task DirectoryStreamActionFailureDoesNotClaimCompleteAutomaticRecovery()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        File.WriteAllText(source + ":payload", "source directory data");
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var action = new OperationAction(ActionKind.CopyDirectoryStreams, source, stage, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "stream-action-failure", "owned partial sample",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action, action], false, true);
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.True(result.RequiresManualRecovery);
        Assert.NotNull(result.RollbackOpId);
        Assert.Contains(result.Warnings!, warning => warning.Contains("无备份步骤"));
        Assert.Equal("source directory data", File.ReadAllText(source + ":payload"));
        Assert.Equal("source directory data", File.ReadAllText(stage + ":payload"));
    }

    [Fact]
    public async Task DirectoryStreamsSurviveRealQueueDeleteAndRestoreWithNativeSpaceQueries()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var child = ws.CreateDirectory("source/child");
        var file = ws.CreateFile("source/child/data", "main content");
        File.WriteAllText(source + ":root", "root stream");
        File.WriteAllText(child + ":child", "child stream");
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy(),
            directoryStreamCopy: new DirectoryStreamCopy(), availableBytes: SysMgr.Infra.Native.DiskSpaceNative.GetAvailableBytes,
            allocationUnit: SysMgr.Infra.Native.DiskSpaceNative.GetAllocationUnitBytes);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor, new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var plan = new OperationPlan(Guid.NewGuid(), "test", "directory-stream-queue", "owned queue sample", SysMgr.Core.Safety.SafetyLevel.Medium,
            [new OperationAction(ActionKind.DeleteFile, source, null, 12, null, null, null, null, null, null, null)], false, true);
        var deleted = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.True(deleted.Success, deleted.Error);
        Assert.False(Directory.Exists(source));
        var restored = await queue.RestoreAsync(plan.PlanId, CancellationToken.None);
        Assert.True(restored.Success, string.Join("; ", restored.Conflicts));
        Assert.Equal("main content", File.ReadAllText(file));
        Assert.Equal("root stream", File.ReadAllText(source + ":root"));
        Assert.Equal("child stream", File.ReadAllText(child + ":child"));
    }

    [Theory]
    [InlineData(1, 1024)]
    [InlineData(4096, 2048)]
    public async Task OptInDirectoryStreamRestoreSpaceFailureCreatesNoStageAndAllowsRetry(long unit, long available)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        File.WriteAllBytes(source + ":payload", new byte[2048]);
        var root = ws.CreateDirectory("rollback");
        SysMgr.Core.Rollback.FileRollbackEngine Open(long space) => new(root, new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), directoryStreamCopy: new DirectoryStreamCopy(), availableBytes: _ => space, allocationUnit: _ => unit);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "restore-budget", "owned restore budget", SysMgr.Core.Safety.SafetyLevel.Medium,
            [new OperationAction(ActionKind.DeleteFile, source, null, 0, null, null, null, null, null, null, null)], false, true);
        await Open(long.MaxValue).CreateSnapshotAsync(plan, CancellationToken.None);
        Directory.Delete(source);
        var failed = await Open(available).RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.False(failed.Success);
        Assert.Contains(failed.Conflicts, conflict => conflict.Contains("目录恢复空间不足"));
        Assert.False(Directory.Exists(source));
        Assert.Empty(Directory.EnumerateDirectories(ws.Root, ".sysmgr-restore-*"));
        var retried = await Open(long.MaxValue).RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.True(retried.Success, string.Join("; ", retried.Conflicts));
        Assert.Equal(new byte[2048], File.ReadAllBytes(source + ":payload"));
    }

    [Fact]
    public async Task DirectoryStreamRestoreRejectsChangedStagingContentBeforePublication()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        File.WriteAllBytes(source + ":payload", new byte[128]);
        var root = ws.CreateDirectory("rollback");
        SysMgr.Core.Rollback.FileRollbackEngine Open(SysMgr.Core.SystemAccess.IDirectoryStreamCopy copier) => new(root, new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), directoryStreamCopy: copier);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "staging", "owned staging sample", SysMgr.Core.Safety.SafetyLevel.Medium,
            [new OperationAction(ActionKind.DeleteFile, source, null, 0, null, null, null, null, null, null, null)], false, true);
        await Open(new DirectoryStreamCopy()).CreateSnapshotAsync(plan, CancellationToken.None);
        Directory.Delete(source);
        var failed = await Open(new ChangedDirectoryStreamStage()).RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.False(failed.Success);
        Assert.Contains(failed.Conflicts, conflict => conflict.Contains("暂存数据流与快照不一致"));
        Assert.False(Directory.Exists(source));
        var retry = await Open(new DirectoryStreamCopy()).RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.True(retry.Success, string.Join("; ", retry.Conflicts));
        Assert.Equal(new byte[128], File.ReadAllBytes(source + ":payload"));
    }

    private sealed class ChangedDirectoryStreamStage : SysMgr.Core.SystemAccess.IDirectoryStreamCopy
    {
        public async Task CopyAsync(string source, string stagingDirectory, CancellationToken ct, IProgress<long>? progress = null)
        {
            await new DirectoryStreamCopy().CopyAsync(source, stagingDirectory, ct, progress);
            File.WriteAllBytes(stagingDirectory + ":payload", Enumerable.Repeat((byte)1, 128).ToArray());
        }
    }

    [Fact]
    public async Task OptInSnapshotBudgetRejectsLinkedChildBeforeExternalStreamQuery()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var external = ws.CreateDirectory("external");
        File.WriteAllText(external + ":payload", "external content");
        var link = Path.Combine(source, "linked");
        new LinkManager().CreateJunction(link, external);
        try
        {
            var queries = new List<string>();
            var budgetQueried = false;
            var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
                fileStreams: new CallbackStreams(queries.Add), directoryStreamCopy: new DirectoryStreamCopy(),
                availableBytes: _ => { budgetQueried = true; return long.MaxValue; });
            var plan = new OperationPlan(Guid.NewGuid(), "test", "linked-budget", "owned link sample", SysMgr.Core.Safety.SafetyLevel.Medium,
                [new OperationAction(ActionKind.DeleteFile, source, null, 0, null, null, null, null, null, null, null)], false, true);
            await Assert.ThrowsAsync<IOException>(() => engine.CreateSnapshotAsync(plan, CancellationToken.None));
            Assert.False(budgetQueried);
            Assert.DoesNotContain(queries, path => path.StartsWith(link, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(external, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("external content", File.ReadAllText(external + ":payload"));
            Assert.True(Directory.Exists(link));
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData(1, 1024)]
    [InlineData(4096, 2048)]
    public async Task OptInDirectoryStreamSnapshotRejectsInsufficientLogicalSpace(long unit, long available)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        File.WriteAllBytes(source + ":payload", new byte[2048]);
        var root = ws.CreateDirectory("rollback");
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(root, new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), directoryStreamCopy: new DirectoryStreamCopy(), availableBytes: _ => available, allocationUnit: _ => unit);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "budget", "owned budget sample", SysMgr.Core.Safety.SafetyLevel.Medium,
            [new OperationAction(ActionKind.DeleteFile, source, null, 0, null, null, null, null, null, null, null)], false, true);
        var error = await Assert.ThrowsAsync<IOException>(() => engine.CreateSnapshotAsync(plan, CancellationToken.None));
        Assert.Contains("目录备份空间不足", error.Message);
        Assert.Equal(2048, File.ReadAllBytes(source + ":payload").Length);
        Assert.False(Directory.Exists(Path.Combine(root, plan.PlanId.ToString("N"))));
    }

    [Fact]
    public async Task EmptyDirectoryStreamCopyPreservesOrdinaryChildrenAndRejectsExistingTargetStream()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        var sourceFile = ws.CreateFile("source/source-child", "source child");
        var stageFile = ws.CreateFile("stage/stage-child", "stage child");
        var copier = new DirectoryStreamCopy();
        await copier.CopyAsync(source, stage, CancellationToken.None);
        Assert.Equal("source child", File.ReadAllText(sourceFile));
        Assert.Equal("stage child", File.ReadAllText(stageFile));
        Assert.False(File.Exists(Path.Combine(stage, "source-child")));
        File.WriteAllText(stage + ":existing", "preserve target stream");
        await Assert.ThrowsAsync<IOException>(() => copier.CopyAsync(source, stage, CancellationToken.None));
        Assert.Equal("preserve target stream", File.ReadAllText(stage + ":existing"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DirectoryStreamCopyRejectsLinkedEndpointOrAncestor(bool targetLinked, bool ancestor)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = ws.CreateDirectory("stage");
        var external = ws.CreateDirectory("external");
        var nested = ws.CreateDirectory("external/nested");
        File.WriteAllText(source + ":payload", "source content");
        File.WriteAllText(external + ":payload", "external root");
        File.WriteAllText(nested + ":payload", "external nested");
        var alias = Path.Combine(ws.Root, "alias");
        new LinkManager().CreateJunction(alias, external);
        try
        {
            var endpoint = ancestor ? Path.Combine(alias, "nested") : alias;
            await Assert.ThrowsAsync<IOException>(() => new DirectoryStreamCopy().CopyAsync(
                targetLinked ? source : endpoint, targetLinked ? endpoint : target, CancellationToken.None));
            Assert.Equal("source content", File.ReadAllText(source + ":payload"));
            Assert.Equal("external root", File.ReadAllText(external + ":payload"));
            Assert.Equal("external nested", File.ReadAllText(nested + ":payload"));
            Assert.Empty(new FileStreamQuery().Enumerate(target).Where(name => name != "::$DATA"));
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptInDirectoryStreamRestoreCancellationKeepsBackupAndAllowsRetry(bool cancel)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var file = ws.CreateFile("source/data", "main");
        var payload = new byte[8 * 1024 * 1024];
        Random.Shared.NextBytes(payload);
        File.WriteAllBytes(source + ":payload", payload);
        var root = ws.CreateDirectory("rollback");
        SysMgr.Core.Rollback.FileRollbackEngine OpenEngine(SysMgr.Core.SystemAccess.IDirectoryStreamCopy copier) => new(root, new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileCopy: new WindowsFileCopy(), directoryStreamCopy: copier);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "cancel-directory-stream", "owned cancellation sample",
            SysMgr.Core.Safety.SafetyLevel.Medium,
            [new OperationAction(ActionKind.DeleteFile, source, null, 4, null, null, null, null, null, null, null)], false, true);
        var handle = await OpenEngine(new DirectoryStreamCopy()).CreateSnapshotAsync(plan, CancellationToken.None);
        var backupFile = Directory.EnumerateFiles(handle.SnapshotDir, "data", SearchOption.AllDirectories).Single();
        var backup = Path.GetDirectoryName(backupFile)!;
        File.Delete(file);
        Directory.Delete(source);
        using var cancellation = new CancellationTokenSource();
        string diagnostic;
        if (cancel)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OpenEngine(new CancelingDirectoryStreamRestore(cancellation, true)).RollbackAsync(plan.PlanId, cancellation.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            diagnostic = error.Message;
        }
        else
        {
            var failed = await OpenEngine(new CancelingDirectoryStreamRestore(cancellation, false)).RollbackAsync(plan.PlanId, CancellationToken.None);
            Assert.False(failed.Success);
            diagnostic = string.Join("; ", failed.Conflicts);
            Assert.Contains("injected directory stream write failure", diagnostic);
        }
        Assert.False(Directory.Exists(source));
        Assert.Equal(payload, File.ReadAllBytes(backup + ":payload"));
        var staging = Assert.Single(Directory.EnumerateDirectories(ws.Root, ".sysmgr-restore-*"));
        Assert.Contains(staging, diagnostic);
        Assert.InRange(File.ReadAllBytes(staging + ":payload").Length, 1, payload.Length - 1);
        var retry = await OpenEngine(new DirectoryStreamCopy()).RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.True(retry.Success, string.Join("; ", retry.Conflicts));
        Assert.Equal("main", File.ReadAllText(file));
        Assert.Equal(payload, File.ReadAllBytes(source + ":payload"));
    }

    private sealed class CancelingDirectoryStreamRestore(CancellationTokenSource cancellation, bool cancel) : SysMgr.Core.SystemAccess.IDirectoryStreamCopy
    {
        public Task CopyAsync(string source, string stagingDirectory, CancellationToken ct, IProgress<long>? progress = null)
            => new DirectoryStreamCopy().CopyAsync(source, stagingDirectory, ct, new DirectoryRestoreFaultProgress(cancellation, cancel));
    }

    private sealed class DirectoryRestoreFaultProgress(CancellationTokenSource cancellation, bool cancel) : IProgress<long>
    {
        public void Report(long value)
        {
            if (cancel) cancellation.Cancel();
            else throw new IOException("injected directory stream write failure");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptInDirectoryStreamsRoundTripThroughSnapshotAndRestore(bool changedBackup)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var child = ws.CreateDirectory("source/child");
        var file = ws.CreateFile("source/child/data", "main");
        File.WriteAllBytes(source + ":root", new byte[128]);
        File.WriteAllBytes(child + ":child", new byte[256]);
        File.WriteAllBytes(file + ":file", new byte[512]);
        var root = ws.CreateDirectory("rollback");
        SysMgr.Core.Rollback.FileRollbackEngine OpenEngine() => new(root, new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileCopy: new WindowsFileCopy(), directoryStreamCopy: new DirectoryStreamCopy());
        var plan = new OperationPlan(Guid.NewGuid(), "test", "directory-streams", "owned stream round trip",
            SysMgr.Core.Safety.SafetyLevel.Medium,
            [new OperationAction(ActionKind.DeleteFile, source, null, 4, null, null, null, null, null, null, null)], false, true);
        var handle = await OpenEngine().CreateSnapshotAsync(plan, CancellationToken.None);
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(handle.SnapshotDir, "manifest.json")));
        Assert.Equal(900, manifest.RootElement.GetProperty("TotalSizeBytes").GetInt64());
        File.Delete(file);
        Directory.Delete(child);
        Directory.Delete(source);
        if (changedBackup)
        {
            var backupFile = Directory.EnumerateFiles(handle.SnapshotDir, "data", SearchOption.AllDirectories).Single();
            var backupRoot = Path.GetDirectoryName(Path.GetDirectoryName(backupFile)!)!;
            File.WriteAllBytes(backupRoot + ":root", Enumerable.Repeat((byte)1, 128).ToArray());
            var rejected = await OpenEngine().RollbackAsync(plan.PlanId, CancellationToken.None);
            Assert.False(rejected.Success);
            Assert.Contains(rejected.Conflicts, conflict => conflict.Contains("目录备份数据流已变化"));
            Assert.False(Directory.Exists(source));
            File.WriteAllBytes(backupRoot + ":root", new byte[128]);
        }
        var result = await OpenEngine().RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.True(result.Success, string.Join("; ", result.Conflicts));
        Assert.Equal("main", File.ReadAllText(file));
        Assert.Equal(new byte[128], File.ReadAllBytes(source + ":root"));
        Assert.Equal(new byte[256], File.ReadAllBytes(child + ":child"));
        Assert.Equal(new byte[512], File.ReadAllBytes(file + ":file"));
    }

    [Fact]
    public async Task DirectorySnapshotSizeIncludesFileAlternateStreams()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var file = ws.CreateFile("source/data", "main");
        File.WriteAllBytes(file + ":payload", new byte[1024]);
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileCopy: new WindowsFileCopy());
        var action = new OperationAction(ActionKind.DeleteFile, source, null, 4, null, null, null, null, null, null, null);
        var handle = await engine.CreateSnapshotAsync(new OperationPlan(Guid.NewGuid(), "test", "size", "owned size sample",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true), CancellationToken.None);
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(handle.SnapshotDir, "manifest.json")));
        Assert.Equal(1028, manifest.RootElement.GetProperty("TotalSizeBytes").GetInt64());
        Assert.Equal("main", File.ReadAllText(file));
        Assert.Equal(1024, File.ReadAllBytes(file + ":payload").Length);
    }

    [Fact]
    public async Task DirectoryStreamCopyMidTransferCancellationKeepsSourceAndPartialStage()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var stage = ws.CreateDirectory("stage");
        var payload = new byte[8 * 1024 * 1024];
        Random.Shared.NextBytes(payload);
        File.WriteAllBytes(source + ":payload", payload);
        using var cancellation = new CancellationTokenSource();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DirectoryStreamCopy().CopyAsync(
            source, stage, cancellation.Token, new CancelDirectoryCopyProgress(cancellation)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(payload, File.ReadAllBytes(source + ":payload"));
        var partial = File.ReadAllBytes(stage + ":payload");
        Assert.InRange(partial.Length, 1, payload.Length - 1);
        Assert.Equal(payload.Take(partial.Length), partial);
    }

    private sealed class CancelDirectoryCopyProgress(CancellationTokenSource cancellation) : IProgress<long>
    {
        public void Report(long value) => cancellation.Cancel();
    }

    [Fact]
    public async Task DirectoryStreamCopierPreservesContentAndDoesNotOverwrite()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var target = ws.CreateDirectory("stage");
        File.WriteAllText(source + ":payload", "directory payload");
        File.WriteAllText(source + ":second", "second payload");
        var copier = new DirectoryStreamCopy();
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        await executor.ExecuteAsync(new OperationAction(ActionKind.CopyDirectoryStreams, source, target,
            0, null, null, null, null, null, null, null), null, CancellationToken.None);
        Assert.Equal(0, (int)ActionKind.DeleteFile);
        Assert.Equal(20, (int)ActionKind.CopyDirectoryStreams);
        Assert.Equal("directory payload", File.ReadAllText(target + ":payload"));
        Assert.Equal("second payload", File.ReadAllText(target + ":second"));
        File.WriteAllText(source + ":payload", "changed source");
        await Assert.ThrowsAsync<IOException>(() => copier.CopyAsync(source, target, CancellationToken.None));
        Assert.Equal("directory payload", File.ReadAllText(target + ":payload"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copier.CopyAsync(source, target, cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryStreamAddedToBackupPreventsIncompleteRestore(bool nested)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var child = ws.CreateDirectory("source/child");
        var file = ws.CreateFile("source/child/data", "backup content");
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy());
        var action = new OperationAction(ActionKind.DeleteFile, source, null, 14, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "restore-stream", "owned backup sample",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        var backupFile = Directory.EnumerateFiles(handle.SnapshotDir, "data", SearchOption.AllDirectories).Single();
        var backupChild = Path.GetDirectoryName(backupFile)!;
        var backupDirectory = nested ? backupChild : Path.GetDirectoryName(backupChild)!;
        var stream = backupDirectory + ":payload";
        File.WriteAllText(stream, "new backup directory stream");
        File.Delete(file);
        Directory.Delete(child);
        Directory.Delete(source);
        var result = await engine.RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains(result.Conflicts, conflict => conflict.Contains("目录包含备用数据流"));
        Assert.False(Directory.Exists(source));
        Assert.Equal("backup content", File.ReadAllText(backupFile));
        Assert.Equal("new backup directory stream", File.ReadAllText(stream));
        File.Delete(stream);
        var reopened = new SysMgr.Core.Rollback.FileRollbackEngine(Path.Combine(ws.Root, "rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy());
        var retry = await reopened.RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.True(retry.Success, string.Join("; ", retry.Conflicts));
        Assert.Equal("backup content", File.ReadAllText(file));
        Assert.True(Directory.Exists(child));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryStreamSnapshotFailureStopsRealQueueBeforeDeletion(bool nested)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var directory = nested ? ws.CreateDirectory("source/child") : source;
        var stream = directory + ":payload";
        File.WriteAllText(stream, "directory stream content");
        var file = ws.CreateFile("source/data", "ordinary content");
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null,
            fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy());
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor,
            new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "operations.jsonl")));
        var action = new OperationAction(ActionKind.DeleteFile, source, null, 16, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "snapshot-stream", "owned directory sample",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("目录包含备用数据流", result.Error);
        Assert.Null(result.RollbackOpId);
        Assert.False(result.RequiresManualRecovery);
        Assert.Equal("directory stream content", File.ReadAllText(stream));
        Assert.Equal("ordinary content", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EmptyDirectoryRemovalPreservesDirectoryStreams(bool nested, bool addedBeforeDeletion)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var child = ws.CreateDirectory("source/child");
        var protectedDirectory = nested ? child : source;
        var streamPath = protectedDirectory + ":payload";
        var calls = 0;
        var streams = new CallbackStreams(path =>
        {
            if (Path.GetFullPath(path) == Path.GetFullPath(protectedDirectory)
                && ++calls == 2 && addedBeforeDeletion)
                File.WriteAllText(streamPath, "late directory data");
        });
        if (!addedBeforeDeletion) File.WriteAllText(streamPath, "directory data");
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(),
            null!, null!, null!, streams);
        var action = new OperationAction(ActionKind.RemoveEmptyDirectoryTree, source, null, 0, null, null, null, null, null, null, null);
        var error = await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
        Assert.Contains("备用数据流", error.Message);
        Assert.Equal(addedBeforeDeletion ? "late directory data" : "directory data", File.ReadAllText(streamPath));
        Assert.True(Directory.Exists(source));
        Assert.True(Directory.Exists(child));
        Assert.Equal(addedBeforeDeletion ? 2 : 1, calls);
    }

    [Fact]
    public async Task EmptyDirectoryRemovalRejectsLinkedAncestor()
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        var kept = ws.CreateDirectory("external/empty");
        var link = Path.Combine(ws.Root, "alias");
        new LinkManager().CreateJunction(link, external);
        try
        {
            var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!);
            var action = new OperationAction(ActionKind.RemoveEmptyDirectoryTree, Path.Combine(link, "empty"),
                null, 0, null, null, null, null, null, null, null);
            await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.True(Directory.Exists(kept));
        }
        finally { Directory.Delete(link); }
    }

    private sealed class CallbackStreams(Action<string> beforeRead) : SysMgr.Core.SystemAccess.IFileStreams
    {
        public IReadOnlyList<string> Enumerate(string path)
        {
            beforeRead(path);
            return new FileStreamQuery().Enumerate(path);
        }
    }

    [Theory]
    [InlineData(ActionKind.CopyFile, "file")]
    [InlineData(ActionKind.MoveFile, "file")]
    [InlineData(ActionKind.CopyFile, "ancestor")]
    [InlineData(ActionKind.MoveFile, "ancestor")]
    [InlineData(ActionKind.CopyFile, "prefix-sibling")]
    [InlineData(ActionKind.MoveFile, "prefix-sibling")]
    public async Task FileMigrationReadsCurrentSourceProtectionBeforeStarting(ActionKind kind, string mode)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source/data", "source content");
        var destination = Path.Combine(ws.Root, "destination", "data");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!, cleanupConfig: config);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(kind, source, destination, 14, hash, null, null, null, null, null, null,
            StagingPath: destination + "." + Guid.NewGuid().ToString("N") + ".partial");
        var excluded = mode == "ancestor" ? Path.GetDirectoryName(source)! : mode == "prefix-sibling" ? source + "-other" : source;
        await config.UpdateAsync("app", new { ExcludePaths = excluded }, CancellationToken.None);
        if (mode == "prefix-sibling")
        {
            await executor.ExecuteAsync(action, null, CancellationToken.None);
            Assert.Equal("source content", File.ReadAllText(destination));
            Assert.Equal(kind == ActionKind.CopyFile, File.Exists(source));
        }
        else
        {
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.Equal("source content", File.ReadAllText(source));
            Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyDirectoryRemovalRespectsCurrentProtectedDescendants(bool relevant)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var kept = ws.CreateDirectory("source/kept");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        await config.UpdateAsync("app", new { ExcludePaths = relevant ? kept : source + "-other" }, CancellationToken.None);
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!, cleanupConfig: config);
        var action = new OperationAction(ActionKind.RemoveEmptyDirectoryTree, source, null, 0, null, null, null, null, null, null, null);
        if (relevant)
        {
            await Assert.ThrowsAsync<OperationPreconditionFailedException>(() => executor.ExecuteAsync(action, null, CancellationToken.None));
            Assert.True(Directory.Exists(kept));
        }
        else
        {
            await executor.ExecuteAsync(action, null, CancellationToken.None);
            Assert.False(Directory.Exists(source));
        }
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("io")]
    [InlineData("json")]
    [InlineData("unauthorized")]
    [InlineData("unsupported")]
    [InlineData("security")]
    public async Task UnverifiableCleanupSettingsRejectBeforePurgeWithoutClaimingIrreversibleChanges(string mode)
    {
        using var ws = new TempWorkspace();
        var target = ws.CreateDirectory("cache");
        var file = ws.CreateFile("cache/data", "preserve");
        SysMgr.Core.Config.IConfigStore config;
        if (mode == "relative")
        {
            config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
            await config.UpdateAsync("app", new { ExcludePaths = "relative-protected-path" }, CancellationToken.None);
        }
        else config = new UnreadableCleanupConfig(mode switch
        {
            "io" => new IOException("read failed"),
            "json" => new System.Text.Json.JsonException("invalid settings"),
            "unauthorized" => new UnauthorizedAccessException("access denied"),
            "unsupported" => new NotSupportedException("unsupported storage"),
            _ => new System.Security.SecurityException("settings access blocked")
        });
        var registry = new FakeRegistry();
        var executor = new WindowsOperationExecutor(registry, null!, null!, new FakeRecycleBin(), null!, null!, null!, cleanupConfig: config);
        var engine = new SysMgr.Core.Rollback.FileRollbackEngine(ws.CreateDirectory("rb"), registry);
        var queue = new SysMgr.Core.Queue.DestructiveOpQueue(engine, executor,
            new SysMgr.Core.Logging.OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var action = new OperationAction(ActionKind.Purge, target, null, 8, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "cleanup", "test", "invalid exclusion settings",
            SysMgr.Core.Safety.SafetyLevel.High, [action], true, true);
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.False(result.RequiresManualRecovery);
        Assert.Contains("无法复核最新排除设置", result.Error);
        Assert.Equal("preserve", File.ReadAllText(file));
    }

    private sealed class UnreadableCleanupConfig(Exception error) : SysMgr.Core.Config.IConfigStore
    {
        public Task<T?> GetAsync<T>(string sectionKey, CancellationToken ct) => Task.FromException<T?>(error);
        public Task UpdateAsync<T>(string sectionKey, T value, CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAsync(string sectionKey, CancellationToken ct) => throw new NotSupportedException();
    }

    public static IEnumerable<object[]> Kinds => Enum.GetValues<ActionKind>().Select(kind => new object[] { kind });

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task PreCanceledActionNeverDispatches(ActionKind kind)
    {
        var recycleBin = new FakeRecycleBin { Size = 4096 };
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, recycleBin, null!, null!, null!);
        var action = new OperationAction(kind, WindowsOperationExecutor.RecycleBinTarget,
            null, 0, null, null, null, null, null, null, null);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(action, null, cts.Token));
        Assert.False(recycleBin.Emptied);
        Assert.Equal(4096, recycleBin.Size);
    }
}
