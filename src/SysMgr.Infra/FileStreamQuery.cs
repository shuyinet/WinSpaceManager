using SysMgr.Core.SystemAccess;
namespace SysMgr.Infra;
public sealed class FileStreamQuery : IFileStreams
{
    public IReadOnlyList<string> Enumerate(string path) => Native.FileStreamsNative.Enumerate(path);
}
