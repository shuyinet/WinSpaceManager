using System.Diagnostics;

namespace SysMgr.Infra;

/// <summary>通过系统 DISM 只读分析组件存储；保留本地化输出，不按语言猜测数值。</summary>
public static class ComponentStoreAnalyzer
{
    public static async Task<string> AnalyzeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = CreateStartInfo();
        using var process = new Process { StartInfo = start };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        return await RunAsync(process, timeout.Token, ct);
    }

    internal static ProcessStartInfo CreateStartInfo()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var encoding = System.Text.Encoding.GetEncoding(System.Globalization.CultureInfo.InstalledUICulture.TextInfo.OEMCodePage);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "dism.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/Online", "/Cleanup-Image", "/AnalyzeComponentStore" })
            start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task<string> RunAsync(Process process, CancellationToken token, CancellationToken ct)
    {
        if (!process.Start()) throw new IOException("无法启动系统组件分析");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            var text = await output.ConfigureAwait(false);
            var errors = await error.ConfigureAwait(false);
            if (process.ExitCode == 740) throw new UnauthorizedAccessException("系统组件分析需要管理员权限，请以管理员身份运行本程序后重试");
            if (process.ExitCode != 0)
                throw new IOException($"组件分析失败（{process.ExitCode}）：{text}\n{errors}");
            return text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("系统组件分析超过 5 分钟，请稍后重试");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
