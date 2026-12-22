using SysMgr.Core.Queue;

namespace SysMgr.App.ViewModels;

internal static class OperationResultPresentation
{
    public static string Details(OperationResult result) => string.Join(Environment.NewLine + Environment.NewLine,
        new[] { result.Error }.Concat(result.Warnings ?? Array.Empty<string>())
            .Concat(result.RollbackOpId is { } recoveryId ? new[] { $"恢复记录编号：{recoveryId}" } : Array.Empty<string>())
            .Where(message => !string.IsNullOrWhiteSpace(message)).Distinct(StringComparer.Ordinal));

    public static string Failure(OperationResult result, string operation, bool cancellationRequested = false)
    {
        var state = result.RequiresManualRecovery ? $"{operation}未完成，需人工检查执行及恢复状态"
            : cancellationRequested ? $"{operation}已停止" : $"{operation}未完成";
        var recovery = result.RollbackOpId is { } id
            ? $"；恢复记录编号：{id}（可在历史与回滚中搜索）" : string.Empty;
        return $"{state}：{result.Error ?? "请查看执行及恢复结果"}" + WarningSuffix(result.Warnings) + recovery;
    }

    public static string WarningSuffix(IReadOnlyList<string>? warnings)
    {
        if (warnings is not { Count: > 0 }) return string.Empty;
        var messages = warnings.Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.Ordinal).Take(4).ToArray();
        if (messages.Length == 0) return string.Empty;
        var summary = string.Join("；", messages.Take(3).Select(message =>
            message.Length > 240 ? message[..240] + "…" : message));
        if (summary.Length > 240) summary = summary[..240] + "…";
        return $"；执行提示：{summary}（详情见执行日志与恢复记录）";
    }
}
