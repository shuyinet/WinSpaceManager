using System.Diagnostics;
using SysMgr.Infra;
using Xunit;

namespace SysMgr.Modules.Tests;

public sealed class TaskQueryFacadeTests
{
    [Fact]
    public void ParserKeepsAllExecActionsAndTaskState()
    {
        const string xml = """
            <?xml version="1.0"?><Tasks>
            <Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\Tools\Update</URI></RegistrationInfo>
              <Settings><Enabled>false</Enabled></Settings><Triggers><LogonTrigger /></Triggers>
              <Actions><Exec><Command>C:\Other\first.exe</Command></Exec>
                <Exec><Command>C:\App with spaces\second.exe</Command></Exec></Actions>
            </Task>
            <Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\ComTask</URI></RegistrationInfo>
              <Actions><ComHandler><ClassId>sample</ClassId></ComHandler></Actions>
            </Task></Tasks>
            """;
        var tasks = TaskQueryFacade.ParseTasks(xml).ToArray();
        Assert.Equal(2, tasks.Length);
        Assert.False(tasks[0].Enabled);
        Assert.True(tasks[0].HasLogonTrigger);
        Assert.Equal(new[] { @"C:\Other\first.exe", @"C:\App with spaces\second.exe" }, tasks[0].ExecutablePaths);
        Assert.Equal(@"C:\Other\first.exe", tasks[0].ExecutablePath);
        Assert.False(tasks[0].HasUnresolvedActions);
        Assert.True(tasks[1].Enabled);
        Assert.Null(tasks[1].ExecutablePath);
        Assert.True(tasks[1].HasUnresolvedActions);
    }

    [Fact]
    public void ParserMarksMixedExecAndComActionsAsUnresolved()
    {
        const string xml = """
            <Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\Mixed</URI></RegistrationInfo>
              <Actions><Exec><Command>C:\App\owned.exe</Command></Exec><ComHandler><ClassId>sample</ClassId></ComHandler></Actions>
            </Task>
            """;
        var task = Assert.Single(TaskQueryFacade.ParseTasks(xml));
        Assert.Single(task.ExecutablePaths!);
        Assert.True(task.HasUnresolvedActions);
    }

    [Fact]
    public void TaskArgumentsRemainSeparateAndUseSystemExecutable()
    {
        var start = TaskQueryFacade.CreateStartInfo(["/change", "/tn", "\\Tools\\A quoted \" task", "/disable"]);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), start.FileName);
        Assert.Equal("\\Tools\\A quoted \" task", start.ArgumentList[2]);
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
    }

    private static ProcessStartInfo Script(string script)
    {
        var start = TaskQueryFacade.CreateStartInfo([]);
        start.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) start.ArgumentList.Add(argument);
        return start;
    }

    [Fact]
    public async Task RunnerDrainsLargeOutputAndErrorConcurrently()
    {
        var output = await TaskQueryFacade.RunProcessAsync(
            Script("[Console]::Out.Write(('o' * 131072)); [Console]::Error.Write(('e' * 131072)); exit 0"),
            TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal(new string('o', 131072), output);
    }

    [Fact]
    public async Task RunnerTimeoutStopsWaitingForSleepingProcess()
    {
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => TaskQueryFacade.RunProcessAsync(
            Script("Start-Sleep -Seconds 30"), TimeSpan.FromMilliseconds(300), CancellationToken.None));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RunnerPreservesCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TaskQueryFacade.RunProcessAsync(
            Script("Start-Sleep -Seconds 30"), TimeSpan.FromSeconds(10), cancellation.Token));
    }

    [Fact]
    public async Task RunnerReportsNonzeroExit()
    {
        var error = await Assert.ThrowsAsync<IOException>(() => TaskQueryFacade.RunProcessAsync(
            Script("[Console]::Error.Write('sample failure'); exit 17"), TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Contains("17", error.Message);
        Assert.Contains("sample failure", error.Message);
    }
}
