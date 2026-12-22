using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;
using SysMgr.Core.SystemAccess;

namespace SysMgr.Infra;

/// <summary>
/// 计划任务查询实现（ITaskQuery 端口）。
/// 通过 schtasks /query /xml 获取语言中立 XML（避免本地化 CSV 列名问题），按命名空间解析；
/// 删除走 schtasks /delete。
/// </summary>
public sealed class TaskQueryFacade : ITaskQuery
{
    private const string TaskSchema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <inheritdoc />
    public IReadOnlyCollection<ScheduledTaskInfo> Enumerate()
        => EnumerateAsync(CancellationToken.None).GetAwaiter().GetResult();

    public async Task<IReadOnlyCollection<ScheduledTaskInfo>> EnumerateAsync(CancellationToken ct)
    {
        var xml = await RunProcessAsync(CreateStartInfo(["/query", "/xml"]), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return ParseTasks(xml);
    }

    internal static IReadOnlyCollection<ScheduledTaskInfo> ParseTasks(string xml)
    {
        var doc = new XmlDocument();
        doc.LoadXml(NormalizeTaskListXml(xml));

        var ns = new XmlNamespaceManager(doc.NameTable);
        ns.AddNamespace("t", TaskSchema);

        var result = new List<ScheduledTaskInfo>();
        foreach (XmlNode taskNode in doc.SelectNodes("//t:Task", ns)!)
        {
            var uri = taskNode.SelectSingleNode("t:RegistrationInfo/t:URI", ns)?.InnerText;
            var commands = taskNode.SelectNodes("t:Actions/t:Exec/t:Command", ns)!.Cast<XmlNode>()
                .Select(node => node.InnerText).Where(command => !string.IsNullOrWhiteSpace(command))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (string.IsNullOrEmpty(uri))
            {
                continue;
            }
            var name = uri.Contains('\\') ? uri[(uri.LastIndexOf('\\') + 1)..] : uri;
            // Settings/Enabled 缺省为 true；Triggers 下存在 LogonTrigger 即登录触发项
            var enabledText = taskNode.SelectSingleNode("t:Settings/t:Enabled", ns)?.InnerText;
            var enabled = !"false".Equals(enabledText, StringComparison.OrdinalIgnoreCase);
            var hasLogonTrigger = taskNode.SelectSingleNode("t:Triggers/t:LogonTrigger", ns) is not null;
            var actions = taskNode.SelectNodes("t:Actions/*", ns)!.Cast<XmlNode>().ToArray();
            var unresolved = actions.Length == 0 || actions.Any(action => action.LocalName != "Exec"
                || string.IsNullOrWhiteSpace(action.SelectSingleNode("t:Command", ns)?.InnerText));
            result.Add(new ScheduledTaskInfo(uri, name, commands.FirstOrDefault(), enabled, hasLogonTrigger, commands, unresolved));
        }
        return result;
    }

    /// <summary>
    /// schtasks /query /xml 输出规范化：实格式为 &lt;Tasks&gt; 包装 + 每任务一段带
    /// &lt;?xml?&gt; 声明的完整文档 + 任务名注释。剥掉全部声明与外层包装后重新包根，
    /// 得到可一次 LoadXml 的合法 XML。
    /// </summary>
    internal static string NormalizeTaskListXml(string output)
    {
        var body = Regex.Replace(output, @"<\?xml[^?]*\?>", string.Empty);
        body = Regex.Replace(body, @"</?Tasks\s*>", string.Empty);
        return "<Tasks>" + body + "</Tasks>";
    }

    /// <inheritdoc />
    public void DeleteTask(string taskPath)
    {
        RunProcessAsync(CreateStartInfo(["/delete", "/tn", taskPath, "/f"]), TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public void SetTaskEnabled(string taskPath, bool enabled)
    {
        RunProcessAsync(CreateStartInfo(["/change", "/tn", taskPath, enabled ? "/enable" : "/disable"]), TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
    }

    internal static ProcessStartInfo CreateStartInfo(IEnumerable<string> arguments)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        return psi;
    }

    internal static async Task<string> RunProcessAsync(ProcessStartInfo start, TimeSpan limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("无法启动计划任务查询");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var results = await Task.WhenAll(output, error).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException($"schtasks 执行失败（{process.ExitCode}）：{results[1].Trim()}");
            return results[0];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"计划任务查询超过 {limit.TotalSeconds:g} 秒，请稍后重试");
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            finally
            {
                // Observe both reader tasks even when waiting was canceled.
                try { await Task.WhenAll(output, error).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
