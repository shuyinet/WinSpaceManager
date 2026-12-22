namespace SysMgr.Core.Queue;

/// <summary>
/// 破坏性操作执行结果。Success=true 表示 actions 全部执行成功并已 Commit；
/// Warnings 记录尽力清理时保留的项目；Success=true 不表示所有候选文件都已删除。
/// Success=false 表示任务未完成；RequiresManualRecovery=true 表示恢复失败或已尝试无备份步骤，需人工检查。
/// </summary>
public sealed record OperationResult(
    Guid PlanId,
    bool Success,
    TimeSpan Duration,
    string? Error,
    Guid? RollbackOpId,
    IReadOnlyList<string>? Warnings = null,
    bool RequiresManualRecovery = false);
