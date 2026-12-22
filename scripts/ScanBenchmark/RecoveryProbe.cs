using System.Security.Cryptography;
using System.Text.Json;
using SysMgr.Core.Operations;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Infra;

internal static class RecoveryProbe
{
    private sealed record State(Guid OpId, string ExpectedHash, string StagingPath, bool MidCopy);

    public static async Task PrepareAsync(string directory, bool midCopy = false)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root)) throw new IOException("Probe directory must not exist");
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "source.bin");
        var target = Path.Combine(root, "target.bin");
        var bytes = new byte[(midCopy ? 16 : 1) * 1024 * 1024];
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(source, bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        var action = new OperationAction(ActionKind.MoveFile, source, target, bytes.Length, hash, null, null, null, null, null, null, StagingPath: staging);
        var plan = new OperationPlan(Guid.NewGuid(), "probe", "process-exit", "Isolated interruption probe", SafetyLevel.Medium,
            new[] { action }, true, true, DestinationBackedRollback: true);
        var engine = new FileRollbackEngine(Path.Combine(root, "rollback"), new RegistryFacade());
        await engine.CreateSnapshotAsync(plan, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(root, "probe-state.json"), JsonSerializer.Serialize(new State(plan.PlanId, hash, staging, midCopy)));
        if (midCopy)
        {
            SysMgr.Infra.Native.Kernel32Native.CopyFilePreservingStreams(source, staging, CancellationToken.None, (done, total) =>
            {
                if (done <= 0 || done >= total) return;
                File.WriteAllText(Path.Combine(root, "interruption.json"), JsonSerializer.Serialize(new { copiedBytes = done, totalBytes = total }));
                Console.WriteLine($"Interrupted during copy: {done}/{total} bytes");
                Environment.Exit(74);
            });
            throw new IOException("Probe did not interrupt during copy");
        }        var executor = new WindowsOperationExecutor(new RegistryFacade(), null!, null!, null!, null!, null!, null!);
        await executor.ExecuteAsync(action, null, CancellationToken.None);
        if (File.Exists(source) || !File.Exists(target)) throw new IOException("Probe did not reach interruption point");
        Console.WriteLine("Interrupted after file move and before snapshot commit");
        Environment.Exit(73);
    }

    public static async Task ResumeAsync(string directory)
    {
        var root = Path.GetFullPath(directory);
        var state = JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(Path.Combine(root, "probe-state.json")))!;
        var engine = new FileRollbackEngine(Path.Combine(root, "rollback"), new RegistryFacade());
        var entries = new List<RollbackEntry>();
        await foreach (var entry in engine.EnumerateHistoryAsync(CancellationToken.None)) entries.Add(entry);
        if (entries.Count != 1 || entries[0].Status != SnapshotStatus.Active) throw new IOException("No interrupted snapshot found");
        var partialWasPresent = File.Exists(state.StagingPath);
        if (state.MidCopy && !partialWasPresent) throw new IOException("Interrupted partial was not found");
        var result = await engine.RollbackAsync(state.OpId, CancellationToken.None);
        if (File.Exists(state.StagingPath)) throw new IOException("Recorded partial was not cleaned");
        var source = Path.Combine(root, "source.bin");
        if (!result.Success || !File.Exists(source) || File.Exists(Path.Combine(root, "target.bin"))
            || Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source))) != state.ExpectedHash)
            throw new IOException("Interrupted operation recovery failed");
        Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now, bytes = new FileInfo(source).Length,
            interruptedDuringCopy = state.MidCopy, partialWasPresent, recordedPartialRemoved = !File.Exists(state.StagingPath),
            separateProcess = true, uncommittedSnapshotFound = true, restoredContentVerified = true,
            note = state.MidCopy ? "Controlled process exit during native copy; separate process recovery. Not power-loss coverage." : "Controlled process exit after a completed move, before commit. Not power-loss coverage." },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
