using System.Diagnostics;
using System.Text.Json;
using SysMgr.Modules.Migration;

if (args.Length == 1 && args[0] == "--cleanup-summary") { CleanupSummaryProbe.Run(); return; }
if (args.Length == 1 && args[0] == "--cleanup-overlap") { CleanupOverlapProbe.Run(); return; }
if (args.Length == 1 && args[0] == "--cleanup-verification") { CleanupVerificationProbe.Run(); return; }

if (args.Length == 1 && args[0] == "--stream-size") { StreamSizeProbe.Run(); return; }

if (args.Length is 1 or 2 && args[0] == "--migration-prepare") { await MigrationPreparationProbe.RunAsync(args.Length == 2 ? int.Parse(args[1]) : 5000); return; }

if (args.Length is 1 or 2 && args[0] == "--migration-io") { await MigrationIoProbe.RunAsync(args.Length == 2 ? int.Parse(args[1]) : 64); return; }

if (args.Length == 1 && args[0] == "--instance-lease") { await InstanceLeaseProbe.RunAsync(); return; }
if (args.Length == 2 && args[0] == "--instance-owner") { await InstanceLeaseProbe.HoldAsync(args[1]); return; }

if (args.Length == 1 && args[0] == "--session-lease") { await SessionLeaseProbe.RunAsync(); return; }
if (args.Length == 3 && args[0] == "--session-owner") { SessionLeaseProbe.Hold(args[1], args[2]); return; }
if (args.Length == 3 && args[0] == "--session-attempt") { SessionLeaseProbe.Attempt(args[1], args[2]); return; }

if (args.Length == 1 && args[0] == "--snapshot-contention") { await SnapshotContentionProbe.RunAsync(); return; }
if (args.Length == 4 && args[0] == "--snapshot-worker") { await SnapshotContentionProbe.WorkerAsync(args[1], Guid.Parse(args[2]), args[3] == "hold"); return; }

if (args.Length == 1 && args[0] == "--task-query")
{
    var timer = Stopwatch.StartNew();
    var tasks = await new SysMgr.Infra.TaskQueryFacade().EnumerateAsync(CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(new {
        measuredAt = DateTimeOffset.Now, elapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
        taskCount = tasks.Count, enabledTasks = tasks.Count(task => task.Enabled),
        execActions = tasks.Sum(task => task.ExecutablePaths?.Count ?? 0),
        tasksWithMultipleExecActions = tasks.Count(task => task.ExecutablePaths?.Count > 1),
        note = "Read-only task enumeration on this machine; no tasks are changed. Counts do not prove complete permissions or coverage of script/COM references."
    }, new JsonSerializerOptions { WriteIndented = true }));
    return;
}

if (args.Length == 4 && args[0] == "--portable-app") { await PortableAppProbe.RunAsync(args[1], args[2], args[3]); return; }
if (args.Length == 1 && args[0] == "--component-analysis") { Console.WriteLine(await SysMgr.Infra.ComponentStoreAnalyzer.AnalyzeAsync(CancellationToken.None)); return; }
if (args.Length == 2 && args[0] == "--recovery-prepare-midcopy") { await RecoveryProbe.PrepareAsync(args[1], true); return; }
if (args.Length == 2 && args[0] == "--recovery-prepare") { await RecoveryProbe.PrepareAsync(args[1]); return; }
if (args.Length == 2 && args[0] == "--recovery-resume") { await RecoveryProbe.ResumeAsync(args[1]); return; }
if (args.Length is 2 or 3 && args[0] == "--cross-volume") { await CrossVolumeProbe.RunAsync(args[1], args.Length == 3 ? args[2] : null); return; }
if (args.Length is 2 or 3 && args[0] == "--cross-volume-directory") { await CrossVolumeDirectoryProbe.RunAsync(args[1], args.Length == 3 ? args[2] : null); return; }

var count = args.Length > 0 ? int.Parse(args[0]) : 5000;
var flat = args.Skip(1).Contains("--flat");
var cslim = args.Skip(1).Contains("--cslim");
var folderSize = args.Skip(1).Contains("--folder-size");
if (cslim && folderSize) throw new ArgumentException("Choose one scanner");
if (count < 100 || count > 100000) throw new ArgumentOutOfRangeException(nameof(count));
var root = Path.Combine(Path.GetTempPath(), "WinSpaceBenchmark-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var setup = Stopwatch.StartNew();
    for (var i = 0; i < count; i++)
    {
        var directory = flat ? root : Path.Combine(root, (i % 100).ToString(), (i % 7).ToString());
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, $"sample-{i}.zip"), new byte[128]);
    }
    if (!cslim && !folderSize)
    {
        var protectedRoot = Path.Combine(root, "Windows");
        Directory.CreateDirectory(protectedRoot);
        File.WriteAllBytes(Path.Combine(protectedRoot, "excluded.zip"), new byte[256]);
    }
    setup.Stop();
    var runs = new List<object>();
    for (var iteration = 0; iteration < 3; iteration++)
    {
        var allocatedBefore = GC.GetTotalAllocatedBytes(true);
        var timer = Stopwatch.StartNew();
        int matchedFiles = 0;
        long matchedBytes = 0;
        double? firstResultMilliseconds = null;
        double? cancelAfterFirstResultMilliseconds = null;
        var yieldedAfterCancel = 0;
        var feedback = new CountProgress();
        var service = cslim ? new SysMgr.Modules.CSlim.CSlimService(new SysMgr.Infra.RegistryFacade(), null!) : null;
        if (service is not null)
        {
            await foreach (var item in service.FindLargeFilesAsync(root, 64, null, CancellationToken.None))
            {
                firstResultMilliseconds ??= timer.Elapsed.TotalMilliseconds;
                matchedFiles++;
                matchedBytes += item.SizeBytes;
            }
        }
        else if (folderSize)
        {
            var result = FolderSizeEstimate.Measure(root, CancellationToken.None);
            if (!result.Complete) throw new IOException("Folder measurement incomplete");
            matchedBytes = result.Bytes;
        }
        else
        {
            var results = await new LargeFileScanner().ScanAsync(root, 64, feedback, CancellationToken.None);
            matchedFiles = results.Count;
            matchedBytes = results.Sum(item => item.SizeBytes);
        }
        timer.Stop();
        var allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
        if ((!folderSize && matchedFiles != count) || matchedBytes != count * 128L)
            throw new InvalidOperationException("扫描结果与固定样本不一致");
        if (service is not null)
        {
            using var cancellation = new CancellationTokenSource();
            var cancelTimer = new Stopwatch();
            var observed = false;
            try
            {
                await foreach (var item in service.FindLargeFilesAsync(root, 64, null, cancellation.Token))
                {
                    if (cancellation.IsCancellationRequested) yieldedAfterCancel++;
                    else { cancelTimer.Start(); cancellation.Cancel(); }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { observed = true; }
            cancelTimer.Stop();
            if (!observed || yieldedAfterCancel != 0) throw new InvalidOperationException("取消后仍有额外结果或未观察到取消");
            cancelAfterFirstResultMilliseconds = cancelTimer.Elapsed.TotalMilliseconds;
        }
        runs.Add(new { iteration, elapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
            allocatedBytes, matchedFiles = folderSize ? (int?)null : matchedFiles, matchedBytes, firstResultMilliseconds,
            cancelAfterFirstResultMilliseconds, yieldedAfterCancel, progressReports = feedback.Count, finalProgress = feedback.Last });
    }
    Console.WriteLine(JsonSerializer.Serialize(new {
        measuredAt = DateTimeOffset.Now, runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        processorCount = Environment.ProcessorCount, sampleFiles = count, sampleBytes = count * 128L,
        layout = flat ? "single-directory" : "nested-directories",
        scanner = cslim ? "cslim-batched-stream" : folderSize ? "folder-size-estimate" : "large-file-list",
        setupMilliseconds = setup.Elapsed.TotalMilliseconds,
        note = "Synthetic small-file traversal on the temporary volume; OS cache is not cleared. Not a full-drive or competitor benchmark.",
        runs }, new JsonSerializerOptions { WriteIndented = true }));
}
finally
{
    // Only the unique sample directory created by this process is removed.
    var resolved = Path.GetFullPath(root);
    if (!string.Equals(Path.GetDirectoryName(resolved), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase)
        || !Path.GetFileName(resolved).StartsWith("WinSpaceBenchmark-", StringComparison.Ordinal))
        throw new IOException("Unexpected benchmark cleanup path");
    Directory.Delete(root, recursive: true);
}

sealed class CountProgress : IProgress<int>
{
    public int Count { get; private set; }
    public int Last { get; private set; }
    public void Report(int value) { Count++; Last = value; }
}
