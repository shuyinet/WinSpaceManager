using SysMgr.Modules.Internal;

namespace SysMgr.Modules.Migration;

public sealed record FolderSizeEstimate(long Bytes, bool Complete)
{
    public static FolderSizeEstimate Measure(string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) return new(0, false);
        var bytes = FileUtilities.Measure(root, null, out var complete, ct);
        return new(bytes, complete);
    }
}
