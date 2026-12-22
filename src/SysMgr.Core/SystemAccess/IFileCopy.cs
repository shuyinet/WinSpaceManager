namespace SysMgr.Core.SystemAccess;

/// <summary>不覆盖目标的文件复制端口，保留命名数据流并支持取消。</summary>
public interface IFileCopy
{
    void Copy(string source, string destination, CancellationToken ct);
    void Copy(string source, string destination, CancellationToken ct, Action<long, long>? progress)
        => Copy(source, destination, ct);
}
