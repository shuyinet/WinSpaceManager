using SysMgr.Core.Operations;

namespace SysMgr.Core.Queue;

/// <summary>
/// 已执行计划回溯端口。由 OpQueue 实现，协调器（如卸载后联动残留扫描）
/// 据此取回 opId 对应的计划，避免在事件链中重复传参。
/// </summary>
public interface IOperationPlanRegistry
{
    /// <summary>按 opId 查找等待中、执行中或最近保留的已结束计划；未保留则返回 null。历史恢复应使用磁盘快照。</summary>
    OperationPlan? Find(Guid opId);
}
