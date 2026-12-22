using System.Diagnostics;
using System.Text.Json;
using SysMgr.Core.Operations;

internal static class SessionLeaseProbe
{
    // Mutex ownership is thread-affine: do not await between acquisition and disposal.
    public static void Hold(string name, string directory)
    {
        using var session = ApplicationSessionLease.TryAcquire(name) ?? throw new IOException("Session is already held");
        using var data = ApplicationInstanceLease.TryAcquire(directory) ?? throw new IOException("Data directory is already held");
        Console.WriteLine("READY:" + Environment.ProcessId);
        Console.Out.Flush();
        if (Console.ReadLine() != "release") throw new IOException("Owner command was interrupted");
    }

    public static void Attempt(string name, string directory)
    {
        using var session = ApplicationSessionLease.TryAcquire(name);
        if (session is null) { Console.WriteLine("REJECTED"); return; }
        using var data = ApplicationInstanceLease.TryAcquire(directory) ?? throw new IOException("Data directory is already held");
        Console.WriteLine("ACQUIRED");
    }

    public static async Task RunAsync()
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var root = Path.Combine(parent, "WinSpaceSessionLease-" + Guid.NewGuid().ToString("N"));
        var normalDirectory = Path.Combine(root, "normal-data");
        var portableDirectory = Path.Combine(root, "portable-data");
        var name = @"Local\WinSpaceSessionProbe-" + Guid.NewGuid().ToString("N");
        Process? owner = null;
        Task<string>? ownerError = null;
        Directory.CreateDirectory(root);
        try
        {
            owner = Start("--session-owner", name, normalDirectory);
            ownerError = owner.StandardError.ReadToEndAsync();
            await RequireReadyAsync(owner);
            var normalOwnerId = owner.Id;
            if (await RunAttemptAsync(name, portableDirectory) != "REJECTED") throw new IOException("Second data directory bypassed the session lease");
            if (Directory.Exists(portableDirectory)) throw new IOException("Rejected contender wrote its data directory");
            await owner.StandardInput.WriteLineAsync("release");
            await owner.StandardInput.FlushAsync();
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (owner.ExitCode != 0 || !string.IsNullOrWhiteSpace(await ownerError)) throw new IOException("Graceful owner release failed");
            owner.Dispose();
            owner = null;
            if (await RunAttemptAsync(name, portableDirectory) != "ACQUIRED") throw new IOException("Cannot reacquire after graceful release");

            owner = Start("--session-owner", name, portableDirectory);
            ownerError = owner.StandardError.ReadToEndAsync();
            await RequireReadyAsync(owner);
            var terminatedOwnerId = owner.Id;
            // Keep a handle alive so forced termination leaves an abandoned mutex to recover.
            using var observer = new Mutex(false, name);
            if (await RunAttemptAsync(name, normalDirectory) != "REJECTED") throw new IOException("Existing normal directory bypassed portable owner");
            owner.Kill(entireProcessTree: true);
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await ownerError;
            using (var recovered = ApplicationSessionLease.TryAcquire(name))
                if (recovered is null) throw new IOException("Cannot recover session after forced owner termination");
            if (await RunAttemptAsync(name, normalDirectory) != "ACQUIRED") throw new IOException("Recovered lease was not released");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                measuredAt = DateTimeOffset.Now,
                normalOwnerId,
                terminatedOwnerId,
                separateDirectoryContendersRejected = true,
                rejectedContenderDidNotCreateDataDirectory = true,
                reacquiredAfterGracefulRelease = true,
                reacquiredAfterForcedExitWithObserverHandle = true,
                reacquiredAfterRecoveryLeaseDisposed = true,
                note = "Independent isolated console processes use the production session and data-directory lease types. No desktop application was launched. Does not prove actual startup integration, window activation, different users/sessions, device removal or power-loss behavior."
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            if (owner is not null)
            {
                if (!owner.HasExited) { owner.Kill(entireProcessTree: true); await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                if (ownerError is not null) await ownerError;
                owner.Dispose();
            }
            var resolved = Path.GetFullPath(root);
            if (!string.Equals(Path.GetDirectoryName(resolved), parent, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(resolved).StartsWith("WinSpaceSessionLease-", StringComparison.Ordinal)) throw new IOException("Unexpected probe cleanup path");
            Directory.Delete(resolved, recursive: true);
        }
    }

    private static Process Start(string mode, string name, string directory)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(SessionLeaseProbe).Assembly.Location, mode, name, directory }) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("Unable to start session probe");
    }

    private static async Task RequireReadyAsync(Process owner)
    {
        var line = await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (line != "READY:" + owner.Id) throw new IOException("Owner did not confirm session ownership");
    }

    private static async Task<string> RunAttemptAsync(string name, string directory)
    {
        using var contender = Start("--session-attempt", name, directory);
        var output = contender.StandardOutput.ReadToEndAsync();
        var error = contender.StandardError.ReadToEndAsync();
        try
        {
            await contender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (contender.ExitCode != 0) throw new IOException(await error);
            if (!string.IsNullOrWhiteSpace(await error)) throw new IOException("Unexpected contender error");
            return (await output).Trim();
        }
        finally
        {
            if (!contender.HasExited) { contender.Kill(entireProcessTree: true); await contender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            await Task.WhenAll(output, error);
        }
    }
}
