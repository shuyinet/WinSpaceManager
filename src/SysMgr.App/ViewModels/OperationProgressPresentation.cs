using SysMgr.Core.Queue;

namespace SysMgr.App.ViewModels;

internal static class OperationProgressPresentation
{
    public static string Format(OperationProgress progress)
    {
        var description = string.IsNullOrWhiteSpace(progress.CurrentActionDescription)
            ? progress.Stage switch
            {
                OperationStage.Preparing => "正在准备",
                OperationStage.Snapshot => "正在创建恢复记录",
                OperationStage.Executing => "正在执行",
                OperationStage.Committing => "正在确认结果",
                OperationStage.RollingBack => "正在恢复",
                OperationStage.Done => "处理结束",
                _ => "正在处理"
            }
            : progress.CurrentActionDescription;
        // 队列执行索引从 0 开始；只有有效动作索引才展示步骤，其他阶段没有正在执行的动作。
        return progress.Stage == OperationStage.Executing && progress.TotalActions > 0
            && progress.CurrentActionIndex >= 0 && progress.CurrentActionIndex < progress.TotalActions
            ? $"{description}（第 {progress.CurrentActionIndex + 1}/{progress.TotalActions} 步）"
            : description;
    }
}
