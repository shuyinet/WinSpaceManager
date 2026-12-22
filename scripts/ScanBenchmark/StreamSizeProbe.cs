using System.Diagnostics;
using System.Text.Json;
using SysMgr.Infra.Native;

internal static class StreamSizeProbe
{
    private delegate long MeasureDirectory(string path, TimeSpan? timeout, out bool completed,
        CancellationToken ct, IReadOnlyCollection<string>? excludedPaths, bool includeStreams,
        Action<string, int, long>? progress);

    public static void Run()
    {
        var temp = Path.GetFullPath(Path.GetTempPath());
        var root = Path.Combine(temp, "sysmgr-stream-size-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = Enumerable.Range(0, 2000).Select(index => Path.Combine(root, index + ".bin")).ToArray();
            for (var index = 0; index < files.Length; index++)
            {
                File.WriteAllBytes(files[index], new byte[128]);
                if (index % 10 == 0) File.WriteAllBytes(files[index] + ":metadata", new byte[512]);
            }
            var results = new List<object>();
            var measure = typeof(SysMgr.Modules.Cleanup.CleanupService).Assembly
                .GetType("SysMgr.Modules.Internal.FileUtilities", throwOnError: true)!
                .GetMethod("Measure", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!
                .CreateDelegate<MeasureDirectory>();
            for (var round = 0; round < 3; round++)
                foreach (var streams in new[] { false, true })
                {
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    var timer = Stopwatch.StartNew();
                    long bytes = 0;
                    foreach (var file in files) bytes += streams ? FileStreamsNative.GetTotalSize(file) : new FileInfo(file).Length;
                    timer.Stop();
                    if (bytes != (streams ? 358400 : 256000)) throw new IOException("Stream measurement mismatch");
                    results.Add(new { mode = "individual-files", round, streams, bytes, milliseconds = timer.Elapsed.TotalMilliseconds,
                        allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated });
                }
            for (var round = 0; round < 4; round++)
                foreach (var streams in round % 2 == 0 ? new[] { false, true } : new[] { true, false })
                {
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    var timer = Stopwatch.StartNew();
                    var progressReports = 0;
                    var examinedFiles = 0;
                    long reportedBytes = 0;
                    var bytes = measure(root, null, out var completed, CancellationToken.None, null, streams, (_, count, total) =>
                    {
                        if (count < examinedFiles || total < reportedBytes) throw new IOException("Measurement progress moved backwards");
                        progressReports++;
                        examinedFiles = count;
                        reportedBytes = total;
                    });
                    timer.Stop();
                    if (!completed || bytes != (streams ? 358400 : 256000) || examinedFiles != files.Length || reportedBytes != bytes)
                        throw new IOException("Directory measurement mismatch");
                    results.Add(new { mode = "production-directory", round, streams, bytes, milliseconds = timer.Elapsed.TotalMilliseconds,
                        allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated, progressReports, examinedFiles,
                        progressTotalsVerified = true });
                }
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now, files = files.Length,
                filesWithNamedStream = 200, results,
                note = "Owned flat synthetic directory, sequential runs with OS cache retained; directory mode invokes current production measurement and synchronous progress capture. Logical byte counts, not physical space, GUI latency or competitor evidence." },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            var resolved = Path.GetFullPath(root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Path.TrimEndingDirectorySeparator(temp), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(resolved).StartsWith("sysmgr-stream-size-", StringComparison.Ordinal))
                throw new IOException("Refusing cleanup outside probe workspace");
            Directory.Delete(resolved, recursive: true);
        }
    }
}
