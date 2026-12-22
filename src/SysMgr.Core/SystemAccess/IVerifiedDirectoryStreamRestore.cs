namespace SysMgr.Core.SystemAccess;

/// <summary>从校验副本补回已有目录缺失的命名流；不覆盖额外或改写内容。</summary>
public interface IVerifiedDirectoryStreamRestore
{
    Task RestoreMissingAsync(string verifiedCopy, string destination, IReadOnlyDictionary<string, string> expected, CancellationToken ct);
}
