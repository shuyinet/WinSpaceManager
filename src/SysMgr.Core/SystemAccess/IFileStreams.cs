namespace SysMgr.Core.SystemAccess;
/// <summary>枚举文件数据流名，包含主数据流 ::$DATA。</summary>
public interface IFileStreams
{
    IReadOnlyList<string> Enumerate(string path);
}
