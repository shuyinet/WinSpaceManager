using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SysMgr.Core.Logging;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Rollback;
using SysMgr.Infra;
using SysMgr.Modules;
using SysMgr.Modules.Migration;

internal static class CrossVolumeDirectoryProbe
{
    public static async Task RunAsync(string destinationParent, string? sourceParent)
    {
        var sourceBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceParent ?? Path.GetTempPath()));
        var targetBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationParent));
        if (!Directory.Exists(sourceBase) || !Directory.Exists(targetBase)) throw new IOException("Probe parent missing");
        if (string.Equals(Path.GetPathRoot(sourceBase), Path.GetPathRoot(targetBase), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Probe requires different volumes");
        var sourceVolume = new FileIdentityQuery().GetVolumeRoot(sourceBase);
        var targetVolume = new FileIdentityQuery().GetVolumeRoot(targetBase);
        if (sourceVolume is null || targetVolume is null || string.Equals(sourceVolume, targetVolume, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Probe requires confirmed distinct actual volumes");
        var name = "WinSpaceDirectoryVolume-" + Guid.NewGuid().ToString("N");
        var sourceRoot = Path.Combine(sourceBase, name);
        var targetRoot = Path.Combine(targetBase, name);
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(targetRoot);
        var runs = new List<object>();
        try
        {
            foreach (var mode in new[] { "success", "failure-after-tree", "cancel-after-stream", "junction-existing-target" })
            {
                using var cancellation = new CancellationTokenSource();
                var source = Directory.CreateDirectory(Path.Combine(sourceRoot, mode)).FullName;
                var child = Directory.CreateDirectory(Path.Combine(source, "empty")).FullName;
                var target = Path.Combine(targetRoot, mode);
                var junction = mode == "junction-existing-target";
                var expectedSuccess = mode == "success" || junction;
                var retainedFileCount = junction ? 5000 : 0;
                if (junction)
                {
                    Directory.CreateDirectory(target);
                    for (var i = 0; i < retainedFileCount; i++)
                        await File.WriteAllTextAsync(Path.Combine(target, "user-" + i + ".txt"), "existing user data " + i);
                }
                var payloads = new Dictionary<string, byte[]>
                {
                    ["data.bin"] = RandomBytes(1024 * 1024), ["data.bin:metadata"] = RandomBytes(1024),
                    [":root"] = RandomBytes(64 * 1024), ["empty:child"] = RandomBytes(128 * 1024)
                };
                string At(string root, string relative) => relative.StartsWith(':') ? root + relative : Path.Combine(root, relative);
                foreach (var pair in payloads) await File.WriteAllBytesAsync(At(source, pair.Key), pair.Value);
                var context = new MigrationPreparationProbe.PlanningContext(Path.Combine(sourceRoot, mode + ".config.json"));
                var service = new MigrationService();
                await service.InitializeAsync(context, CancellationToken.None);
                var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], target, junction, true);
                var preparation = await service.EnqueueMigrationAsync(request, null, CancellationToken.None);
                var plan = context.Captured ?? throw new IOException("Plan not captured");
                if (!preparation.Success || plan.Actions.Count(action => action.Kind == ActionKind.RemoveVerifiedDirectoryStreams) != 2)
                    throw new IOException("Unexpected directory stream plan");
                FileRollbackEngine OpenEngine() => new(Path.Combine(sourceRoot, mode + ".rollback"), new RegistryFacade(), null,
                    fileStreams: new FileStreamQuery(), fileIdentity: new FileIdentityQuery(), fileCopy: new WindowsFileCopy(),
                    directoryStreamCopy: new DirectoryStreamCopy());
                var native = new WindowsOperationExecutor(new RegistryFacade(), null!, null!, null!, new LinkManager(), null!, null!, cleanupConfig: context.Config);
                var executor = new InterruptExecutor(native, mode, cancellation);
                var queue = new DestructiveOpQueue(OpenEngine(), executor, new OperationLogger(Path.Combine(sourceRoot, mode + ".jsonl")));
                var timer = Stopwatch.StartNew();
                var result = await queue.EnqueueAsync(plan, null, cancellation.Token);
                timer.Stop();
                var executionMilliseconds = timer.Elapsed.TotalMilliseconds;
                if (result.Success != expectedSuccess || executor.Interrupted != !expectedSuccess)
                    throw new IOException("Unexpected execution result: " + result.Error);
                if (expectedSuccess)
                {
                    if (junction ? !File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint) : Directory.Exists(source))
                        throw new IOException("Unexpected original path after move");
                    await VerifyAsync(target);
                }
                else
                {
                    await VerifyAsync(source);
                    if (Directory.Exists(target) || result.RequiresManualRecovery)
                        throw new IOException("Automatic recovery incomplete: " + result.Error);
                }
                timer.Restart();
                var restored = await OpenEngine().RollbackAsync(plan.PlanId, CancellationToken.None);
                timer.Stop();
                if (!restored.Success || Directory.Exists(target) != junction)
                    throw new IOException("Reopened recovery failed: " + string.Join("; ", restored.Conflicts));
                await VerifyAsync(source);
                if (!Directory.Exists(child)) throw new IOException("Empty child directory not restored");
                if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Original path remained a link");
                if (junction)
                {
                    if (Directory.GetFiles(target).Length != retainedFileCount || Directory.GetDirectories(target).Length != 0)
                        throw new IOException("Unexpected retained target entries");
                    for (var i = 0; i < retainedFileCount; i++)
                        if (await File.ReadAllTextAsync(Path.Combine(target, "user-" + i + ".txt")) != "existing user data " + i)
                            throw new IOException("Preexisting user content changed");
                }
                runs.Add(new { mode, executionMilliseconds, reopenedRecoveryMilliseconds = timer.Elapsed.TotalMilliseconds,
                    contentVerified = true, targetRemoved = !junction, retainedFileCount, retainedContentVerified = junction,
                    automaticRecoveryVerified = !expectedSuccess, interrupted = executor.Interrupted,
                    requiresManualRecovery = result.RequiresManualRecovery, actionCount = plan.Actions.Count });

                async Task VerifyAsync(string root)
                {
                    foreach (var pair in payloads)
                        if (!SHA256.HashData(await File.ReadAllBytesAsync(At(root, pair.Key))).SequenceEqual(SHA256.HashData(pair.Value)))
                            throw new IOException("Content mismatch: " + pair.Key);
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
                sourceVolume = Path.GetPathRoot(sourceBase), targetVolume = Path.GetPathRoot(targetBase),
                actualVolumesDistinct = true,
                mainBytes = 1048576, fileStreamBytes = 1024, directoryStreamBytes = 196608, runs,
                note = "Owned synthetic directory; real service plan/executor/queue and reopened snapshot recovery. Injected exceptions/cancellation are not power loss, device failure, GUI or application compatibility evidence." },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            foreach (var pair in new[] { (sourceRoot, sourceBase), (targetRoot, targetBase) })
            {
                var resolved = Path.GetFullPath(pair.Item1);
                if (Path.GetFileName(resolved) != name || !string.Equals(Path.GetDirectoryName(resolved), pair.Item2, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Unexpected probe cleanup path");
                if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
            }
        }
    }

    private static byte[] RandomBytes(int count) { var bytes = new byte[count]; Random.Shared.NextBytes(bytes); return bytes; }

    private sealed class InterruptExecutor(IOperationExecutor inner, string mode, CancellationTokenSource cancellation) : IOperationExecutor
    {
        public bool Interrupted { get; private set; }
        public async Task ExecuteAsync(OperationAction action, IProgress<OperationProgress>? progress, CancellationToken ct)
        {
            await inner.ExecuteAsync(action, progress, ct);
            if (Interrupted) return;
            if (mode == "failure-after-tree" && action.Kind == ActionKind.RemoveEmptyDirectoryTree)
            { Interrupted = true; throw new IOException("Injected failure after removing source tree"); }
            if (mode == "cancel-after-stream" && action.Kind == ActionKind.RemoveVerifiedDirectoryStreams)
            { Interrupted = true; cancellation.Cancel(); ct.ThrowIfCancellationRequested(); }
        }
    }
}
