using System.Security.Cryptography;
using SysMgr.Core.SystemAccess;

namespace SysMgr.Infra;

/// <summary>将目录命名流复制到调用方拥有的暂存目录；失败时保留暂存内容供检查。</summary>
public sealed class DirectoryStreamCopy : IDirectoryStreamCopy, IVerifiedDirectoryStreamRestore
{
    public async Task RestoreMissingAsync(string verifiedCopy, string destination, IReadOnlyDictionary<string, string> expected, CancellationToken ct)
    {
        verifiedCopy = Path.TrimEndingDirectorySeparator(Path.GetFullPath(verifiedCopy));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        expected = expected.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (!await MatchesAsync(verifiedCopy, expected, ct)) throw new IOException("目录流恢复副本与记录不一致");
        FileSystemLinkGuard.EnsureNoLinks(destination, requireExists: true);
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new FileStreamQuery().Enumerate(destination).Where(name => name != "::$DATA"))
        {
            ct.ThrowIfCancellationRequested();
            await using var stream = File.OpenRead(destination + name);
            if (!expected.TryGetValue(name, out var hash)
                || !string.Equals(hash, Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)), StringComparison.OrdinalIgnoreCase))
                throw new IOException("目录流恢复位置已有额外或改写内容，已保留");
            existing.Add(name);
        }
        foreach (var name in expected.Keys.Where(name => !existing.Contains(name)))
        {
            ct.ThrowIfCancellationRequested();
            FileSystemLinkGuard.EnsureNoLinks(verifiedCopy, requireExists: true);
            FileSystemLinkGuard.EnsureNoLinks(destination, requireExists: true);
            await using var input = File.OpenRead(verifiedCopy + name);
            await using var output = new FileStream(destination + name, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, ct);
        }
        if (!await MatchesAsync(destination, expected, ct)) throw new IOException("目录流恢复后校验失败，已保留副本");
    }

    public async Task RemoveVerifiedSourceAsync(string source, string verifiedDestination,
        IReadOnlyDictionary<string, string> expected, CancellationToken ct)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        verifiedDestination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(verifiedDestination));
        expected = expected.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (string.Equals(source, verifiedDestination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("目录流源与副本位置不能相同");
        FileSystemLinkGuard.EnsureNoLinks(source, requireExists: true);
        FileSystemLinkGuard.EnsureNoLinks(verifiedDestination, requireExists: true);
        var identities = new FileIdentityQuery();
        var sourceIdentity = identities.GetIdentity(source);
        var destinationIdentity = identities.GetIdentity(verifiedDestination);
        if (sourceIdentity is null || destinationIdentity is null || sourceIdentity == destinationIdentity)
            throw new IOException("无法确认源目录与副本是不同对象，未移除源流");
        if (!await MatchesAsync(source, expected, ct) || !await MatchesAsync(verifiedDestination, expected, ct))
            throw new IOException("目录流源或副本与计划不一致，未移除源流");
        FileSystemLinkGuard.EnsureNoLinks(source, requireExists: true);
        FileSystemLinkGuard.EnsureNoLinks(verifiedDestination, requireExists: true);
        foreach (var name in expected.Keys)
        {
            ct.ThrowIfCancellationRequested();
            File.Delete(source + name);
        }
    }

    public async Task<bool> MatchesAsync(string directory, IReadOnlyDictionary<string, string> expected, CancellationToken ct)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        ct.ThrowIfCancellationRequested();
        FileSystemLinkGuard.EnsureNoLinks(directory, requireExists: true);
        var names = new FileStreamQuery().Enumerate(directory).Where(name => name != "::$DATA").ToArray();
        if (names.Length != expected.Count) return false;
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (!expected.TryGetValue(name, out var hash)) return false;
            await using var stream = File.OpenRead(directory + name);
            if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)), hash, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    public async Task CopyAsync(string source, string stagingDirectory, CancellationToken ct, IProgress<long>? progress = null)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        stagingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
        ct.ThrowIfCancellationRequested();
        FileSystemLinkGuard.EnsureNoLinks(source, requireExists: true);
        FileSystemLinkGuard.EnsureNoLinks(stagingDirectory, requireExists: true);
        if (!Directory.Exists(source) || !Directory.Exists(stagingDirectory))
            throw new IOException("目录数据流复制需要已存在的源目录和暂存目录");
        var streams = new FileStreamQuery();
        var names = streams.Enumerate(source).Where(name => name != "::$DATA").ToArray();
        if (streams.Enumerate(stagingDirectory).Any(name => name != "::$DATA"))
            throw new IOException("目录数据流暂存位置已有内容，未开始复制");
        var buffer = names.Length == 0 ? Array.Empty<byte>() : new byte[128 * 1024];
        long copiedBytes = 0;
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (!name.StartsWith(':') || !name.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase)
                || name[1..^6].IndexOfAny([':', '\\', '/']) >= 0 || name.Length <= 7)
                throw new IOException("目录数据流名称无效");
            FileSystemLinkGuard.EnsureNoLinks(source, requireExists: true);
            FileSystemLinkGuard.EnsureNoLinks(stagingDirectory, requireExists: true);
            await using (var input = new FileStream(source + name, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(stagingDirectory + name, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) != 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    copiedBytes = checked(copiedBytes + read);
                    progress?.Report(copiedBytes);
                    ct.ThrowIfCancellationRequested();
                }
            }
            await using var original = File.OpenRead(source + name);
            await using var copied = File.OpenRead(stagingDirectory + name);
            var expected = await SHA256.HashDataAsync(original, ct);
            var actual = await SHA256.HashDataAsync(copied, ct);
            if (!expected.SequenceEqual(actual)) throw new IOException($"目录数据流校验失败：{source}{name}");
        }
        ct.ThrowIfCancellationRequested();
        if (!names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).SequenceEqual(
            streams.Enumerate(stagingDirectory).Where(name => name != "::$DATA").OrderBy(name => name, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            throw new IOException("复制期间目标目录数据流集合发生变化");
        if (!names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).SequenceEqual(
            streams.Enumerate(source).Where(name => name != "::$DATA").OrderBy(name => name, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            throw new IOException("复制期间目录数据流集合发生变化");
    }
}
