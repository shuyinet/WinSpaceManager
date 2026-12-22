namespace SysMgr.Core.Operations;

/// <summary>执行条件未满足；当前动作尚未修改系统状态。</summary>
public sealed class OperationPreconditionFailedException(string message) : InvalidOperationException(message);
