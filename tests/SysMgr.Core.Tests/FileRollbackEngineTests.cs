using SysMgr.Core.Operations;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Core.Tests.Fakes;
using Xunit;

namespace SysMgr.Core.Tests;

public sealed class FileRollbackEngineTests
{
    [Fact]
    public void DirectoryStreamCopyRequiresQueryBeforeCreatingStorage()
    {
        using var ws = new TempWorkspace();
        var root = Path.Combine(ws.Root, "not-created");
        var error = Assert.Throws<ArgumentException>(() => new FileRollbackEngine(root, new FakeRegistry(), null,
            directoryStreamCopy: new NoopDirectoryStreamCopy()));
        Assert.Equal("fileStreams", error.ParamName);
        Assert.False(Directory.Exists(root));
    }

    private sealed class NoopDirectoryStreamCopy : SysMgr.Core.SystemAccess.IDirectoryStreamCopy
    {
        public Task CopyAsync(string source, string stagingDirectory, CancellationToken ct, IProgress<long>? progress = null)
            => Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryStreamPreventsIncompleteSnapshot(bool nested)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        var protectedDirectory = nested ? ws.CreateDirectory("source/child") : source;
        var file = ws.CreateFile("source/data", "keep");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry(), null,
            fileStreams: new DirectoryStreamSample(protectedDirectory));
        var plan = Plan(new OperationAction(ActionKind.DeleteFile, source, null, 4, null, null, null, null, null, null, null));
        var error = await Assert.ThrowsAsync<IOException>(() => engine.CreateSnapshotAsync(plan, CancellationToken.None));
        Assert.Contains("目录包含备用数据流", error.Message);
        Assert.Equal("keep", File.ReadAllText(file));
        Assert.True(Directory.Exists(protectedDirectory));
    }

    private sealed class DirectoryStreamSample(string protectedDirectory) : SysMgr.Core.SystemAccess.IFileStreams
    {
        public IReadOnlyList<string> Enumerate(string path) => Path.GetFullPath(path) == Path.GetFullPath(protectedDirectory)
            ? [":payload:$DATA"] : ["::$DATA"];
    }

    [Fact]
    public async Task ReportCreationFailureKeepsDiagnosticsWithoutReturningInvalidReportPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("original", "original content");
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null,
            16, null, null, null, null, null, null, null)), CancellationToken.None);
        var snapshot = new DirectoryInfo(handle.SnapshotDir);
        var originalAcl = FileSystemAclExtensions.GetAccessControl(snapshot);
        var originalSddl = originalAcl.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
        var deniedAcl = new System.Security.AccessControl.DirectorySecurity();
        deniedAcl.SetSecurityDescriptorBinaryForm(originalAcl.GetSecurityDescriptorBinaryForm(), System.Security.AccessControl.AccessControlSections.Access);
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        deniedAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny));
        var manifestPath = Path.Combine(handle.SnapshotDir, "manifest.json");
        var manifest = File.ReadAllBytes(manifestPath);
        File.Delete(source);
        try
        {
            var restoring = new FileRollbackEngine(root, new FakeRegistry(), null, fileCopy: new ControlledCopy((backup, staging) =>
            {
                File.Copy(backup, staging);
                // Deny file creation only inside this test-owned snapshot, after its manifest has been read.
                if (OperatingSystem.IsWindows()) FileSystemAclExtensions.SetAccessControl(snapshot, deniedAcl);
            }));
            var result = await restoring.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.False(result.Success);
            Assert.True(result.FailureReportPath is null, string.Join("; ", result.Conflicts));
            Assert.Contains(result.Conflicts, conflict => conflict.Contains("历史状态写入失败"));
            Assert.Contains(result.Conflicts, conflict => conflict.Contains("恢复报告未能完整保存"));
            Assert.Equal("original content", File.ReadAllText(source));
        }
        finally
        {
            originalAcl.SetSecurityDescriptorSddlForm(originalSddl, System.Security.AccessControl.AccessControlSections.Access);
            FileSystemAclExtensions.SetAccessControl(snapshot, originalAcl);
        }
        Assert.Equal(manifest, File.ReadAllBytes(manifestPath));
        Assert.Empty(Directory.GetFiles(handle.SnapshotDir, "rollback_failed_*.txt"));
        Assert.Equal(originalSddl, FileSystemAclExtensions.GetAccessControl(snapshot)
            .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
        File.WriteAllText(Path.Combine(handle.SnapshotDir, "write-access-restored"), "ok");
    }

    [Fact]
    public async Task RestoredContentAndDiagnosticsSurviveManifestReplacementFailure()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("original", "original content");
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null,
            16, null, null, null, null, null, null, null)), CancellationToken.None);
        var manifest = Path.Combine(handle.SnapshotDir, "manifest.json");
        var before = File.ReadAllBytes(manifest);
        File.Delete(source);
        FileStream? held = null;
        try
        {
            var restoring = new FileRollbackEngine(root, new FakeRegistry(), null, fileCopy: new ControlledCopy((backup, staging) =>
            {
                File.Copy(backup, staging);
                held = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None);
            }));
            var result = await restoring.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.False(result.Success);
            Assert.Contains(result.Conflicts, conflict => conflict.Contains("历史状态写入失败"));
            Assert.NotNull(result.FailureReportPath);
            Assert.Contains("历史状态写入失败", File.ReadAllText(result.FailureReportPath));
            Assert.Equal("original content", File.ReadAllText(source));
            Assert.Empty(Directory.GetFiles(handle.SnapshotDir, "*.tmp"));
        }
        finally { held?.Dispose(); }
        Assert.Equal(before, File.ReadAllBytes(manifest));
    }

    [Fact]
    public async Task InvalidDirectoryMetadataDoesNotPublishContentAndCorrectedSnapshotCanRetry()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("original");
        ws.CreateFile("original/data", "original content");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null,
            0, null, null, null, null, null, null, null)), CancellationToken.None);
        var manifestPath = Path.Combine(handle.SnapshotDir, "manifest.json");
        var originalManifest = File.ReadAllText(manifestPath);
        var document = System.Text.Json.Nodes.JsonNode.Parse(originalManifest)!;
        document["Actions"]![0]!["DirectoryMetadata"]!["."]!["AccessSddl"] = "invalid security descriptor";
        File.WriteAllText(manifestPath, document.ToJsonString());
        Directory.Delete(source, recursive: true); // Fixed test workspace child.
        var failed = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.False(failed.Success);
        Assert.False(Directory.Exists(source));
        Assert.Contains(failed.Conflicts, conflict => conflict.Contains("目录元数据无效"));
        Assert.NotNull(failed.FailureReportPath);
        var staged = Assert.Single(Directory.GetDirectories(ws.Root, ".sysmgr-restore-*"));
        Assert.Equal("original content", File.ReadAllText(Path.Combine(staged, "data")));
        File.WriteAllText(manifestPath, originalManifest); // Restore only this test's deliberate metadata corruption.
        Assert.True((await engine.RollbackAsync(handle.OpId, CancellationToken.None)).Success);
        Assert.Equal("original content", File.ReadAllText(Path.Combine(source, "data")));
    }

    [Fact]
    public async Task DirectoryBackupRestoresRootAndNestedTimesAndAccessProtection()
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("original");
        var child = ws.CreateDirectory("original/a");
        ws.CreateFile("original/a/data", "original content");
        var directories = new[] { root, child };
        var expected = new List<(DateTime Created, DateTime Written)>();
        for (var index = 0; index < directories.Length; index++)
        {
            var directory = directories[index];
            Directory.SetCreationTimeUtc(directory, new DateTime(2020 + index, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            Directory.SetLastWriteTimeUtc(directory, new DateTime(2022 + index, 2, 3, 4, 5, 6, DateTimeKind.Utc));
            if (OperatingSystem.IsWindows())
            {
                var info = new DirectoryInfo(directory);
                var access = FileSystemAclExtensions.GetAccessControl(info);
                access.SetAccessRuleProtection(true, true);
                FileSystemAclExtensions.SetAccessControl(info, access);
            }
            expected.Add((Directory.GetCreationTimeUtc(directory), Directory.GetLastWriteTimeUtc(directory)));
        }
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, root, null,
            0, null, null, null, null, null, null, null)), CancellationToken.None);
        Directory.Delete(root, recursive: true); // Fixed test workspace child.
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(result.Success, string.Join("; ", result.Conflicts));
        for (var index = 0; index < directories.Length; index++)
        {
            Assert.Equal(expected[index].Created, Directory.GetCreationTimeUtc(directories[index]));
            Assert.Equal(expected[index].Written, Directory.GetLastWriteTimeUtc(directories[index]));
            if (OperatingSystem.IsWindows())
                Assert.True(FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(directories[index])).AreAccessRulesProtected);
        }
        Assert.Equal("original content", File.ReadAllText(Path.Combine(child, "data")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileRestoreDoesNotPublishPartialCopyOrOverwriteLateArrival(bool lateArrival)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("original", "original content");
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null,
            16, null, null, null, null, null, null, null)), CancellationToken.None);
        File.Delete(source);
        var copying = new FileRollbackEngine(root, new FakeRegistry(), null, fileCopy: new ControlledCopy((backup, staging) =>
        {
            if (lateArrival)
            {
                File.Copy(backup, staging);
                File.WriteAllText(source, "new user content");
            }
            else
            {
                File.WriteAllText(staging, "partial");
                throw new IOException("simulated copy interruption");
            }
        }));
        var failed = await copying.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.False(failed.Success);
        Assert.Contains(failed.Conflicts, conflict => conflict.Contains("文件恢复未发布"));
        Assert.NotNull(failed.FailureReportPath);
        var staged = Assert.Single(Directory.GetFiles(ws.Root, ".sysmgr-restore-*.partial"));
        Assert.Equal(lateArrival ? "original content" : "partial", File.ReadAllText(staged));
        if (lateArrival)
        {
            Assert.Equal("new user content", File.ReadAllText(source));
            File.Delete(source); // Only this test's replacement is removed to exercise retry.
        }
        else Assert.False(File.Exists(source));
        Assert.True((await engine.RollbackAsync(handle.OpId, CancellationToken.None)).Success);
        Assert.Equal("original content", File.ReadAllText(source));
        Assert.True(File.Exists(staged));
        Assert.Single(Directory.GetFiles(ws.Root, ".sysmgr-restore-*.partial"));
    }

    private sealed class ControlledCopy(Action<string, string> copy) : SysMgr.Core.SystemAccess.IFileCopy
    {
        public void Copy(string source, string destination, CancellationToken ct) => copy(source, destination);
    }

    [Fact]
    public async Task DirectoryRestoreFailureDoesNotPublishPartialOriginalAndCanRetry()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("original");
        ws.CreateFile("original/first", "first content");
        ws.CreateFile("original/nested/locked", "second content");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null,
            0, null, null, null, null, null, null, null)), CancellationToken.None);
        var lockedBackup = Assert.Single(Directory.GetFiles(handle.SnapshotDir, "locked", SearchOption.AllDirectories));
        Directory.Delete(source, recursive: true); // Fixed child of this test workspace.
        using (var held = new FileStream(lockedBackup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failed = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
            Assert.False(failed.Success);
            Assert.False(Directory.Exists(source));
            Assert.Contains(failed.Conflicts, conflict => conflict.Contains("暂存内容保留供检查"));
            Assert.NotNull(failed.FailureReportPath);
        }
        var staging = Assert.Single(Directory.GetDirectories(ws.Root, ".sysmgr-restore-*"));
        Assert.Equal("first content", File.ReadAllText(Path.Combine(staging, "first")));
        var retry = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(retry.Success);
        Assert.Equal("first content", File.ReadAllText(Path.Combine(source, "first")));
        Assert.Equal("second content", File.ReadAllText(Path.Combine(source, "nested", "locked")));
        Assert.True(Directory.Exists(staging));
        Assert.Single(Directory.GetDirectories(ws.Root, ".sysmgr-restore-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredBackupRestorePreservesOppositeTypeAtOriginalPath(bool originalDirectory)
    {
        using var ws = new TempWorkspace();
        var source = originalDirectory ? ws.CreateDirectory("original") : ws.CreateFile("original", "original content");
        if (originalDirectory) ws.CreateFile("original/data", "original content");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null,
            16, null, null, null, null, null, null, null)), CancellationToken.None);
        if (originalDirectory) Directory.Delete(source, recursive: true);
        else File.Delete(source);
        var replacement = originalDirectory ? ws.CreateFile("original", "new user content") : ws.CreateFile("original/new", "new user content");
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains(result.Conflicts, conflict => conflict.Contains("已存在文件或目录") && conflict.Contains(source));
        Assert.Equal("new user content", File.ReadAllText(replacement));
        Assert.NotNull(result.FailureReportPath);
        // Removing only the owned test replacement permits retry from the same intact backup.
        if (originalDirectory) File.Delete(source);
        else Directory.Delete(source, recursive: true);
        var retry = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(retry.Success);
        Assert.Equal("original content", File.ReadAllText(originalDirectory ? Path.Combine(source, "data") : source));
    }

    [Fact]
    public async Task MissingManifestRemainsVisibleAndPreservesOrphanedBackup()
    {
        using var ws = new TempWorkspace();
        var id = Guid.NewGuid();
        var backup = ws.CreateFile(Path.Combine("rb", id.ToString("N"), "files", "data"), "backup content");
        var engine = new FileRollbackEngine(Path.Combine(ws.Root, "rb"), new FakeRegistry());
        var entries = new List<RollbackEntry>();
        await foreach (var entry in engine.EnumerateHistoryAsync(CancellationToken.None)) entries.Add(entry);
        var missingEntry = Assert.Single(entries);
        Assert.Equal(id, missingEntry.OpId);
        Assert.Equal(SnapshotStatus.FailedNeedsManual, missingEntry.Status);
        Assert.Equal(RollbackStrategy.PathRecordOnly, missingEntry.Strategy);
        Assert.Contains("manifest.json", missingEntry.Description);
        Assert.False((await engine.RollbackAsync(id, CancellationToken.None)).Success);
        Assert.Equal("backup content", File.ReadAllText(backup));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("changed")]
    [InlineData("missing")]
    public async Task RelocatedMoveHistoryRestoresOnlyUnchangedDestination(string state)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original content");
        var target = Path.Combine(ws.Root, "destination.txt");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var oldData = ws.CreateDirectory("old-data");
        var newData = Path.Combine(ws.Root, "new-data");
        var engine = new FileRollbackEngine(Path.Combine(oldData, "rollback"), new FakeRegistry());
        var action = new OperationAction(ActionKind.MoveFile, source, target, 16, hash, null, null, null, null, null, null);
        var handle = await engine.CreateSnapshotAsync(Plan(action) with { DestinationBackedRollback = true }, CancellationToken.None);
        File.Move(source, target);
        await engine.CommitAsync(handle, CancellationToken.None);
        if (state == "changed") File.WriteAllText(target, "new user content");
        if (state == "missing") File.Delete(target);
        Directory.Move(oldData, newData); // Fixed children of the private workspace only.
        var relocated = new FileRollbackEngine(Path.Combine(newData, "rollback"), new FakeRegistry());
        var entries = new List<RollbackEntry>();
        await foreach (var entry in relocated.EnumerateHistoryAsync(CancellationToken.None)) entries.Add(entry);
        Assert.Equal(handle.OpId, Assert.Single(entries).OpId);
        Assert.Equal(SnapshotStatus.Committed, entries[0].Status);
        var result = await relocated.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.Equal(state == "unchanged", result.Success);
        if (state == "unchanged")
        {
            Assert.Equal("original content", File.ReadAllText(source));
            Assert.False(File.Exists(target));
        }
        else
        {
            Assert.False(File.Exists(source));
            Assert.NotEmpty(result.Conflicts);
            Assert.NotNull(result.FailureReportPath);
            Assert.StartsWith(newData, result.FailureReportPath, StringComparison.OrdinalIgnoreCase);
            if (state == "changed") Assert.Equal("new user content", File.ReadAllText(target));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedBackupRestoresAfterDataDirectoryRelocation(bool directory)
    {
        using var ws = new TempWorkspace();
        var source = directory ? ws.CreateDirectory("original") : ws.CreateFile("original.txt", "original content");
        if (directory)
        {
            ws.CreateFile("original/nested/file.txt", "original content");
            ws.CreateDirectory("original/empty");
        }
        var oldData = ws.CreateDirectory("old-data");
        var newData = Path.Combine(ws.Root, "new-data");
        var engine = new FileRollbackEngine(Path.Combine(oldData, "rollback"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null,
            16, null, null, null, null, null, null, null)), CancellationToken.None);
        await engine.CommitAsync(handle, CancellationToken.None);
        if (directory) Directory.Delete(source, recursive: true);
        else File.Delete(source);
        // Both paths are fixed children of this test's private workspace; source stays in place.
        Directory.Move(oldData, newData);
        var relocated = new FileRollbackEngine(Path.Combine(newData, "rollback"), new FakeRegistry());
        var result = await relocated.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(result.Success, string.Join("; ", result.Conflicts));
        Assert.Equal("original content", File.ReadAllText(directory ? Path.Combine(source, "nested", "file.txt") : source));
        if (directory) Assert.True(Directory.Exists(Path.Combine(source, "empty")));
        Assert.False(Directory.Exists(oldData));
    }

    [Fact]
    public async Task ConcurrentEngineInstancesCannotOverwriteOrDeleteWinningSnapshot()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", new string('x', 1024 * 1024));
        var root = ws.CreateDirectory("rb");
        var plan = Plan(new OperationAction(ActionKind.DeleteFile, source, null, 1024 * 1024, null, null, null, null, null, null, null));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(async _ =>
        {
            await start.Task;
            try
            {
                return await new FileRollbackEngine(root, new FakeRegistry()).CreateSnapshotAsync(plan, CancellationToken.None);
            }
            catch (IOException) { return null; }
        }).ToArray();
        start.SetResult();
        var handles = await Task.WhenAll(attempts);
        var winner = Assert.Single(handles.Where(handle => handle is not null));
        Assert.True(File.Exists(Path.Combine(winner!.SnapshotDir, "manifest.json")));
        Assert.Empty(Directory.GetFiles(root, "*.snapshot.lock"));
        File.Delete(source);
        Assert.True((await new FileRollbackEngine(root, new FakeRegistry()).RollbackAsync(plan.PlanId, CancellationToken.None)).Success);
        Assert.Equal(1024 * 1024, new FileInfo(source).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatedDirectoryRollbackPreservesNewContentAndReportsConflict(bool replacedByFile)
    {
        using var ws = new TempWorkspace();
        var target = Path.Combine(ws.Root, "new-directory");
        var action = new OperationAction(ActionKind.CreateDirectory, target, null, 0, null, null, null, null, null, null, null);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(action), CancellationToken.None);
        string contentPath;
        if (replacedByFile) contentPath = target;
        else { Directory.CreateDirectory(target); contentPath = Path.Combine(target, "new.txt"); }
        File.WriteAllText(contentPath, "new user content");
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("new user content", File.ReadAllText(contentPath));
        Assert.Contains(result.Conflicts, conflict => conflict.Contains(target));
        Assert.NotNull(result.FailureReportPath);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("broken")]
    [InlineData("mismatch")]
    public async Task UnprovenCopyOwnershipPreservesIdenticalTarget(string receipt)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(ActionKind.CopyFile, source, target, 8, hash, null, null, null, null, null, null);
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(action), CancellationToken.None);
        File.Copy(source, target);
        if (receipt != "missing")
        {
            var folder = Path.Combine(handle.SnapshotDir, "completed");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "0.json"), receipt == "broken" ? "{broken" : "{\"ActionIndex\":99}");
        }
        var result = await new FileRollbackEngine(root, new FakeRegistry()).RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("original", File.ReadAllText(target));
    }

    [Fact]
    public async Task ExistingSnapshotCannotBeOverwrittenByRepeatedPlan()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var plan = Plan(new OperationAction(ActionKind.DeleteFile, source, null, 8, null, null, null, null, null, null, null));
        await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => engine.CreateSnapshotAsync(plan, CancellationToken.None));
        File.Delete(source);
        Assert.True((await engine.RollbackAsync(plan.PlanId, CancellationToken.None)).Success);
        Assert.Equal("original", File.ReadAllText(source));
    }

    private sealed class CancelingStreams : SysMgr.Core.SystemAccess.IFileStreams
    {
        public CancellationTokenSource? Cancellation { get; set; }
        public IReadOnlyList<string> Enumerate(string path)
        {
            Cancellation?.Cancel();
            return ["::$DATA"];
        }
    }

    [Fact]
    public async Task CancelDuringStreamQueryPreservesCopyAndAllowsRetry()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(ActionKind.CopyFile, source, target, 8, hash, null, null, null, null, null, null);
        var streams = new CancelingStreams();
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry(), null, fileStreams: streams);
        var handle = await engine.CreateSnapshotAsync(Plan(action), CancellationToken.None);
        File.Copy(source, target);
        await engine.RecordActionCompletedAsync(handle, 0, action, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        streams.Cancellation = cancellation;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RollbackAsync(handle.OpId, cancellation.Token));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("original", File.ReadAllText(target));
        streams.Cancellation = null;
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(File.Exists(target));
        Assert.Equal("original", File.ReadAllText(source));
    }

    private static OperationPlan Plan(params OperationAction[] actions) => new(
        Guid.NewGuid(), "uninstall", "FR-UNINSTALL-04", "测试计划",
        SafetyLevel.Medium, actions, PreviewRequired: true, UserConfirmed: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyRollbackRemovesOnlyUnchangedVerifiedCopy(bool changed)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(ActionKind.CopyFile, source, target, 8, hash, null, null, null, null, null, null);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(action), CancellationToken.None);
        File.Copy(source, target);
        await engine.RecordActionCompletedAsync(handle, 0, action, CancellationToken.None);
        if (changed) File.WriteAllText(target, "modified");
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.Equal(!changed, result.Success);
        Assert.Equal(changed, File.Exists(target));
        Assert.Equal("original", File.ReadAllText(source));
        if (changed) Assert.Equal("modified", File.ReadAllText(target));
    }
    [Fact]
    public async Task InterruptedMoveCleansOnlyRecordedPartialFile()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var target = Path.Combine(ws.Root, "target.txt");
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        var unrelated = ws.CreateFile("target.txt.partial", "keep unrelated");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(ActionKind.MoveFile, source, target, 8, hash, null, null, null, null, null, null, StagingPath: staging);
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(action) with { DestinationBackedRollback = true }, CancellationToken.None);
        await File.WriteAllTextAsync(staging, "partial");
        var result = await new FileRollbackEngine(root, new FakeRegistry()).RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(File.Exists(staging));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("keep unrelated", File.ReadAllText(unrelated));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpublishedMoveOnlySkipsRestoreWhenOriginalContentStillMatches(bool changed)
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("source.txt", "original");
        var target = Path.Combine(ws.Root, "target.txt");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        var action = new OperationAction(ActionKind.MoveFile, source, target, 8, hash, null, null, null, null, null, null);
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(action) with { DestinationBackedRollback = true }, CancellationToken.None);
        if (changed) File.WriteAllText(source, "modified");
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.Equal(!changed, result.Success);
        Assert.Equal(changed ? "modified" : "original", File.ReadAllText(source));
        Assert.False(File.Exists(target));
    }
    [Theory]
    [InlineData("{broken")]
    [InlineData("null")]
    [InlineData("{\"Actions\":null}")]
    [InlineData("{\"Actions\":[null]}")]
    [InlineData("{\"Actions\":[{\"Kind\":\"DeleteFile\",\"StoredPath\":\"../outside\"}]}")]
    [InlineData("{\"Actions\":[{\"Kind\":\"UnknownOperation\"}]}")]
    [InlineData("{\"ModuleId\":null,\"Description\":\"sample\",\"Actions\":[]}")]
    [InlineData("{\"ModuleId\":\"   \",\"Description\":\"sample\",\"Actions\":[]}")]
    [InlineData("{\"ModuleId\":\"test\",\"Description\":null,\"Actions\":[]}")]
    [InlineData("{\"ModuleId\":\"test\",\"Description\":\"sample\",\"TotalSizeBytes\":-1,\"Actions\":[]}")]
    [InlineData("{\"ModuleId\":\"test\",\"Description\":\"sample\",\"Actions\":[{\"Kind\":\"DeleteFile\",\"SizeBytes\":-1}]}")]
    [InlineData("{\"ModuleId\":\"test\",\"Description\":\"sample\",\"Actions\":[{\"Kind\":\"DeleteFile\",\"Restorable\":true}]}")]
    public async Task CorruptManifestIsVisibleWithoutHidingHealthySnapshots(string json)
    {
        using var ws = new TempWorkspace();
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var source = ws.CreateFile("data.txt", "data");
        await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null, 0, null, null, null, null, null, null, null)), CancellationToken.None);
        var id = Guid.NewGuid();
        var corrupt = Directory.CreateDirectory(Path.Combine(root, id.ToString("N"))).FullName;
        var path = Path.Combine(corrupt, "manifest.json");
        await File.WriteAllTextAsync(path, json);
        var entries = new List<RollbackEntry>();
        await foreach (var entry in engine.EnumerateHistoryAsync(CancellationToken.None)) entries.Add(entry);
        Assert.Equal(2, entries.Count);
        Assert.Equal(SnapshotStatus.FailedNeedsManual, entries.Single(e => e.OpId == id).Status);
        Assert.Contains(entries, e => e.Status == SnapshotStatus.Active);
        var result = await engine.RollbackAsync(id, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(json, await File.ReadAllTextAsync(path));
        Assert.Equal("data", File.ReadAllText(source));
    }
    [Fact]
    public async Task CanceledCommitKeepsPreviousManifestReadable()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateFile("data.txt", "data");
        var root = ws.CreateDirectory("rb");
        var engine = new FileRollbackEngine(root, new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(Plan(new OperationAction(ActionKind.DeleteFile, source, null, 0, null, null, null, null, null, null, null)), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.CommitAsync(handle, cts.Token));
        var reopened = new FileRollbackEngine(root, new FakeRegistry());
        var history = new List<RollbackEntry>();
        await foreach (var entry in reopened.EnumerateHistoryAsync(CancellationToken.None)) history.Add(entry);
        Assert.Equal(SnapshotStatus.Active, Assert.Single(history).Status);
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    }
    [Fact]
    public async Task PartialRollbackReportsFailureAndRestoresUnaffectedFiles()
    {
        using var ws = new TempWorkspace();
        var first = ws.CreateFile("first.txt", "original first");
        var second = ws.CreateFile("second.txt", "original second");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        OperationAction Delete(string path) => new(ActionKind.DeleteFile, path, null, 0, null, null, null, null, null, null, null);
        var handle = await engine.CreateSnapshotAsync(Plan(Delete(first), Delete(second)), CancellationToken.None);
        File.Delete(first);
        File.WriteAllText(second, "new data");
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("original first", File.ReadAllText(first));
        Assert.Equal("new data", File.ReadAllText(second));
        Assert.NotNull(result.FailureReportPath);
        Assert.True(File.Exists(result.FailureReportPath));
    }
    [Fact]
    public async Task CreatedDirectoriesAreRemovedInReverseOrderOnRollback()
    {
        using var ws = new TempWorkspace();
        var root = Path.Combine(ws.Root, "new");
        var child = Path.Combine(root, "empty");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        OperationAction Create(string path) => new(ActionKind.CreateDirectory, path, null, 0, null, null, null, null, null, null, null);
        var handle = await engine.CreateSnapshotAsync(Plan(Create(root), Create(child)), CancellationToken.None);
        Directory.CreateDirectory(child);
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(Directory.Exists(root));
    }
    [Fact]
    public async Task DestinationBackedRollbackRestoresEmptyDirectoryTree()
    {
        using var ws = new TempWorkspace();
        var source = ws.CreateDirectory("source");
        ws.CreateDirectory("source/empty/deep");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var plan = Plan(new OperationAction(ActionKind.DeleteFile, source, null, 0, null, null, null, null, null, null, null)) with { DestinationBackedRollback = true };
        var handle = await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        Directory.Delete(source, true);
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(result.Success);
        Assert.True(Directory.Exists(Path.Combine(source, "empty", "deep")));
    }
    [Fact]
    public async Task 单文件快照后可恢复()
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("Foo/app.ini", "data");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());

        var handle = await engine.CreateSnapshotAsync(
            Plan(new OperationAction(ActionKind.DeleteFile, file, null, 4, null,
                                    null, null, null, null, null, null)),
            CancellationToken.None);
        Assert.Equal(RollbackStrategy.Copy, handle.Strategy);

        File.Delete(file);
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(file));
        Assert.Equal("data", File.ReadAllText(file));
    }

    [Fact]
    public async Task 目录树快照后可完整恢复()
    {
        using var ws = new TempWorkspace();
        var dir = ws.CreateDirectory("Foo");
        ws.CreateFile("Foo/sub/a.txt", "a");
        ws.CreateFile("Foo/sub/deep/b.txt", "b");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());

        var handle = await engine.CreateSnapshotAsync(
            Plan(new OperationAction(ActionKind.DeleteFile, dir, null, 0, null,
                                    null, null, null, null, null, null)),
            CancellationToken.None);

        Directory.Delete(dir, recursive: true);
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Combine(dir, "sub", "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(dir, "sub", "deep", "b.txt")));
    }

    [Fact]
    public async Task 注册表树删除后可重建()
    {
        using var ws = new TempWorkspace();
        var registry = new FakeRegistry();
        const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Foo";
        registry.SetValue(key, "Setting", "V1");
        registry.SetValue(key + @"\Sub", "Other", "V2");

        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), registry);
        var handle = await engine.CreateSnapshotAsync(
            Plan(new OperationAction(ActionKind.DeleteRegistry, null, null, null, null,
                                    key, null, null, null, null, null)),
            CancellationToken.None);

        registry.DeleteKeyTree(key);
        Assert.False(registry.KeyExists(key));

        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("V1", registry.GetValue(key, "Setting"));
        Assert.Equal("V2", registry.GetValue(key + @"\Sub", "Other"));
    }

    [Fact]
    public async Task SetRegistry回滚恢复原值()
    {
        using var ws = new TempWorkspace();
        var registry = new FakeRegistry();
        const string key = @"HKEY_CURRENT_USER\SOFTWARE\Bar";
        registry.SetValue(key, "PagingFiles", "C:\\pagefile.sys");

        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), registry);
        var handle = await engine.CreateSnapshotAsync(
            Plan(new OperationAction(ActionKind.SetRegistry, null, null, null, null,
                                    key, "PagingFiles", "C:\\pagefile.sys", "D:\\pagefile.sys",
                                    null, null)),
            CancellationToken.None);

        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("C:\\pagefile.sys", registry.GetValue(key, "PagingFiles"));
    }

    [Fact]
    public async Task 不可恢复动作快照策略为仅记录()
    {
        using var ws = new TempWorkspace();
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());

        var handle = await engine.CreateSnapshotAsync(
            Plan(new OperationAction(ActionKind.Shred, @"C:\x", null, 1, null,
                                    null, null, null, null, null, null)),
            CancellationToken.None);

        Assert.Equal(RollbackStrategy.PathRecordOnly, handle.Strategy);
    }

    [Fact]
    public async Task EnumerateHistory返回已捕获操作()
    {
        using var ws = new TempWorkspace();
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(
            Plan(new OperationAction(ActionKind.DeleteFile,
                                    ws.CreateFile("a.txt"), null, 1, null,
                                    null, null, null, null, null, null)),
            CancellationToken.None);
        await engine.CommitAsync(handle, CancellationToken.None);

        var entries = new List<RollbackEntry>();
        await foreach (var entry in engine.EnumerateHistoryAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        Assert.Single(entries);
        Assert.Equal(SnapshotStatus.Committed, entries[0].Status);
    }

    [Fact]
    public async Task 回滚时目标已存在记录冲突且不覆盖()
    {
        using var ws = new TempWorkspace();
        var file = ws.CreateFile("a.txt", "original");
        var engine = new FileRollbackEngine(ws.CreateDirectory("rb"), new FakeRegistry());
        var handle = await engine.CreateSnapshotAsync(
            Plan(new OperationAction(ActionKind.DeleteFile, file, null, 8, null,
                                    null, null, null, null, null, null)),
            CancellationToken.None);

        // 不删文件，直接回滚：目标仍存在
        var result = await engine.RollbackAsync(handle.OpId, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains(result.Conflicts, c => c.Contains(file));
        Assert.Equal("original", File.ReadAllText(file));
    }
}
