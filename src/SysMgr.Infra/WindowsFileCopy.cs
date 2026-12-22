using SysMgr.Core.SystemAccess;

namespace SysMgr.Infra;

public sealed class WindowsFileCopy : IFileCopy
{
    public void Copy(string source, string destination, CancellationToken ct)
        => Copy(source, destination, ct, null);

    public void Copy(string source, string destination, CancellationToken ct, Action<long, long>? progress)
        => Native.Kernel32Native.CopyFilePreservingStreams(source, destination, ct, progress);
}
