using System.Diagnostics;
using SysMgr.Infra;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class ProcessQueryFacadeTests
{
    [Fact]
    public void ExplicitCloseWaitsForOwnedChildExitAndToleratesAlreadyExitedProcess()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("ping -n 30 127.0.0.1 >nul");
        using var child = Process.Start(start)!;
        try
        {
            var facade = new ProcessQueryFacade();
            facade.Kill(child.Id, entireProcessTree: true);
            Assert.True(child.WaitForExit(0));
            facade.Kill(child.Id, entireProcessTree: true);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); }
        }
    }
}
