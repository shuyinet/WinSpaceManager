using System.Threading.Channels;
using SysMgr.Core.Logging;
using SysMgr.Core.Operations;
using SysMgr.Core.Rollback;

namespace SysMgr.Core.Queue;

/// <summary>
/// 破坏性操作串行队列实现（TDD §2.2/§4.3）。
/// 内部 <see cref="Channel{T}"/> 单消费者：Snapshot（不可取消）→ 逐 action Execute → Commit；
/// 任一步异常/取消 → Rollback。同时实现 <see cref="IOperationPlanRegistry"/> 供协调器回溯计划。
/// </summary>
public sealed class DestructiveOpQueue : IDestructiveOpQueue, IOperationPlanRegistry
{
    private readonly IRollbackEngine _rollback;
    private readonly IOperationExecutor _executor;
    private readonly IOperationLogger _logger;
    private readonly Channel<QueueItem> _channel;
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    private readonly Dictionary<Guid, OperationPlan> _planRegistry = new();
    private const int CompletedPlanCapacity = 64;
    private readonly LinkedList<OperationPlan> _completedPlans = new();
    private readonly Dictionary<Guid, LinkedListNode<OperationPlan>> _completedPlanNodes = new();

    public DestructiveOpQueue(
        IRollbackEngine rollback,
        IOperationExecutor executor,
        IOperationLogger logger)
    {
        _rollback = rollback ?? throw new ArgumentNullException(nameof(rollback));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _channel = Channel.CreateUnbounded<QueueItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _ = Task.Run(ConsumeAsync);
    }

    /// <inheritdoc />
    public async Task<OperationResult> EnqueueAsync(
        OperationPlan plan,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        plan = plan with
        {
            Actions = Array.AsReadOnly(plan.Actions.Select(action => action with
            {
                ExcludedPaths = Freeze(action.ExcludedPaths),
                RequiredStoppedServices = Freeze(action.RequiredStoppedServices),
                RequiredStoppedProcessImages = Freeze(action.RequiredStoppedProcessImages)
            }).ToArray())
        };

        if (plan.PreviewRequired && !plan.UserConfirmed)
        {
            throw new InvalidOperationException(
                "计划要求 TRUST-02 预演，未经用户确认不得入队");
        }

        lock (_planRegistry)
        {
            if (!_planRegistry.TryAdd(plan.PlanId, plan))
                throw new InvalidOperationException("同一计划正在等待或执行，请勿重复提交");
        }

        var item = new QueueItem(plan, progress, ct);
        using var cancellation = ct.Register(item.CancelWhileWaiting);
        await _channel.Writer.WriteAsync(item, CancellationToken.None);
        return await item.Completion.Task;
    }

    private static IReadOnlyList<string>? Freeze(IReadOnlyList<string>? values)
        => values is null ? null : Array.AsReadOnly(values.ToArray());

    /// <inheritdoc />
    public OperationPlan? Find(Guid opId)
    {
        lock (_planRegistry)
        {
            return _planRegistry.TryGetValue(opId, out var plan) ? plan
                : _completedPlanNodes.TryGetValue(opId, out var completed) ? completed.Value : null;
        }
    }

    private void RetainCompletedPlan(OperationPlan plan)
    {
        lock (_planRegistry)
        {
            _planRegistry.Remove(plan.PlanId);
            if (_completedPlanNodes.Remove(plan.PlanId, out var old)) _completedPlans.Remove(old);
            _completedPlanNodes[plan.PlanId] = _completedPlans.AddLast(plan);
            while (_completedPlans.Count > CompletedPlanCapacity)
            {
                var oldest = _completedPlans.First!;
                _completedPlans.RemoveFirst();
                _completedPlanNodes.Remove(oldest.Value.PlanId);
            }
        }
    }

    public Task<RollbackResult> RestoreAsync(Guid opId, CancellationToken ct) => RestoreAsync(opId, null, ct);

    public async Task<RollbackResult> RestoreAsync(Guid opId, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        ReportSafely(progress, new OperationProgress(opId, OperationStage.Preparing, 0, 1, "等待当前操作结束"));
        await _operationGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            ReportSafely(progress, new OperationProgress(opId, OperationStage.RollingBack, 0, 1, "正在恢复"));
            return await _rollback.RollbackAsync(opId, progress, CancellationToken.None);
        }
        finally { _operationGate.Release(); }
    }

    private async Task ConsumeAsync()
    {
        while (await _channel.Reader.WaitToReadAsync())
        {
            while (_channel.Reader.TryRead(out var item))
            {
                await _operationGate.WaitAsync();
                try
                {
                    if (!item.TryStart()) { RetainCompletedPlan(item.Plan); continue; }
                    try
                    {
                        var result = await ProcessAsync(item);
                        RetainCompletedPlan(item.Plan);
                        item.Completion.SetResult(result);
                    }
                    catch (Exception ex)
                    {
                        // ProcessAsync 内部已兜底，不应走到这里；防止消费者崩掉
                        RetainCompletedPlan(item.Plan);
                        item.Completion.SetResult(new OperationResult(
                            item.Plan.PlanId, false, TimeSpan.Zero, ex.Message, item.Plan.PlanId));
                    }
                }
                finally { _operationGate.Release(); }
            }
        }
    }

    private async Task<OperationResult> ProcessAsync(QueueItem item)
    {
        var plan = item.Plan;
        var progress = item.Progress;
        var ct = item.CancellationToken;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (ct.IsCancellationRequested)
            return new OperationResult(plan.PlanId, false, sw.Elapsed, "任务已取消，未生成快照或执行操作", null);

        SnapshotHandle? handle = null;
        var warnings = new List<string>();
        var nonRestorableAttempts = 0;
        try
        {
            // 1. 快照阶段：一旦进入不可取消
            Report(progress, plan, OperationStage.Snapshot, 0, plan.Actions.Count, "生成回滚快照");
            handle = await _rollback.CreateSnapshotAsync(plan, CancellationToken.None);
            var nonRestorable = handle.NonRestorableActionIndices?.ToHashSet();

            // 2. 逐动作执行（此阶段可取消）
            for (var i = 0; i < plan.Actions.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var action = plan.Actions[i];
                Report(progress, plan, OperationStage.Executing, i, plan.Actions.Count,
                       DescribeAction(action));

                var actionSw = System.Diagnostics.Stopwatch.StartNew();
                var unbackedAttempt = false;
                try
                {
                    var actionIndex = i;
                    string? actionWarning = null;
                    var actionProgress = new ForwardProgress(value =>
                    {
                        if (value.Warning is not null)
                        {
                            actionWarning = value.Warning;
                            if (warnings.Count < 100) warnings.Add(value.Warning);
                        }
                        ReportSafely(progress, value with
                        {
                            PlanId = plan.PlanId, CurrentActionIndex = actionIndex, TotalActions = plan.Actions.Count
                        });
                    });
                    ct.ThrowIfCancellationRequested();
                    if (nonRestorable?.Contains(i) == true || (nonRestorable is null && handle.Strategy == RollbackStrategy.PathRecordOnly))
                    {
                        nonRestorableAttempts++;
                        unbackedAttempt = true;
                    }
                    await _executor.ExecuteAsync(action, actionProgress, ct);
                    await _rollback.RecordActionCompletedAsync(handle, actionIndex, action, CancellationToken.None);
                    actionSw.Stop();
                    Log(action, plan, actionWarning is null ? "Success" : "Partial", actionWarning, actionSw.ElapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    if (unbackedAttempt && ex is OperationPreconditionFailedException) nonRestorableAttempts--;
                    actionSw.Stop();
                    Log(action, plan, "Failed", ex.Message, actionSw.ElapsedMilliseconds);
                    throw new IOException($"{DescribeAction(action)}失败：{ex.Message}", ex);
                }
            }

            // 3. 提交
            Report(progress, plan, OperationStage.Committing, plan.Actions.Count, plan.Actions.Count, "提交操作");
            await _rollback.CommitAsync(handle, CancellationToken.None);

            sw.Stop();
            Report(progress, plan, OperationStage.Done, plan.Actions.Count, plan.Actions.Count, "完成");
            return new OperationResult(plan.PlanId, true, sw.Elapsed, null, null, warnings.ToArray());
        }
        catch (Exception ex)
        {
            sw.Stop();
            string? rollbackError = null;
            Report(progress, plan, OperationStage.RollingBack, 0, plan.Actions.Count, "执行失败，正在回滚");

            // 快照未建成（通常是快照自身失败）：无状态可回滚
            if (handle is not null)
            {
                try
                {
                    var rollbackResult = await _rollback.RollbackAsync(plan.PlanId,
                        new ForwardProgress(value => ReportSafely(progress, value with { PlanId = plan.PlanId, Stage = OperationStage.RollingBack })), CancellationToken.None);
                    if (!rollbackResult.Success)
                    {
                        rollbackError = string.Join("；", rollbackResult.Conflicts);
                        if (string.IsNullOrWhiteSpace(rollbackError)) rollbackError = "恢复未完成";
                        if (rollbackResult.FailureReportPath is not null)
                            rollbackError += $"；报告：{rollbackResult.FailureReportPath}";
                        _logger.LogOperation(new OperationLogEntry(
                            plan.PlanId, DateTimeOffset.Now, plan.ModuleId, plan.FrId,
                            "Rollback", null, null, null, "Failed", 0, rollbackError));
                    }
                }
                catch (Exception rollbackEx)
                {
                    rollbackError = rollbackEx.Message;
                    _logger.LogOperation(new OperationLogEntry(
                        plan.PlanId, DateTimeOffset.Now, plan.ModuleId, plan.FrId,
                        "Rollback", null, null, null, "Failed", 0, rollbackEx.Message));
                }
            }

            string? recoveryLimitation = null;
            if (nonRestorableAttempts > 0)
            {
                recoveryLimitation = $"已尝试执行 {nonRestorableAttempts} 个无备份步骤；已删除的数据或其他不可恢复更改不能由自动回滚还原，请检查实际结果";
                warnings.Add(recoveryLimitation);
                _logger.LogOperation(new OperationLogEntry(plan.PlanId, DateTimeOffset.Now, plan.ModuleId, plan.FrId,
                    "Rollback", null, null, null, "Partial", 0, recoveryLimitation));
            }
            var state = handle is null ? "未执行（快照未完成）"
                : rollbackError is not null ? "回滚失败，需人工检查"
                : recoveryLimitation is not null ? "已回滚有备份步骤，无备份更改需检查" : "已执行回滚";
            Report(progress, plan, OperationStage.Done, 0, plan.Actions.Count, state);
            var error = rollbackError is null ? ex.Message
                : $"{ex.Message}；回滚失败：{rollbackError}";
            if (recoveryLimitation is not null) error += $"；{recoveryLimitation}";
            return new OperationResult(plan.PlanId, false, sw.Elapsed, error,
                handle is null ? null : plan.PlanId, warnings.ToArray(),
                RequiresManualRecovery: rollbackError is not null || recoveryLimitation is not null);
        }
    }

    private sealed class ForwardProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }
    private static void Report(
        IProgress<OperationProgress>? progress,
        OperationPlan plan,
        OperationStage stage,
        int current,
        int total,
        string description)
    {
        ReportSafely(progress, new OperationProgress(plan.PlanId, stage, current, total, description));
    }

    private static void ReportSafely(IProgress<OperationProgress>? progress, OperationProgress value)
    {
        try { progress?.Report(value); }
        catch (Exception ex)
        {
            // Display observers must not interrupt execution, commit, or recovery.
            System.Diagnostics.Trace.WriteLine($"Operation progress observer failed: {ex.Message}");
        }
    }

    private void Log(
        OperationAction action,
        OperationPlan plan,
        string status,
        string? error,
        long durationMs)
    {
        _logger.LogOperation(new OperationLogEntry(
            plan.PlanId,
            DateTimeOffset.Now,
            plan.ModuleId,
            plan.FrId,
            action.Kind.ToString(),
            action.Target ?? action.Key ?? action.ServiceName ?? action.TaskPath,
            action.OriginalValue,
            action.NewValue,
            status,
            durationMs,
            error));
    }

    private static string DescribeAction(OperationAction action) => action.Kind switch
    {
        ActionKind.DeleteFile => $"删除 {action.Target}",
        ActionKind.Purge => $"清理 {action.Target}",
        ActionKind.MoveFile => $"迁移 {action.Target} → {action.NewPath}",
        ActionKind.DeleteRegistry => $"删除注册表 {action.Key}",
        ActionKind.SetRegistry => $"写入注册表 {action.Key}",
        ActionKind.StopService => $"停止服务 {action.ServiceName}",
        ActionKind.DisableService => $"禁用服务 {action.ServiceName}",
        ActionKind.DisableStartup => $"禁用启动项 {action.Target}",
        ActionKind.DeleteScheduledTask => $"删除计划任务 {action.TaskPath}",
        ActionKind.Shred => $"粉碎 {action.Target}",
        ActionKind.KillProcess => $"结束进程 {action.Target}",
        ActionKind.RunExternalUninstaller => $"运行卸载程序 {action.Target}",
        ActionKind.CreateJunction => $"创建联接 {action.Target} → {action.NewPath}",
        ActionKind.RedirectKnownFolder => $"改写保存位置 {action.NewValue}",
        ActionKind.SetStartupEnabled => $"切换启动项状态 {action.ValueName}",
        ActionKind.SetScheduledTaskEnabled => $"切换计划任务状态 {action.TaskPath}",
        ActionKind.SetDirectoryMetadata => $"保留目录信息 {action.Target}",
        ActionKind.CreateDirectory => $"创建目标目录 {action.Target}",
        ActionKind.RemoveEmptyDirectoryTree => $"移除已搬空的源目录 {action.Target}",
        ActionKind.CopyFile => $"复制副本 {action.Target} → {action.NewPath}",
        _ => action.Kind.ToString()
    };

    private sealed record QueueItem(
        OperationPlan Plan,
        IProgress<OperationProgress>? Progress,
        CancellationToken CancellationToken)
    {
        // Only the consumer or cancellation callback can claim a waiting item.
        private int _state; // 0=waiting, 1=started, 2=canceled before start
        public bool TryStart() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        public void CancelWhileWaiting()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return;
            Completion.TrySetResult(new OperationResult(Plan.PlanId, false, TimeSpan.Zero,
                "等待中的任务已取消，未生成快照或执行操作", null));
        }

        public TaskCompletionSource<OperationResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
