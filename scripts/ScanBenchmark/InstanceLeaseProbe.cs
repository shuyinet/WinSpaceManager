using System.Diagnostics;
using System.Text.Json;
using SysMgr.Core.Operations;

internal static class InstanceLeaseProbe
{
    public static async Task HoldAsync(string root)
    {
        using var lease = ApplicationInstanceLease.TryAcquire(root) ?? throw new IOException("Probe lease unavailable");
        await File.WriteAllTextAsync(Path.Combine(root, "ready"), Environment.ProcessId.ToString());
        await Task.Delay(TimeSpan.FromSeconds(30));
    }

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinSpaceInstanceLease-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process? owner = null;
        try
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { typeof(InstanceLeaseProbe).Assembly.Location, "--instance-owner", root }) start.ArgumentList.Add(arg);
            owner = Process.Start(start) ?? throw new IOException("Unable to start probe owner");
            var output = owner.StandardOutput.ReadToEndAsync();
            var error = owner.StandardError.ReadToEndAsync();
            var timer = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(root, "ready")))
            {
                if (owner.HasExited || timer.Elapsed > TimeSpan.FromSeconds(10)) throw new IOException("Owner did not acquire lease");
                await Task.Delay(20);
            }
            using (var unexpected = ApplicationInstanceLease.TryAcquire(root))
                if (unexpected is not null) throw new IOException("Separate process acquired an already held lease");
            if (ApplicationInstanceLease.ReadOwnerProcessId(root) != owner.Id) throw new IOException("Owner process identity did not match");
            var ownerId = owner.Id;
            owner.Kill(entireProcessTree: true);
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await output;
            await error;
            var lockRemovedAfterExit = !File.Exists(Path.Combine(root, "application.instance.lock"));
            using (var recovered = ApplicationInstanceLease.TryAcquire(root))
            {
                if (recovered is null) throw new IOException("Lease was not released after process termination");
                if (ApplicationInstanceLease.ReadOwnerProcessId(root) != Environment.ProcessId) throw new IOException("New owner identity missing");
            }
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now, ownerProcessId = ownerId,
                contenderProcessId = Environment.ProcessId, duplicateOwnerRejected = true, ownerIdentityReadable = true,
                forcedOwnerTermination = true, lockRemovedAfterExit, reacquiredAfterTermination = true,
                lockRemovedAfterReacquiredLeaseDisposed = !File.Exists(Path.Combine(root, "application.instance.lock")),
                note = "Isolated console-process lease test; no desktop applications launched. Does not verify window activation or power-loss behavior."
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            if (owner is not null)
            {
                if (!owner.HasExited) { owner.Kill(entireProcessTree: true); await owner.WaitForExitAsync(); }
                owner.Dispose();
            }
            var resolved = Path.GetFullPath(root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(resolved).StartsWith("WinSpaceInstanceLease-", StringComparison.Ordinal))
                throw new IOException("Unexpected probe cleanup path");
            Directory.Delete(resolved, recursive: true);
        }
    }
}
