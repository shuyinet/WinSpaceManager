using System.Diagnostics;
using System.Text.Json;
using SysMgr.Core.Operations;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Core.SystemAccess;
using SysMgr.Infra;

internal static class SnapshotContentionProbe
{
    private sealed class GateStreams(string root) : IFileStreams
    {
        public IReadOnlyList<string> Enumerate(string path)
        {
            File.WriteAllText(Path.Combine(root, "entered"), "ready");
            var timer = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(root, "release")))
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(20)) throw new IOException("Probe gate timed out");
                Thread.Sleep(20);
            }
            return ["::$DATA"];
        }
    }

    public static async Task WorkerAsync(string root, Guid id, bool hold)
    {
        var source = Path.Combine(root, "source.bin");
        var action = new OperationAction(ActionKind.MoveFile, source, Path.Combine(root, "target.bin"),
            1024 * 1024, null, null, null, null, null, null, null);
        var plan = new OperationPlan(id, "probe", "snapshot-contention", "Isolated snapshot contention",
            SafetyLevel.Medium, [action], false, true);
        var engine = new FileRollbackEngine(Path.Combine(root, "rollback"), new RegistryFacade(), null,
            fileStreams: hold ? new GateStreams(root) : new FileStreamQuery());
        try
        {
            await engine.CreateSnapshotAsync(plan, CancellationToken.None);
            Console.WriteLine("created");
        }
        catch (IOException ex)
        {
            Console.WriteLine("rejected: " + ex.Message);
            Environment.ExitCode = 23;
        }
    }

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinSpaceSnapshotContention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process? owner = null;
        Process? contender = null;
        try
        {
            var source = Path.Combine(root, "source.bin");
            var bytes = new byte[1024 * 1024];
            Random.Shared.NextBytes(bytes);
            await File.WriteAllBytesAsync(source, bytes);
            var id = Guid.NewGuid();
            Process StartWorker(bool hold)
            {
                var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { typeof(SnapshotContentionProbe).Assembly.Location, "--snapshot-worker", root, id.ToString(), hold ? "hold" : "compete" })
                    start.ArgumentList.Add(arg);
                return Process.Start(start) ?? throw new IOException("Unable to start worker");
            }
            owner = StartWorker(true);
            var ownerOutput = owner.StandardOutput.ReadToEndAsync();
            var ownerError = owner.StandardError.ReadToEndAsync();
            var timer = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(root, "entered")))
            {
                if (owner.HasExited || timer.Elapsed > TimeSpan.FromSeconds(10)) throw new IOException("Owner did not enter snapshot gate");
                await Task.Delay(20);
            }
            contender = StartWorker(false);
            var contenderOutput = contender.StandardOutput.ReadToEndAsync();
            var contenderError = contender.StandardError.ReadToEndAsync();
            await contender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var rejection = await contenderOutput;
            if (contender.ExitCode != 23 || !rejection.StartsWith("rejected:"))
                throw new IOException("Contender was not rejected: " + rejection + await contenderError);
            if (owner.HasExited) throw new IOException("Owner exited before release");
            await File.WriteAllTextAsync(Path.Combine(root, "release"), "continue");
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (owner.ExitCode != 0 || !(await ownerOutput).Contains("created")) throw new IOException("Owner failed: " + await ownerError);
            var rollbackRoot = Path.Combine(root, "rollback");
            if (Directory.GetFiles(rollbackRoot, "*.snapshot.lock").Length != 0) throw new IOException("Reservation not released");
            File.Delete(source);
            var recovered = await new FileRollbackEngine(rollbackRoot, new RegistryFacade(), null,
                fileStreams: new FileStreamQuery()).RollbackAsync(id, CancellationToken.None);
            if (!recovered.Success || !(await File.ReadAllBytesAsync(source)).SequenceEqual(bytes))
                throw new IOException("Winning snapshot failed recovery");
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
                ownerProcessId = owner.Id, contenderProcessId = contender.Id, sourceBytes = bytes.Length,
                contenderRejectedWhileOwnerHeldSnapshot = true, ownerCompleted = true, lockReleased = true,
                sourceRestoredExactly = true,
                note = "Two independent processes with controlled overlap; isolated temporary files only. Not a power-loss or hostile path-replacement test."
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            foreach (var worker in new[] { owner, contender })
            {
                if (worker is null) continue;
                if (!worker.HasExited) { worker.Kill(entireProcessTree: true); await worker.WaitForExitAsync(); }
                worker.Dispose();
            }
            var resolved = Path.GetFullPath(root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(resolved).StartsWith("WinSpaceSnapshotContention-", StringComparison.Ordinal))
                throw new IOException("Unexpected probe cleanup path");
            Directory.Delete(resolved, recursive: true);
        }
    }
}
