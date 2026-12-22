namespace SysMgr.Core.SystemAccess;

/// <summary>查询卷及文件标识，区分内容相同但身份不同的文件。</summary>
public interface IFileIdentity
{
    string GetIdentity(string path);
    /// <summary>实际卷标识；无法确认时返回 null，调用方不可据路径盘符推定同卷。</summary>
    string? GetVolumeRoot(string path) => null;
}
