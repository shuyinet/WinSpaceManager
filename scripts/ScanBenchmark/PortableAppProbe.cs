using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SysMgr.Core.Logging;
using SysMgr.Core.Operations;
using SysMgr.Core.Queue;
using SysMgr.Core.Rollback;
using SysMgr.Core.Safety;
using SysMgr.Infra;

internal static class PortableAppProbe
{
    public static async Task RunAsync(string sampleDirectory, string sourceParent, string targetParent)
    {
        if (Path.GetPathRoot(Path.GetFullPath(sourceParent)) == Path.GetPathRoot(Path.GetFullPath(targetParent)))
            throw new ArgumentException("Use different volumes");
        var id = "WinSpacePortable-" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(sourceParent, id);
        var target = Path.Combine(targetParent, id);
        var source = Path.Combine(root, "application");
        Directory.CreateDirectory(source);
        try
        {
            foreach (var file in Directory.GetFiles(sampleDirectory)) File.Copy(file, Path.Combine(source, Path.GetFileName(file)));
            var executable = Path.Combine(source, "PortableAppSample.exe");
            await VerifyLaunchAsync(executable);
            var actions = new List<OperationAction>();
            OperationAction Action(ActionKind kind, string path, string? destination = null, string? hash = null)
                => new(kind, path, destination, null, hash, null, null, null, null, null, null);
            actions.Add(Action(ActionKind.CreateDirectory, target));
            foreach (var file in Directory.GetFiles(source))
                actions.Add(Action(ActionKind.MoveFile, file, Path.Combine(target, Path.GetFileName(file)),
                    Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file)))));
            actions.Add(Action(ActionKind.RemoveEmptyDirectoryTree, source));
            actions.Add(Action(ActionKind.CreateJunction, source, target));
            var plan = new OperationPlan(Guid.NewGuid(), "probe", "portable-app", "Isolated portable application migration",
                SafetyLevel.Medium, actions, true, true, DestinationBackedRollback: true);
            var engine = new FileRollbackEngine(Path.Combine(root, "rollback"), new RegistryFacade());
            var executor = new WindowsOperationExecutor(new RegistryFacade(), null!, null!, null!, new LinkManager(), null!, null!);
            var queue = new DestructiveOpQueue(engine, executor, new OperationLogger(Path.Combine(root, "history.jsonl")));
            var result = await queue.EnqueueAsync(plan, null, CancellationToken.None);
            if (!result.Success) throw new IOException(result.Error);
            await VerifyLaunchAsync(executable);
            if (!File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Missing junction");
            var rollback = await new FileRollbackEngine(Path.Combine(root, "rollback"), new RegistryFacade())
                .RollbackAsync(plan.PlanId, CancellationToken.None);
            if (!rollback.Success) throw new IOException(string.Join(";", rollback.Conflicts));
            await VerifyLaunchAsync(executable);
            if (Directory.Exists(target)) throw new IOException("Target was not removed");
            Console.WriteLine(JsonSerializer.Serialize(new { measuredAt = DateTimeOffset.Now,
                sourceVolume = Path.GetPathRoot(root), targetVolume = Path.GetPathRoot(target),
                launchedBeforeMove = true, launchedThroughOriginalPathAfterMove = true,
                launchedAfterRollback = true, payloadVerified = true,
                note = "Built-in isolated portable sample; does not cover installed applications, services, drivers or licensing." },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(target)) Directory.Delete(target, true);
        }
    }

    private static async Task VerifyLaunchAsync(string executable)
    {
        using var process = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true }) ?? throw new IOException("Launch failed");
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 || !output.Contains("sample-content")) throw new IOException("Application data verification failed");
    }
}
