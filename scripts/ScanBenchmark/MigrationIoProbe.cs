using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Infra;

internal static class MigrationIoProbe
{
    public static async Task RunAsync(int mebibytes)
    {
        if (mebibytes is < 8 or > 1024) throw new ArgumentOutOfRangeException(nameof(mebibytes));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.Combine(parent, "WinSpaceMigrationIo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runs = new List<object>();
        try
        {
            var config = new CountingConfig(new SysMgr.Core.Config.JsonConfigStore(Path.Combine(root, "config.json")));
            await config.UpdateAsync("app", new { ExcludePaths = "" }, CancellationToken.None);
            var executor = new WindowsOperationExecutor(null!, null!, null!, null!, null!, null!, null!, cleanupConfig: config);
            for (var iteration = 0; iteration < 3; iteration++)
            {
                var sample = Directory.CreateDirectory(Path.Combine(root, iteration.ToString())).FullName;
                var source = Path.Combine(sample, "source.bin");
                var target = Path.Combine(sample, "target.bin");
                var random = new Random(1729 + iteration);
                var buffer = new byte[1024 * 1024];
                await using (var output = File.Create(source))
                    for (var block = 0; block < mebibytes; block++)
                    {
                        random.NextBytes(buffer);
                        await output.WriteAsync(buffer);
                    }
                random.NextBytes(buffer);
                await File.WriteAllBytesAsync(source + ":metadata", buffer);
                var planning = Stopwatch.StartNew();
                var expected = await HashAsync(source);
                var expectedStream = await HashAsync(source + ":metadata");
                planning.Stop();
                var action = new OperationAction(ActionKind.CopyFile, source, target, (long)mebibytes * 1024 * 1024,
                    expected, null, null, null, null, null, null);

                foreach (var move in new[] { false, true })
                {
                    var plan = new OperationPlan(Guid.NewGuid(), "benchmark", "migration-io", "Isolated migration I/O sample",
                        SafetyLevel.Medium, [action with { Kind = ActionKind.MoveFile }], false, true, DestinationBackedRollback: true);
                    var engine = new FileRollbackEngine(Path.Combine(sample, "rollback"), new RegistryFacade(), null,
                        fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy());
                    var snapshot = Stopwatch.StartNew();
                    if (move) await engine.CreateSnapshotAsync(plan, CancellationToken.None);
                    snapshot.Stop();
                    var phases = new PhaseProgress();
                    var allocatedBefore = GC.GetTotalAllocatedBytes(true);
                    var readsBefore = config.Reads;
                    var timer = Stopwatch.StartNew();
                    await executor.ExecuteAsync(action with { Kind = move ? ActionKind.MoveFile : ActionKind.CopyFile }, phases, CancellationToken.None);
                    timer.Stop();
                    phases.Complete();
                    var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
                    var configurationReads = config.Reads - readsBefore;
                    if (configurationReads != (move ? 2 : 1)) throw new IOException("Expected exclusion checks were not executed");
                    if (await HashAsync(target) != expected || await HashAsync(target + ":metadata") != expectedStream
                        || File.Exists(source) == move) throw new IOException("Move/copy content or source state mismatch");
                    double? restoreMilliseconds = null;
                    if (move)
                    {
                        var restoring = Stopwatch.StartNew();
                        var restored = await engine.RollbackAsync(plan.PlanId, CancellationToken.None);
                        restoring.Stop();
                        if (!restored.Success || await HashAsync(source) != expected || await HashAsync(source + ":metadata") != expectedStream
                            || File.Exists(target)) throw new IOException("Restored content mismatch");
                        restoreMilliseconds = restoring.Elapsed.TotalMilliseconds;
                    }
                    else File.Delete(target);
                    var emptyRoot = Path.Combine(sample, "empty-" + (move ? "move" : "copy"));
                    Directory.CreateDirectory(Path.Combine(emptyRoot, "nested"));
                    await executor.ExecuteAsync(new OperationAction(ActionKind.RemoveEmptyDirectoryTree, emptyRoot,
                        null, 0, null, null, null, null, null, null, null), null, CancellationToken.None);
                    if (Directory.Exists(emptyRoot)) throw new IOException("Ordinary empty source tree was not removed");
                    runs.Add(new { iteration, mode = move ? "move-with-final-rechecks" : "verified-copy-only",
                        planningHashMilliseconds = planning.Elapsed.TotalMilliseconds,
                        snapshotMilliseconds = move ? snapshot.Elapsed.TotalMilliseconds : (double?)null,
                        executionMilliseconds = timer.Elapsed.TotalMilliseconds, phasesMilliseconds = phases.Times,
                        managedAllocatedBytes = allocated, restoreMilliseconds, configurationReads,
                        ordinaryEmptyTreeRemovalVerified = true, contentAndStreamsVerified = true });
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now, sampleMiB = mebibytes,
                alternateStreamBytes = 1024 * 1024, volume = Path.GetPathRoot(root),
                note = "Same-volume isolated NTFS files. OS cache is not cleared; copy precedes move. Stage intervals come from progress boundaries. Copy vs move compares complete modes, not a before/after version benchmark. No GUI, physical I/O counters, peak memory or competitor measurement.",
                runs }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            var resolved = Path.GetFullPath(root);
            if (!string.Equals(Path.GetDirectoryName(resolved), parent, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(resolved).StartsWith("WinSpaceMigrationIo-", StringComparison.Ordinal))
                throw new IOException("Unexpected probe cleanup path");
            Directory.Delete(resolved, recursive: true);
        }
    }

    private static async Task<string> HashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private sealed class CountingConfig(SysMgr.Core.Config.IConfigStore inner) : SysMgr.Core.Config.IConfigStore
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public Task<T?> GetAsync<T>(string sectionKey, CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            return inner.GetAsync<T>(sectionKey, ct);
        }
        public Task UpdateAsync<T>(string sectionKey, T value, CancellationToken ct) => inner.UpdateAsync(sectionKey, value, ct);
        public Task ResetAsync(string sectionKey, CancellationToken ct) => inner.ResetAsync(sectionKey, ct);
    }

    private sealed class PhaseProgress : IProgress<OperationProgress>
    {
        private string _phase = "copy";
        private long _started = Stopwatch.GetTimestamp();
        public Dictionary<string, double> Times { get; } = new();
        public void Report(OperationProgress value)
        {
            var text = value.CurrentActionDescription ?? "";
            var phase = text.StartsWith("复制") ? "copy"
                : text.StartsWith("正在校验目标内容") ? "target-verification"
                : text.StartsWith("正在复查源文件内容") ? "final-source-verification"
                : text.StartsWith("正在复查目标副本内容") ? "final-target-verification"
                : text.StartsWith("正在核对备用数据流") || text.StartsWith("正在校验备用数据流") ? "alternate-stream-verification"
                : text.StartsWith("正在保留文件属性") ? "metadata"
                : text.StartsWith("正在发布") ? "publication"
                : text.StartsWith("正在移除") ? "source-removal" : _phase;
            if (phase == _phase) return;
            Accumulate();
            _phase = phase;
        }
        public void Complete() => Accumulate();
        private void Accumulate()
        {
            var now = Stopwatch.GetTimestamp();
            Times[_phase] = Times.GetValueOrDefault(_phase) + Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds;
            _started = now;
        }
    }
}
