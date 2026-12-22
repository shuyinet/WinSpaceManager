namespace SysMgr.Core.Operations;
public sealed record DirectoryMetadata(DateTime CreationTimeUtc, DateTime LastWriteTimeUtc, string AccessSddl, bool ProtectedAccess);
