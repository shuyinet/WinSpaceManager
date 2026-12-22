using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SysMgr.Core.Config;
using SysMgr.Core.Logging;
using SysMgr.Core.Network;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Rollback;
using SysMgr.Core.Rules;
using SysMgr.Core.Safety;
using SysMgr.Core.Trust;
using SysMgr.Modules;
using SysMgr.Modules.Migration;

internal static class MigrationPreparationProbe
{
    public static async Task RunAsync(int count)
    {
        if (count is < 100 or > 50000) throw new ArgumentOutOfRangeException(nameof(count));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.Combine(parent, "WinSpaceMigrationPrepare-" + Guid.NewGuid().ToString("N"));
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var target = Path.Combine(root, "target");
        var payload = Enumerable.Range(0, 128).Select(value => (byte)value).ToArray();
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload));
        var runs = new List<object>();
        try
        {
            for (var index = 0; index < count; index++)
            {
                var directory = Directory.CreateDirectory(Path.Combine(source, (index % 100).ToString())).FullName;
                await File.WriteAllBytesAsync(Path.Combine(directory, index + ".bin"), payload);
            }
            var request = new MigrationRequest(Guid.NewGuid(), MigrationKind.Folder, [source], target, false, false);
            for (var iteration = 0; iteration < 3; iteration++)
            {
                var context = new PlanningContext(Path.Combine(root, "config.json"));
                var service = new MigrationService();
                await service.InitializeAsync(context, CancellationToken.None);
                var before = GC.GetTotalAllocatedBytes(true);
                context.Timer.Start();
                var stages = new PreparationProgress(context.Timer);
                var result = await service.EnqueueMigrationAsync(request, stages, CancellationToken.None);
                context.Timer.Stop();
                var allocated = GC.GetTotalAllocatedBytes(true) - before;
                var plan = context.Captured ?? throw new IOException("No plan captured");
                var copies = plan.Actions.Where(action => action.Kind == ActionKind.CopyFile).ToArray();
                if (!result.Success || copies.Length != count || copies.Any(action => action.SizeBytes != payload.Length || action.Sha256 != expectedHash)
                    || plan.Actions.Count(action => action.Kind == ActionKind.CreateDirectory) != 101
                    || plan.Actions.Count(action => action.Kind == ActionKind.SetDirectoryMetadata) != 101
                    || Directory.Exists(target)) throw new IOException("Unexpected preparation result");
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    if (!File.ReadAllBytes(file).SequenceEqual(payload)) throw new IOException("Source changed");
                runs.Add(new { iteration, totalMilliseconds = context.Timer.Elapsed.TotalMilliseconds,
                    timeToPreviewMilliseconds = context.PreviewMilliseconds,
                    hashingMilliseconds = stages.LastHashMilliseconds - stages.FirstHashMilliseconds,
                    postHashMilliseconds = context.Timer.Elapsed.TotalMilliseconds - stages.LastHashMilliseconds,
                    preparationProgressReports = stages.Reports,
                    managedAllocatedBytes = allocated, fileActions = copies.Length, planActions = plan.Actions.Count,
                    planHashesAndSourceContentVerified = true, targetNotCreated = true });
            }
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
                sampleFiles = count, sampleDirectories = 101, fileBytes = payload.Length, volume = Path.GetPathRoot(root),
                note = "Isolated plan preparation only; recording queue executes nothing and preview is auto-accepted by the probe. Three sequential runs, OS cache not cleared. No GUI, file copy/move, physical I/O, peak memory or competitor measurement. Stage boundaries use preview and hash progress callbacks.",
                runs }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            var resolved = Path.GetFullPath(root);
            if (!string.Equals(Path.GetDirectoryName(resolved), parent, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(resolved).StartsWith("WinSpaceMigrationPrepare-", StringComparison.Ordinal))
                throw new IOException("Unexpected preparation probe cleanup path");
            Directory.Delete(resolved, recursive: true);
        }
    }

    private sealed class PreparationProgress(Stopwatch timer) : IProgress<OperationProgress>
    {
        public double? FirstHashMilliseconds { get; private set; }
        public double? LastHashMilliseconds { get; private set; }
        public int Reports { get; private set; }
        public void Report(OperationProgress progress)
        {
            Reports++;
            FirstHashMilliseconds ??= timer.Elapsed.TotalMilliseconds;
            if (progress.CurrentActionDescription?.StartsWith("源文件校验完成", StringComparison.Ordinal) == true)
                LastHashMilliseconds = timer.Elapsed.TotalMilliseconds;
        }
    }

    internal sealed class PlanningContext(string configPath) : IModuleContext, ITrustBroadcaster, IDestructiveOpQueue
    {
        public Stopwatch Timer { get; } = new();
        public double PreviewMilliseconds { get; private set; }
        public OperationPlan? Captured { get; private set; }
        public IRollbackEngine Rollback => throw new NotSupportedException();
        public IDestructiveOpQueue OpQueue => this;
        public ISafetyClassifier Safety => throw new NotSupportedException();
        public INetworkWhitelist Network => throw new NotSupportedException();
        public IRuleSetManager Rules => throw new NotSupportedException();
        public IOperationLogger Logger => throw new NotSupportedException();
        public ITrustBroadcaster Trust => this;
        public IConfigStore Config { get; } = new JsonConfigStore(configPath);
        public IModuleCoordinator Coordinator => throw new NotSupportedException();
        public void Broadcast(OperationLogEntry entry) => throw new NotSupportedException();
        public Task<bool> SelfTestDisconnectAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<PreviewResult> PreviewAsync(OperationPlan plan, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            PreviewMilliseconds = Timer.Elapsed.TotalMilliseconds;
            return Task.FromResult(new PreviewResult(true, [], "Preparation probe only"));
        }
        public Task<OperationResult> EnqueueAsync(OperationPlan plan, IProgress<OperationProgress>? progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Captured = plan;
            return Task.FromResult(new OperationResult(plan.PlanId, true, TimeSpan.Zero, null, null));
        }
    }
}
