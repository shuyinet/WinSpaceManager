using SysMgr.Core.Queue;
using SysMgr.Core.Logging;
using SysMgr.Core.Rollback;
using SysMgr.Modules.Migration;
using SysMgr.Modules;
using System.Security.Cryptography;
using SysMgr.Core.Operations;
using SysMgr.Infra;
using SysMgr.Modules.Tests.Fakes;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class MigrationCopyExecutionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalSourceRemovalRejectsNewProtectionOrAncestorLink(bool linkedParent)
    {
        using var ws = new TempWorkspace();
        var sourceDirectory = ws.CreateDirectory("source");
        var source = ws.CreateFile("source/data", "source content");
        var external = ws.CreateDirectory("external");
        var externalFile = ws.CreateFile("external/data", "source content");
        var saved = Path.Combine(ws.Root, "saved-source");
        var destination = Path.Combine(ws.Root, "target", "data");
        var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(), null!, null!, null!, cleanupConfig: config);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(ActionKind.MoveFile, source, destination, 14, hash, null, null, null, null, null, null);
        var changed = false;
        var progress = new ImmediateProgress(value =>
        {
            if (changed || value.CurrentActionDescription?.StartsWith("正在移除已校验源文件") != true) return;
            if (linkedParent)
            {
                Directory.Move(sourceDirectory, saved);
                new LinkManager().CreateJunction(sourceDirectory, external);
            }
            else Task.Run(() => config.UpdateAsync("app", new { ExcludePaths = source }, CancellationToken.None)).GetAwaiter().GetResult();
            changed = true;
        });
        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(action, progress, CancellationToken.None));
            Assert.True(changed);
            Assert.Contains("副本已保留，未删除源文件", error.Message);
            Assert.Equal("source content", File.ReadAllText(destination));
            Assert.Equal("source content", File.ReadAllText(externalFile));
            Assert.Equal("source content", File.ReadAllText(linkedParent ? Path.Combine(saved, "data") : source));
        }
        finally { if (changed && linkedParent) Directory.Delete(sourceDirectory); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeBackupRestoreCancelsDuringFileCopyAndRetriesWithStreamsIntact(bool singleFile)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("original");
        var file = ws.CreateFile("original/data.bin", "");
        File.WriteAllBytes(file, new byte[8 * 1024 * 1024]);
        File.WriteAllText(file + ":metadata", "named stream content");
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var action = new OperationAction(ActionKind.DeleteFile, singleFile ? file : source, null, null, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "cancel native restore", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        if (singleFile) File.Delete(file);
        else Directory.Delete(source, recursive: true); // Fixed owned workspace child.
        using var cancellation = new CancellationTokenSource();
        var copy = new CancelDuringNativeCopy(cancellation);
        var canceling = new FileRollbackEngine(root, new FakeRegistry(), null, fileCopy: copy);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceling.RollbackAsync(handle.OpId, cancellation.Token));
        Assert.True(copy.ObservedBytes > 0);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Contains(".sysmgr-restore-", error.Message);
        Assert.False(File.Exists(file));
        if (!singleFile)
        {
            Assert.False(Directory.Exists(source));
            Assert.Single(Directory.GetDirectories(ws.Root, ".sysmgr-restore-*"));
        }
        var retry = await new FileRollbackEngine(root, new FakeRegistry(), null, fileCopy: new WindowsFileCopy())
            .RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(retry.Success);
        Assert.Equal(8 * 1024 * 1024, new FileInfo(file).Length);
        Assert.Equal("named stream content", File.ReadAllText(file + ":metadata"));
    }

    private sealed class CancelDuringNativeCopy(CancellationTokenSource cancellation) : SysMgr.Core.SystemAccess.IFileCopy
    {
        public long ObservedBytes { get; private set; }
        public void Copy(string source, string destination, CancellationToken ct)
            => SysMgr.Infra.Native.Kernel32Native.CopyFilePreservingStreams(source, destination, ct, (copied, _) =>
            {
                ObservedBytes = Math.Max(ObservedBytes, copied);
                if (copied > 0) cancellation.Cancel();
            });
    }

    [Fact]
    public async Task LinkedSnapshotDirectoryIsListedAsUnreadableAndCannotRestore()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original content");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var action = new OperationAction(ActionKind.DeleteFile, source, null, null, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "snapshot link", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        var saved = Path.Combine(ws.Root, "saved-snapshot");
        Directory.Move(handle.SnapshotDir, saved);
        var manifest = File.ReadAllBytes(Path.Combine(saved, "manifest.json"));
        new LinkManager().CreateJunction(handle.SnapshotDir, saved);
        try
        {
            File.Delete(source);
            var entries = new List<RollbackEntry>();
            await foreach (var entry in engine.EnumerateHistoryAsync(CancellationToken.None)) entries.Add(entry);
            Assert.Equal(SnapshotStatus.FailedNeedsManual, Assert.Single(entries).Status);
            var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.False(result.Success);
            Assert.Contains(result.Conflicts, conflict => conflict.Contains("未执行恢复"));
            Assert.False(File.Exists(source));
            Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(saved, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(saved, "files", "0", "source.txt")));
        }
        finally { Directory.Delete(handle.SnapshotDir); }
    }

    [Fact]
    public async Task MoveRollbackRejectsDestinationAncestorReplacedByJunction()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original content");
        var targetDirectory = ws.CreateDirectory("destination");
        var target = Path.Combine(targetDirectory, "data.txt");
        var outside = ws.CreateDirectory("external");
        var externalFile = ws.CreateFile("external/data.txt", "original content");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var action = new OperationAction(ActionKind.MoveFile, source, target, 16, hash, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "destination link", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true)
            { DestinationBackedRollback = true };
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        File.Move(source, target);
        var savedTarget = Path.Combine(ws.Root, "saved-destination");
        Directory.Move(targetDirectory, savedTarget);
        new LinkManager().CreateJunction(targetDirectory, outside);
        try
        {
            var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.False(result.Success);
            Assert.NotEmpty(result.Conflicts);
            Assert.False(File.Exists(source));
            Assert.Equal("original content", File.ReadAllText(externalFile));
            Assert.Equal("original content", File.ReadAllText(Path.Combine(savedTarget, "data.txt")));
        }
        finally { Directory.Delete(targetDirectory); }
    }

    [Fact]
    public async Task RestoreRejectsBackupAncestorReplacedByJunction()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original content");
        var outside = ws.CreateDirectory("external");
        var outsideFile = ws.CreateFile("external/source.txt", "external content");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var action = new OperationAction(ActionKind.DeleteFile, source, null, null, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "backup link", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        var backup = Assert.Single(Directory.GetFiles(handle.SnapshotDir, "source.txt", SearchOption.AllDirectories));
        var backupParent = Path.GetDirectoryName(backup)!;
        // Move only the owned snapshot directory; remove the junction before workspace disposal.
        Directory.Move(backupParent, Path.Combine(ws.Root, "saved-backup"));
        new LinkManager().CreateJunction(backupParent, outside);
        try
        {
            File.Delete(source);
            var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.False(result.Success);
            Assert.NotEmpty(result.Conflicts);
            Assert.False(File.Exists(source));
            Assert.Equal("external content", File.ReadAllText(outsideFile));
            Assert.Equal("original content", File.ReadAllText(Path.Combine(ws.Root, "saved-backup", "source.txt")));
        }
        finally { Directory.Delete(backupParent); }
    }

    [Theory]
    [InlineData("root")]
    [InlineData("ancestor-existing")]
    [InlineData("ancestor-missing")]
    public async Task LateDirectoryLinkPreventsDeleteAndRollbackCannotWriteThroughIt(string mode)
    {
        using var ws = new TempWorkspace();
        var sourceDirectory = ws.CreateDirectory("source");
        var original = ws.CreateFile("source/data.txt", "original content");
        var outside = ws.CreateDirectory("external");
        var outsideFile = Path.Combine(outside, "data.txt");
        if (mode != "ancestor-missing") File.WriteAllText(outsideFile, "external content");
        var movedOriginal = Path.Combine(ws.Root, "moved-original");
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var action = new OperationAction(ActionKind.DeleteFile, mode == "root" ? sourceDirectory : original,
            null, null, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "late link", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
        var queue = new DestructiveOpQueue(engine, Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var linked = false;
        try
        {
            var result = await queue.EnqueueAsync(plan, new ImmediateProgress(progress =>
            {
                if (linked || progress.Stage != OperationStage.Executing) return;
                Directory.Move(sourceDirectory, movedOriginal);
                new LinkManager().CreateJunction(sourceDirectory, outside);
                linked = true;
            }), CancellationToken.None);
            Assert.True(linked);
            Assert.False(result.Success);
            Assert.True(result.RequiresManualRecovery);
            Assert.True(Directory.Exists(sourceDirectory));
            Assert.True(File.GetAttributes(sourceDirectory).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal("original content", File.ReadAllText(Path.Combine(movedOriginal, "data.txt")));
            if (mode == "ancestor-missing") Assert.False(File.Exists(outsideFile));
            else Assert.Equal("external content", File.ReadAllText(outsideFile));
            Assert.NotEmpty(Directory.GetFiles(root, "data.txt", SearchOption.AllDirectories));
        }
        finally { if (linked) Directory.Delete(sourceDirectory); }
    }

    [Theory]
    [InlineData("root")]
    [InlineData("ancestor")]
    [InlineData("nested")]
    public async Task FileSnapshotRejectsLinksWithoutCopyingExternalContent(string mode)
    {
        using var ws = new TempWorkspace();
        var external = ws.CreateDirectory("external");
        var outside = ws.CreateFile("external/data.txt", "keep external content");
        var alias = Path.Combine(ws.Root, "alias");
        string source;
        if (mode == "nested")
        {
            source = ws.CreateDirectory("source");
            ws.CreateFile("source/own.txt", "own data");
            alias = Path.Combine(source, "linked-child");
        }
        else source = mode == "root" ? alias : Path.Combine(alias, "data.txt");
        new LinkManager().CreateJunction(alias, external);
        try
        {
            var root = ws.CreateDirectory("rb");
            var engine = new FileRollbackEngine(root, new FakeRegistry());
            var action = new OperationAction(ActionKind.DeleteFile, source, null, null, null, null, null, null, null, null, null);
            var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "link snapshot", SysMgr.Core.Safety.SafetyLevel.Medium, [action], false, true);
            await Assert.ThrowsAsync<IOException>(() => engine.CreateSnapshotAsync(plan, CancellationToken.None));
            Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
            Assert.Equal("keep external content", File.ReadAllText(outside));
            Assert.True(Directory.Exists(alias));
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData("target-main", false)]
    [InlineData("source-stream", false)]
    [InlineData("target-stream", false)]
    [InlineData("new-source-stream", false)]
    [InlineData("removed-target-stream", false)]
    [InlineData("target-main", true)]
    [InlineData("source-stream", true)]
    [InlineData("target-stream", true)]
    [InlineData("new-source-stream", true)]
    [InlineData("removed-target-stream", true)]
    public async Task ChangesAfterPublicationPreventSourceDeletion(string scenario, bool queued)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.bin", "original main content");
        File.WriteAllText(source + ":details", "original stream");
        var destination = Path.Combine(ws.Root, "target.bin");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var changed = false;
        var progress = new ImmediateProgress(value =>
        {
            if (changed || value.CurrentActionDescription?.StartsWith("正在复查源文件内容") != true) return;
            changed = true;
            switch (scenario)
            {
                case "target-main": File.WriteAllText(destination, "external main content"); break;
                case "source-stream": File.WriteAllText(source + ":details", "new source stream"); break;
                case "target-stream": File.WriteAllText(destination + ":details", "external stream"); break;
                case "new-source-stream": File.WriteAllText(source + ":new", "new stream"); break;
                case "removed-target-stream": File.Delete(destination + ":details"); break;
            }
        });
        var action = Copy(source, destination, hash) with { Kind = ActionKind.MoveFile };
        if (queued)
        {
            var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry(), null, fileStreams: new FileStreamQuery());
            var queue = new DestructiveOpQueue(engine, Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
            var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "move conflict", SysMgr.Core.Safety.SafetyLevel.Medium,
                [action], false, true, DestinationBackedRollback: true);
            var result = await queue.EnqueueAsync(plan, progress, CancellationToken.None);
            Assert.False(result.Success);
            Assert.True(result.RequiresManualRecovery);
        }
        else await Assert.ThrowsAnyAsync<IOException>(() => Executor().ExecuteAsync(action, progress, CancellationToken.None));
        Assert.True(changed);
        Assert.Equal("original main content", File.ReadAllText(source));
        Assert.Equal(scenario == "source-stream" ? "new source stream" : "original stream", File.ReadAllText(source + ":details"));
        if (scenario == "new-source-stream") Assert.Equal("new stream", File.ReadAllText(source + ":new"));
        Assert.True(File.Exists(destination));
        if (scenario == "target-main") Assert.Equal("external main content", File.ReadAllText(destination));
        if (scenario == "target-stream") Assert.Equal("external stream", File.ReadAllText(destination + ":details"));
        if (scenario == "removed-target-stream") Assert.False(File.Exists(destination + ":details"));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("unchanged", false)]
    [InlineData("main", true)]
    [InlineData("stream", true)]
    [InlineData("added", true)]
    [InlineData("removed", true)]
    public async Task DestinationBackedRestoreChecksContentBeforeMovingItBack(string change, bool plannedHash)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original main");
        File.WriteAllText(source + ":details", "original stream");
        var destination = Path.Combine(ws.Root, "target.txt");
        var hash = plannedHash ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))) : null;
        var action = Copy(source, destination, hash) with { Kind = ActionKind.MoveFile };
        var plan = new OperationPlan(Guid.NewGuid(), "test", "test", "move restore", SysMgr.Core.Safety.SafetyLevel.Medium,
            [action], false, true, DestinationBackedRollback: true);
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry(), null, fileStreams: new FileStreamQuery());
        await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        await Executor().ExecuteAsync(action, null, CancellationToken.None);
        Assert.False(File.Exists(source));
        if (change == "main") File.WriteAllText(destination, "later main");
        if (change == "stream") File.WriteAllText(destination + ":details", "later stream");
        if (change == "added") File.WriteAllText(destination + ":new", "later addition");
        if (change == "removed") File.Delete(destination + ":details");
        var result = await new FileRollbackEngine(root, new FakeRegistry(), null, fileStreams: new FileStreamQuery())
            .RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(change == "unchanged", result.Success);
        Assert.Equal(change == "unchanged", File.Exists(source));
        Assert.Equal(change != "unchanged", File.Exists(destination));
        if (result.Success)
        {
            Assert.Equal("original main", File.ReadAllText(source));
            Assert.Equal("original stream", File.ReadAllText(source + ":details"));
        }
        else
        {
            Assert.NotEmpty(result.Conflicts);
            Assert.True(File.Exists(result.FailureReportPath));
            if (change == "main") Assert.Equal("later main", File.ReadAllText(destination));
            if (change == "stream") Assert.Equal("later stream", File.ReadAllText(destination + ":details"));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100000)]
    [InlineData(131071)]
    [InlineData(131072)]
    [InlineData(131073)]
    public async Task MoveReportsVerificationAndPublicationBeforeRemovingSource(int length)
    {
        using var ws = new TempWorkspace();
        var content = new string('x', length);
        var source = ws.CreateFile("source.bin", content);
        var destination = Path.Combine(ws.Root, "target.bin");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var descriptions = new List<string>();
        await Executor().ExecuteAsync(Copy(source, destination, hash) with { Kind = ActionKind.MoveFile },
            new ImmediateProgress(value => descriptions.Add(value.CurrentActionDescription ?? "")), CancellationToken.None);
        var verification = descriptions.FindIndex(value => value.StartsWith("正在校验目标内容"));
        var publication = descriptions.FindIndex(value => value.StartsWith("正在发布已校验副本"));
        var sourceCheck = descriptions.FindIndex(value => value.StartsWith("正在复查源文件内容"));
        var deletion = descriptions.FindIndex(value => value.StartsWith("正在移除已校验源文件"));
        Assert.True(verification >= 0 && publication > verification && sourceCheck > publication && deletion > sourceCheck);
        Assert.False(File.Exists(source));
        Assert.Equal(content, File.ReadAllText(destination));
    }

    [Fact]
    public async Task CancelAtTargetVerificationKeepsSourceAndRemovesUnpublishedCopy()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.bin", new string('x', 100000));
        var destination = Path.Combine(ws.Root, "target.bin");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        using var cancellation = new CancellationTokenSource();
        var verificationSeen = false;
        var progress = new ImmediateProgress(value =>
        {
            if (value.CurrentActionDescription?.StartsWith("正在校验目标内容") != true) return;
            verificationSeen = true;
            cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor().ExecuteAsync(
            Copy(source, destination, hash) with { Kind = ActionKind.MoveFile }, progress, cancellation.Token));
        Assert.True(verificationSeen);
        Assert.Equal(new string('x', 100000), File.ReadAllText(source));
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlannedNewDirectoryRejectsLateOccupantAndRollbackPreservesIt(bool fileOccupant)
    {
        using var ws = new TempWorkspace();
        var target = Path.Combine(ws.Root, "target");
        var action = new OperationAction(ActionKind.CreateDirectory, target, null, 0, null, null, null, null, null, null, null,
            DirectoryExistedAtPlanning: false);
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "directory collision", SysMgr.Core.Safety.SafetyLevel.Medium, [action], true, true);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry(), null, fileIdentity: new FileIdentityQuery());
        var queue = new DestructiveOpQueue(engine, Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var injected = false;
        var result = await queue.EnqueueAsync(plan, new ImmediateProgress(value =>
        {
            if (injected || value.Stage != OperationStage.Executing) return;
            injected = true;
            if (fileOccupant) File.WriteAllText(target, "new user file");
            else Directory.CreateDirectory(target);
        }), CancellationToken.None);
        Assert.True(injected);
        Assert.False(result.Success);
        if (fileOccupant) Assert.Equal("new user file", File.ReadAllText(target));
        else Assert.True(Directory.Exists(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryRollbackDistinguishesReplacementEmptyDirectory(bool replace)
    {
        using var ws = new TempWorkspace();
        var target = Path.Combine(ws.Root, "created");
        var action = new OperationAction(ActionKind.CreateDirectory, target, null, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "directory identity", SysMgr.Core.Safety.SafetyLevel.Medium, [action], true, true);
        var root = ws.CreateDirectory("rb");
        var identity = new FileIdentityQuery();
        var engine = new FileRollbackEngine(root, new FakeRegistry(), null, fileIdentity: identity);
        var queue = new DestructiveOpQueue(engine, Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        Assert.True((await queue.EnqueueAsync(plan, null, CancellationToken.None)).Success);
        if (replace)
        {
            var previous = identity.GetIdentity(target);
            Directory.Move(target, Path.Combine(ws.Root, "previous"));
            Directory.CreateDirectory(target);
            Assert.NotEqual(previous, identity.GetIdentity(target));
        }
        var result = await new FileRollbackEngine(root, new FakeRegistry(), null, fileIdentity: identity).RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(!replace, result.Success);
        Assert.Equal(replace, Directory.Exists(target));
    }

    [Fact]
    public async Task DirectoryRollbackPreservesReplacementJunctionAndExternalData()
    {
        using var ws = new TempWorkspace();
        var target = Path.Combine(ws.Root, "created");
        var external = ws.CreateDirectory("external");
        var data = ws.CreateFile("external/data.txt", "external user content");
        var action = new OperationAction(ActionKind.CreateDirectory, target, null, 0, null, null, null, null, null, null, null);
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "directory replacement", SysMgr.Core.Safety.SafetyLevel.Medium, [action], true, true);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        new LinkManager().CreateJunction(target, external);
        try
        {
            var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.False(result.Success);
            Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal("external user content", File.ReadAllText(data));
            Assert.Contains(result.Conflicts, conflict => conflict.Contains(target));
        }
        finally { Directory.Delete(target); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyRollbackChecksFileIdentityEvenWhenReplacementContentIsIdentical(bool replace)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "same content");
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var action = Copy(source, target, hash);
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "file identity", SysMgr.Core.Safety.SafetyLevel.Medium, [action], true, true);
        var root = ws.CreateDirectory("rb");
        var identity = new FileIdentityQuery();
        var engine = new FileRollbackEngine(root, new FakeRegistry(), null, fileIdentity: identity);
        var queue = new DestructiveOpQueue(engine, Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        Assert.True((await queue.EnqueueAsync(plan, null, CancellationToken.None)).Success);
        var originalIdentity = identity.GetIdentity(target);
        if (replace)
        {
            File.Move(target, Path.Combine(ws.Root, "previous.txt"));
            File.Copy(source, target);
            Assert.NotEqual(originalIdentity, identity.GetIdentity(target));
        }
        var result = await new FileRollbackEngine(root, new FakeRegistry(), null, fileIdentity: identity)
            .RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(!replace, result.Success);
        Assert.Equal(replace, File.Exists(target));
        if (replace) Assert.Equal("same content", File.ReadAllText(target));
        Assert.Equal("same content", File.ReadAllText(source));
    }

    [Fact]
    public async Task FailedPublicationRollbackPreservesNewTargetEvenWhenContentMatchesSource()
    {
        using var ws = new TempWorkspace();
        var content = new string('x', 100000);
        var source = ws.CreateFile("source.bin", content);
        var target = Path.Combine(ws.Root, "target.bin");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var action = Copy(source, target, hash);
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "publication conflict",
            SysMgr.Core.Safety.SafetyLevel.Medium, [action], true, true);
        var queue = new DestructiveOpQueue(new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry()),
            Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var injected = false;
        var result = await queue.EnqueueAsync(plan, new ImmediateProgress(value =>
        {
            if (injected || value.BytesTransferred is not > 0) return;
            injected = true;
            File.WriteAllText(target, content);
        }), CancellationToken.None);
        Assert.True(injected);
        Assert.False(result.Success);
        Assert.Equal(content, File.ReadAllText(source));
        Assert.Equal(content, File.ReadAllText(target));
        Assert.Contains("无法确认", result.Error);
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DestinationCreatedDuringCopyIsNeverOverwritten(bool move, bool directoryCollision)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.bin", new string('x', 100000));
        var destination = Path.Combine(ws.Root, "target.bin");
        var injected = false;
        var progress = new ImmediateProgress(value =>
        {
            if (injected || value.BytesTransferred is not > 0) return;
            injected = true;
            if (directoryCollision)
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "keep.txt"), "new target data");
            }
            else File.WriteAllText(destination, "new target data");
        });
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var action = Copy(source, destination, hash) with { Kind = move ? ActionKind.MoveFile : ActionKind.CopyFile };
        await Assert.ThrowsAnyAsync<IOException>(() => Executor().ExecuteAsync(action, progress, CancellationToken.None));
        Assert.True(injected);
        Assert.Equal(new string('x', 100000), File.ReadAllText(source));
        Assert.Equal("new target data", File.ReadAllText(directoryCollision ? Path.Combine(destination, "keep.txt") : destination));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }

    private static WindowsOperationExecutor Executor() => new(
        new FakeRegistry(), new FakeServiceQuery(), new FakeTaskQuery(),
        new FakeRecycleBin(), new LinkManager(), new FakeProcessQuery(), new FakeKnownFolder());

    private static OperationAction Copy(string source, string target, string? hash) => new(
        ActionKind.CopyFile, source, target, null, hash, null, null, null, null, null, null);

    private sealed class FailAtJunctionExecutor(IOperationExecutor inner) : IOperationExecutor
    {
        public Task ExecuteAsync(OperationAction action, IProgress<OperationProgress>? progress, CancellationToken ct)
            => action.Kind == ActionKind.CreateJunction
                ? Task.FromException(new IOException("simulated junction failure"))
                : inner.ExecuteAsync(action, progress, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealQueueCommitsOrRestoresFolderMigration(bool failAtJunction)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/empty/deep");
        Directory.SetLastWriteTimeUtc(Path.Combine(source, "empty", "deep"), new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        ws.CreateFile("source/content.txt", "keep content");
        var acl = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(source));
        acl.SetAccessRuleProtection(true, true);
        FileSystemAclExtensions.SetAccessControl(new DirectoryInfo(source), acl);
        var expectedAccess = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(source))
            .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
        var expectedTime = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(source, expectedTime);
        var target = Path.Combine(ws.Root, "target");
        var ctx = new FakeModuleContext();
        var migration = new MigrationService();
        await migration.InitializeAsync(ctx, CancellationToken.None);
        await migration.EnqueueMigrationAsync(new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder,
            new[] { source }, target, true, true), null, CancellationToken.None);
        var plan = Assert.Single(ctx.Queue.Plans);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry(), null, fileIdentity: new FileIdentityQuery());
        IOperationExecutor executor = failAtJunction ? new FailAtJunctionExecutor(Executor()) : Executor();
        var queue = new DestructiveOpQueue(engine, executor,
            new OperationLogger(Path.Combine(ws.Root, "history.jsonl")));
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.Equal(!failAtJunction, result.Success);
        var entries = new List<RollbackEntry>();
        await foreach (var entry in engine.EnumerateHistoryAsync(CancellationToken.None)) entries.Add(entry);
        Assert.Equal(failAtJunction ? SnapshotStatus.RolledBack : SnapshotStatus.Committed, Assert.Single(entries).Status);
        if (failAtJunction)
        {
            Assert.Equal("keep content", File.ReadAllText(Path.Combine(source, "content.txt")));
            Assert.True(Directory.Exists(Path.Combine(source, "empty", "deep")));
            Assert.Equal(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc), Directory.GetLastWriteTimeUtc(Path.Combine(source, "empty", "deep")));
            Assert.False(Directory.Exists(target));
            Assert.Equal(expectedTime, Directory.GetLastWriteTimeUtc(source));
            Assert.Equal(expectedAccess, FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(source))
                .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
            Assert.DoesNotContain("回滚失败", result.Error ?? "");
        }
        else
        {
            Assert.True(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal(expectedTime, Directory.GetLastWriteTimeUtc(target));
            Assert.Equal(expectedAccess, FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(target))
                .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
            Assert.Equal("keep content", File.ReadAllText(Path.Combine(source, "content.txt")));
            var rollback = await engine.RollbackAsync(plan.PlanId, CancellationToken.None);
            Assert.True(rollback.Success);
            Assert.False(File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint));
            Assert.False(Directory.Exists(target));
            Assert.Equal(expectedTime, Directory.GetLastWriteTimeUtc(source));
            Assert.Equal(expectedAccess, FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(source))
                .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
        }
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FolderMoveExecutesRealPlanAndCanRollback(int phase)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/empty/deep");
        Directory.SetLastWriteTimeUtc(Path.Combine(source, "empty", "deep"), new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        ws.CreateFile("source/content/data.txt", "important content");
        var destination = Path.Combine(ws.Root, "target");
        var ctx = new FakeModuleContext();
        var service = new MigrationService();
        await service.InitializeAsync(ctx, CancellationToken.None);
        await service.EnqueueMigrationAsync(new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder,
            new[] { source }, destination, phase >= 3, true), null, CancellationToken.None);
        var plan = Assert.Single(ctx.Queue.Plans);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rollback"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        var executor = Executor();
        foreach (var action in plan.Actions)
        {
            if (phase == 1 && action.Kind == ActionKind.RemoveEmptyDirectoryTree) break;
            if (phase == 4 && action.Kind == ActionKind.CreateJunction) break;
            await executor.ExecuteAsync(action, null, CancellationToken.None);
        }
        if (phase > 0)
        {
            var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Equal("important content", File.ReadAllText(Path.Combine(source, "content", "data.txt")));
            Assert.True(Directory.Exists(Path.Combine(source, "empty", "deep")));
            Assert.Equal(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc), Directory.GetLastWriteTimeUtc(Path.Combine(source, "empty", "deep")));
            Assert.False(Directory.Exists(destination));
        }
        else
        {
            Assert.False(Directory.Exists(source));
            Assert.Equal("important content", File.ReadAllText(Path.Combine(destination, "content", "data.txt")));
            Assert.True(Directory.Exists(Path.Combine(destination, "empty", "deep")));
            Assert.Equal(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc), Directory.GetLastWriteTimeUtc(Path.Combine(destination, "empty", "deep")));
        }
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PurgeDoesNotFollowDirectoryJunctions(int scenario)
    {
        using var ws = new TempWorkspace();
        var cache = ws.CreateDirectory("cache");
        var outside = ws.CreateDirectory("important");
        var data = ws.CreateFile("important/data.txt", "must survive");
        var link = Path.Combine(cache, "linked");
        new LinkManager().CreateJunction(link, outside);
        var action = Copy(scenario == 0 ? cache : scenario == 1 ? link : Path.Combine(link, "data.txt"), "unused", null) with { Kind = ActionKind.Purge };
        await Executor().ExecuteAsync(action, null, CancellationToken.None);
        Assert.Equal("must survive", File.ReadAllText(data));
        Assert.True(Directory.Exists(outside));
    }
    private sealed class ImmediateProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderCopyRollbackPreservesSourceAndConflictingTarget(bool modifyTarget)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateFile("source/sub/data.txt", "original content");
        ws.CreateDirectory("source/empty/deep");
        var destination = Path.Combine(ws.Root, "target");
        var ctx = new FakeModuleContext();
        var migration = new MigrationService();
        await migration.InitializeAsync(ctx, CancellationToken.None);
        await migration.EnqueueMigrationAsync(new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder,
            new[] { source }, destination, false, false), null, CancellationToken.None);
        var plan = Assert.Single(ctx.Queue.Plans);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var queue = new DestructiveOpQueue(engine, Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        Assert.True((await queue.EnqueueAsync(plan, null, CancellationToken.None)).Success);
        Assert.Equal("original content", File.ReadAllText(Path.Combine(source, "sub", "data.txt")));
        var targetFile = Path.Combine(destination, "sub", "data.txt");
        if (modifyTarget) File.WriteAllText(targetFile, "new user content");
        var result = await new FileRollbackEngine(Path.Combine(ws.Root, "rb"), new FakeRegistry())
            .RollbackAsync(plan.PlanId, CancellationToken.None);
        Assert.Equal(!modifyTarget, result.Success);
        Assert.Equal("original content", File.ReadAllText(Path.Combine(source, "sub", "data.txt")));
        Assert.True(Directory.Exists(Path.Combine(source, "empty", "deep")));
        if (modifyTarget)
        {
            Assert.Equal("new user content", File.ReadAllText(targetFile));
            Assert.NotEmpty(result.Conflicts);
        }
        else Assert.False(Directory.Exists(destination));
    }
    [Theory]
    [InlineData("unchanged")]
    [InlineData("changed")]
    [InlineData("added")]
    [InlineData("removed")]
    public async Task CopyRollbackChecksAlternateStreamChanges(string scenario)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "main");
        File.WriteAllText(source + ":metadata", "original stream");
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var action = Copy(source, target, hash);
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "streams", SysMgr.Core.Safety.SafetyLevel.Medium, new[] { action }, true, true);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry(), null, fileStreams: new FileStreamQuery());
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        await Executor().ExecuteAsync(action, null, CancellationToken.None);
        await engine.RecordActionCompletedAsync(handle, 0, action, CancellationToken.None);
        if (scenario == "changed") File.WriteAllText(target + ":metadata", "modified stream");
        if (scenario == "added") File.WriteAllText(target + ":new", "new stream");
        if (scenario == "removed") File.Delete(target + ":metadata");
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.Equal(scenario == "unchanged", result.Success);
        Assert.Equal(scenario != "unchanged", File.Exists(target));
        Assert.Equal("main", File.ReadAllText(source));
        Assert.Equal("original stream", File.ReadAllText(source + ":metadata"));
    }
    private sealed class DamagedTargetStreams(bool remove) : SysMgr.Core.SystemAccess.IFileStreams
    {
        public IReadOnlyList<string> Enumerate(string path)
        {
            if (path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
            {
                if (remove) File.Delete(path + ":metadata");
                else File.WriteAllText(path + ":metadata", "damaged");
            }
            return new FileStreamQuery().Enumerate(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlternateStreamMismatchPreventsSourceDeletion(bool remove)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "main");
        File.WriteAllText(source + ":metadata", "original stream");
        var target = Path.Combine(ws.Root, "target.txt");
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(),
            null!, null!, null!, new DamagedTargetStreams(remove));
        await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(Copy(source, target, null) with
            { Kind = ActionKind.MoveFile }, null, CancellationToken.None));
        Assert.Equal("main", File.ReadAllText(source));
        Assert.Equal("original stream", File.ReadAllText(source + ":metadata"));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }
    private sealed class ConcurrentSourceWriter : SysMgr.Core.SystemAccess.IFileStreams
    {
        private bool _changed;
        public IReadOnlyList<string> Enumerate(string path)
        {
            if (!_changed && !path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
            { File.WriteAllText(path, "new user content"); _changed = true; }
            return new FileStreamQuery().Enumerate(path);
        }
    }

    [Fact]
    public async Task ChangedSourceAfterCopyIsNotDeleted()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var executor = new WindowsOperationExecutor(new FakeRegistry(), null!, null!, new FakeRecycleBin(),
            null!, null!, null!, new ConcurrentSourceWriter());
        await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(Copy(source, target, hash) with
            { Kind = ActionKind.MoveFile }, null, CancellationToken.None));
        Assert.Equal("new user content", File.ReadAllText(source));
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }
    [Fact]
    public async Task MoveVerifiesAndPreservesMultipleAlternateStreams()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "main content");
        File.WriteAllText(source + ":metadata", "metadata content");
        File.WriteAllBytes(source + ":binary", new byte[] { 1, 2, 3, 255 });
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        await Executor().ExecuteAsync(Copy(source, target, hash) with { Kind = ActionKind.MoveFile }, null, CancellationToken.None);
        Assert.False(File.Exists(source));
        Assert.Equal("main content", File.ReadAllText(target));
        Assert.Equal("metadata content", File.ReadAllText(target + ":metadata"));
        Assert.Equal(new byte[] { 1, 2, 3, 255 }, File.ReadAllBytes(target + ":binary"));
        Assert.Equal(3, new FileStreamQuery().Enumerate(target).Count);
    }
    [Fact]
    public async Task OccupiedStagingPathIsNotDeletedByFailedQueueOperation()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "source");
        var target = Path.Combine(ws.Root, "target.txt");
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        await File.WriteAllTextAsync(staging, "existing staged data");
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "staging collision", SysMgr.Core.Safety.SafetyLevel.Medium,
            new[] { Copy(source, target, null) with { StagingPath = staging } }, true, true);
        var queue = new DestructiveOpQueue(new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry()),
            Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Null(result.RollbackOpId);
        Assert.Equal("existing staged data", await File.ReadAllTextAsync(staging));
        Assert.Equal("source", File.ReadAllText(source));
        Assert.False(File.Exists(target));
    }
    [Fact]
    public async Task QueueCancellationBeforePublishingDoesNotInventRollbackConflict()
    {
        using var ws = new TempWorkspace();
        var source = Path.Combine(ws.Root, "source.bin");
        await File.WriteAllBytesAsync(source, new byte[16 * 1024 * 1024]);
        var target = Path.Combine(ws.Root, "target.bin");
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source)));
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "cancel move", SysMgr.Core.Safety.SafetyLevel.Medium,
            new[] { Copy(source, target, hash) with { Kind = ActionKind.MoveFile } }, true, true, DestinationBackedRollback: true);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var queue = new DestructiveOpQueue(engine, Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        using var cts = new CancellationTokenSource();
        var result = await queue.EnqueueAsync(plan, new ImmediateProgress(value =>
        {
            if (value.BytesTransferred > 0) cts.Cancel();
        }), cts.Token);
        Assert.False(result.Success);
        Assert.DoesNotContain("回滚失败", result.Error ?? "");
        var entries = new List<RollbackEntry>();
        await foreach (var entry in engine.EnumerateHistoryAsync(CancellationToken.None)) entries.Add(entry);
        Assert.Equal(SnapshotStatus.RolledBack, Assert.Single(entries).Status);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }
    [Fact]
    public async Task NativeCopyCanCancelBeforeAllBytesAreTransferred()
    {
        using var ws = new TempWorkspace();
        var source = Path.Combine(ws.Root, "source.bin");
        await File.WriteAllBytesAsync(source, new byte[16 * 1024 * 1024]);
        var target = Path.Combine(ws.Root, "target.bin");
        using var cts = new CancellationTokenSource();
        var interruptedPartway = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() =>
            SysMgr.Infra.Native.Kernel32Native.CopyFilePreservingStreams(source, target, cts.Token, (done, total) =>
            {
                if (done > 0 && done < total) { interruptedPartway = true; cts.Cancel(); }
            })));
        Assert.True(interruptedPartway);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }
    [Fact]
    public async Task CancelOnCopyProgressKeepsSourceAndRemovesTemporaryOutput()
    {
        using var ws = new TempWorkspace();
        var source = Path.Combine(ws.Root, "source.bin");
        await File.WriteAllBytesAsync(source, new byte[16 * 1024 * 1024]);
        var target = Path.Combine(ws.Root, "target.bin");
        using var cts = new CancellationTokenSource();
        var sawProgress = false;
        var progress = new ImmediateProgress(value =>
        {
            if (value.BytesTransferred > 0) { sawProgress = true; cts.Cancel(); }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor().ExecuteAsync(
            Copy(source, target, null) with { Kind = ActionKind.MoveFile }, progress, cts.Token));
        Assert.True(sawProgress);
        Assert.Equal(16 * 1024 * 1024, new FileInfo(source).Length);
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
    }
    [Fact]
    public async Task CopyByteProgressIsBoundToQueuePlanAndStep()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.bin", new string('x', 100000));
        var target = Path.Combine(ws.Root, "target.bin");
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "TEST", "copy", SysMgr.Core.Safety.SafetyLevel.Medium,
            new[] { Copy(source, target, null) }, true, true);
        var queue = new DestructiveOpQueue(new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry()),
            Executor(), new OperationLogger(Path.Combine(ws.Root, "log.jsonl")));
        var reports = new List<OperationProgress>();
        var result = await queue.EnqueueAsync(plan, new ImmediateProgress(reports.Add), CancellationToken.None);
        Assert.True(result.Success);
        var byteReports = reports.Where(value => value.TotalBytes.HasValue).ToArray();
        Assert.NotEmpty(byteReports);
        Assert.All(byteReports, value => { Assert.Equal(plan.PlanId, value.PlanId); Assert.Equal(0, value.CurrentActionIndex); Assert.Equal(1, value.TotalActions); });
        Assert.Contains(byteReports, value => value.BytesTransferred == new FileInfo(source).Length);
    }
    [Fact]
    public async Task PurgePreservesExcludedFilesAndSubtrees()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("cache");
        var keepFile = ws.CreateFile("cache/keep.txt", "keep");
        var keepDirectory = ws.CreateDirectory("cache/protected");
        var nested = ws.CreateFile("cache/protected/data.txt", "protected");
        var junk = ws.CreateFile("cache/delete.txt", "junk");
        await Executor().ExecuteAsync(Copy(root, "unused", null) with
        { Kind = ActionKind.Purge, ExcludedPaths = new[] { keepFile, keepDirectory } }, null, CancellationToken.None);
        Assert.True(File.Exists(keepFile));
        Assert.True(File.Exists(nested));
        Assert.False(File.Exists(junk));
    }
    [Fact]
    public async Task CopyPreservesProtectedFileAccessRules()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "content");
        var target = Path.Combine(ws.Root, "target.txt");
        var acl = FileSystemAclExtensions.GetAccessControl(new FileInfo(source));
        acl.SetAccessRuleProtection(true, true);
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
            System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        FileSystemAclExtensions.SetAccessControl(new FileInfo(source), acl);
        await Executor().ExecuteAsync(Copy(source, target, null), null, CancellationToken.None);
        var actual = FileSystemAclExtensions.GetAccessControl(new FileInfo(target));
        Assert.True(actual.AreAccessRulesProtected);
        Assert.Equal(FileSystemAclExtensions.GetAccessControl(new FileInfo(source)).GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access),
            actual.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
    }
    [Fact]
    public async Task CopyPreservesAlternateDataStream()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "main content");
        var target = Path.Combine(ws.Root, "target.txt");
        await File.WriteAllTextAsync(source + ":WinSpaceMetadata", "stream content");
        await Executor().ExecuteAsync(Copy(source, target, null), null, CancellationToken.None);
        Assert.Equal("main content", File.ReadAllText(target));
        Assert.Equal("stream content", File.ReadAllText(target + ":WinSpaceMetadata"));
    }
    [Fact]
    public async Task SourceCleanupPreservesFilesWrittenAfterScan()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var fresh = ws.CreateFile("source/new-data.txt", "must survive");
        var action = Copy(source, "unused", null) with { Kind = ActionKind.RemoveEmptyDirectoryTree };
        await Assert.ThrowsAsync<IOException>(() => Executor().ExecuteAsync(action, null, CancellationToken.None));
        Assert.Equal("must survive", File.ReadAllText(fresh));
    }
    [Fact]
    public async Task CopyPreservesTimesAndHiddenAttribute()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "payload");
        var target = Path.Combine(ws.Root, "target.txt");
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetCreationTimeUtc(source, time);
        File.SetLastWriteTimeUtc(source, time);
        File.SetAttributes(source, FileAttributes.Hidden | FileAttributes.Archive);
        await Executor().ExecuteAsync(Copy(source, target, null), null, CancellationToken.None);
        Assert.Equal(File.GetCreationTimeUtc(source), File.GetCreationTimeUtc(target));
        Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(target));
        Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.Hidden));
    }

    [Fact]
    public async Task ChangedSourceSizeCannotBeMoved()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "changed payload");
        var target = Path.Combine(ws.Root, "target.txt");
        var action = Copy(source, target, null) with { Kind = ActionKind.MoveFile, SizeBytes = 1 };
        await Assert.ThrowsAsync<IOException>(() => Executor().ExecuteAsync(action, null, CancellationToken.None));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }
    [Fact]
    public async Task CopyPreservesExistingPartialAndPublishesVerifiedContent()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "payload");
        var target = Path.Combine(ws.Root, "target.txt");
        var existingPartial = ws.CreateFile("target.txt.partial", "user data");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        await Executor().ExecuteAsync(Copy(source, target, hash), null, CancellationToken.None);
        Assert.Equal("payload", File.ReadAllText(target));
        Assert.Equal("payload", File.ReadAllText(source));
        Assert.Equal("user data", File.ReadAllText(existingPartial));
        Assert.Single(Directory.GetFiles(ws.Root, "*.partial"));
    }

    [Fact]
    public async Task CanceledCopyLeavesNoPublishedOrTemporaryFile()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "payload");
        var target = Path.Combine(ws.Root, "target.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Executor().ExecuteAsync(Copy(source, target, null), null, cts.Token));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
        Assert.Equal("payload", File.ReadAllText(source));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedCopyPreservesSourceAndCleansTemporaryFile(bool conflict)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "payload");
        var target = Path.Combine(ws.Root, "target.txt");
        if (conflict) ws.CreateFile("target.txt", "existing");
        var hash = conflict ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))) : "INVALID";
        await Assert.ThrowsAsync<IOException>(() => Executor().ExecuteAsync(Copy(source, target, hash), null, CancellationToken.None));
        Assert.Equal("payload", File.ReadAllText(source));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.partial"));
        if (conflict) Assert.Equal("existing", File.ReadAllText(target));
        else Assert.False(File.Exists(target));
    }
}
