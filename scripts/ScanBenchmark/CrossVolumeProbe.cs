using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SysMgr.Core.Logging;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Infra;

internal static class CrossVolumeProbe
{
    public static async Task RunAsync(string destinationParent, string? sourceParent = null)
    {
        var parent = Path.GetFullPath(destinationParent);
        var sourceBase = Path.GetFullPath(sourceParent ?? Path.GetTempPath());
        if (!Directory.Exists(sourceBase)) throw new DirectoryNotFoundException(sourceBase);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        if (string.Equals(Path.GetPathRoot(parent), Path.GetPathRoot(sourceBase), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Probe requires distinct source and target volumes");
        var id = Guid.NewGuid().ToString("N");
        var sourceRoot = Path.Combine(sourceBase, "WinSpaceCrossVolume-" + id);
        var targetRoot = Path.Combine(parent, "WinSpaceCrossVolume-" + id);
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(targetRoot);
        try
        {
            var source = Path.Combine(sourceRoot, "sample.bin");
            var target = Path.Combine(targetRoot, "sample.bin");
            var bytes = new byte[8 * 1024 * 1024];
            Random.Shared.NextBytes(bytes);
            await File.WriteAllBytesAsync(source, bytes);
            var streamBytes = new byte[1024];
            Random.Shared.NextBytes(streamBytes);
            await File.WriteAllBytesAsync(source + ":metadata", streamBytes);
            var expectedWriteTime = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(source, expectedWriteTime);
            var streamHash = Convert.ToHexString(SHA256.HashData(streamBytes));
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var action = new OperationAction(ActionKind.MoveFile, source, target, bytes.Length, hash, null, null, null, null, null, null);
            var plan = new OperationPlan(Guid.NewGuid(), "benchmark", "cross-volume", "Isolated cross-volume probe",
                SafetyLevel.Medium, new[] { action }, true, true, DestinationBackedRollback: true);
            var engine = OpenEngine();
            FileRollbackEngine OpenEngine() => new(Path.Combine(sourceRoot, "rollback"), new RegistryFacade(), null,
                fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy());
            var config = new SysMgr.Core.Config.JsonConfigStore(Path.Combine(sourceRoot, "config.json"));
            await config.UpdateAsync("app", new { ExcludePaths = "" }, CancellationToken.None);
            var executor = new WindowsOperationExecutor(new RegistryFacade(), null!, null!, null!, null!, null!, null!, cleanupConfig: config);
            var queue = new DestructiveOpQueue(engine, executor, new OperationLogger(Path.Combine(sourceRoot, "history.jsonl")));
            var timer = Stopwatch.StartNew();
            var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
            timer.Stop();
            if (!result.Success || File.Exists(source) || !File.Exists(target)
                || Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(target))) != hash
                || Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(target + ":metadata"))) != streamHash
                || File.GetLastWriteTimeUtc(target) != expectedWriteTime)
                throw new InvalidOperationException("Cross-volume migration failed: " + result.Error);
            var moveMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var reopenedEngine = OpenEngine();
            var rollback = await reopenedEngine.RollbackAsync(plan.PlanId, CancellationToken.None);
            timer.Stop();
            if (!rollback.Success || File.Exists(target) || !File.Exists(source)
                || Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source))) != hash
                || Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source + ":metadata"))) != streamHash
                || File.GetLastWriteTimeUtc(source) != expectedWriteTime)
                throw new InvalidOperationException("Cross-volume rollback failed");
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
                sourceVolume = Path.GetPathRoot(sourceRoot), targetVolume = Path.GetPathRoot(targetRoot),
                bytes = bytes.Length, migrationMilliseconds = moveMs, rollbackMilliseconds = timer.Elapsed.TotalMilliseconds,
                migrationVerified = true, rollbackVerified = true, reopenedSnapshotVerified = true,
                alternateStreamBytes = streamBytes.Length, alternateStreamVerified = true,
                lastWriteTimeVerified = true,
                note = "One isolated 8 MiB file; not an application migration or crash-recovery benchmark." },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            foreach (var pair in new[] { (sourceRoot, sourceBase), (targetRoot, parent) })
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(pair.Item1)), Path.TrimEndingDirectorySeparator(pair.Item2), StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(pair.Item1) != "WinSpaceCrossVolume-" + id)
                    throw new IOException("Unexpected cross-volume cleanup path");
            Directory.Delete(sourceRoot, true);
            Directory.Delete(targetRoot, true);
        }
    }
}
