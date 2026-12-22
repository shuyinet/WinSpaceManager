namespace SysMgr.Core.SystemAccess;

/// <summary>
/// 将源目录的命名数据流复制并校验到调用方拥有的空暂存目录。
/// 目标已有命名流必须拒绝；取消或失败不得删除源，暂存内容交由调用方处理。
/// 不负责发布目录、复制子文件、应用目录元数据或移除源目录。
/// </summary>
public interface IDirectoryStreamCopy
{
    Task CopyAsync(string source, string stagingDirectory, CancellationToken ct, IProgress<long>? progress = null);
}
