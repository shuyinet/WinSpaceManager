using SysMgr.Core.SystemAccess;

namespace SysMgr.Infra;

public sealed class FileIdentityQuery : IFileIdentity
{
    public string GetIdentity(string path) => Native.FileIdentityNative.GetIdentity(path);
    public string? GetVolumeRoot(string path) => Native.FileIdentityNative.TryGetVolumeRoot(path);
}
