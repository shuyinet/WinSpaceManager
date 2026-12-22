using SysMgr.Core.SystemAccess;

namespace SysMgr.Modules.Cleanup;

internal static class FirefoxProfileRegistry
{
    internal sealed record Registration(string Path, string? RelativePath)
    {
        public string LocalCachePath(string localStore, bool useDefaultStore) => useDefaultStore && RelativePath is { } relative
            ? System.IO.Path.Combine(localStore, relative, "cache2") : System.IO.Path.Combine(Path, "cache2");
    }

    public static IReadOnlyList<Registration> ReadProfiles(string root, CancellationToken ct, Action<string, Exception> onFailure,
        Action<string>? onStoreId = null, Func<string, bool>? isExcluded = null)
    {
        var file = Path.Combine(root, "profiles.ini");
        if (isExcluded?.Invoke(file) == true) return [];
        var sections = new List<Dictionary<string, string>>();
        var ambiguousSections = new HashSet<Dictionary<string, string>>();
        try
        {
            ct.ThrowIfCancellationRequested();
            FileSystemLinkGuard.EnsureNoLinks(file, requireExists: true);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StringReader(ReadIniText(stream, ct));
            Dictionary<string, string>? current = null;
            var bySectionName = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            while (reader.ReadLine() is { } raw)
            {
                ct.ThrowIfCancellationRequested();
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
                if (line.StartsWith('[') && !line.EndsWith(']'))
                {
                    onFailure(file, new IOException("profiles.ini 节标题不完整，已跳过该节"));
                    current = null;
                    continue;
                }
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    var section = line[1..^1];
                    current = section.StartsWith("Profile", StringComparison.OrdinalIgnoreCase)
                        && section.Length > 7 && section[7..].All(char.IsAsciiDigit)
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : null;
                    if (current is not null)
                    {
                        if (bySectionName.TryGetValue(section, out var previous))
                        {
                            ambiguousSections.Add(previous);
                            ambiguousSections.Add(current);
                            onFailure(file, new IOException($"profiles.ini 存在重复配置节：{section}，未使用歧义登记"));
                        }
                        else bySectionName.Add(section, current);
                        sections.Add(current);
                    }
                    continue;
                }
                if (current is null) continue;
                var separator = line.IndexOf('=');
                if (separator <= 0 || !current.TryAdd(line[..separator].Trim(), line[(separator + 1)..].Trim()))
                    current["!invalid"] = "1";
            }
            FileSystemLinkGuard.EnsureNoLinks(file, requireExists: true);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { onFailure(file, error); return []; }

        var results = new Dictionary<string, Registration>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            ct.ThrowIfCancellationRequested();
            if (ambiguousSections.Contains(section)) continue;
            try
            {
                if (section.TryGetValue("StoreID", out var storeId))
                {
                    if (storeId.Length is 0 or > 128 || !storeId.All(char.IsAsciiLetterOrDigit))
                        onFailure(file, new IOException("配置组标识无效，未读取该配置组"));
                    else onStoreId?.Invoke(storeId);
                }
                if (section.ContainsKey("!invalid") || !section.TryGetValue("Path", out var path)
                    || !section.TryGetValue("IsRelative", out var relative) || relative is not ("0" or "1"))
                    throw new IOException("profiles.ini 配置条目的路径或相对位置标记无效");
                string? relativePath = null;
                if (relative == "1")
                {
                    if (Path.IsPathRooted(path)) throw new IOException("相对配置路径不能带盘符或根目录");
                    var resolved = Path.GetFullPath(Path.Combine(root, path));
                    if (!Internal.FileUtilities.IsUnder(resolved, root)) throw new IOException("相对配置路径越出浏览器根目录");
                    relativePath = Path.GetRelativePath(root, resolved);
                    path = resolved;
                }
                path = Path.TrimEndingDirectorySeparator(BrowserLocationSettings.NormalizePath(path));
                if (isExcluded?.Invoke(path) == true) continue;
                FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true);
                if (!File.GetAttributes(path).HasFlag(FileAttributes.Directory)
                    || !File.Exists(Path.Combine(path, "prefs.js"))) throw new IOException("外部配置目录缺失或未确认 Firefox 配置标记");
                var registration = new Registration(path, relativePath);
                if (results.TryGetValue(path, out var previous)
                    && !string.Equals(previous.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("同一配置目录登记了不同缓存位置，计量可能不完整");
                results[path] = registration;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException) { onFailure(file, error); }
        }
        return results.Values.ToArray();
    }

    internal static string ReadIniText(Stream stream, CancellationToken ct)
    {
        const int limit = 1024 * 1024;
        using var snapshot = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Read one byte beyond the budget to detect a growing file without
            // trusting its earlier length or allocating an unbounded text line.
            var count = stream.Read(buffer, 0, Math.Min(buffer.Length, limit + 1 - (int)snapshot.Length));
            ct.ThrowIfCancellationRequested();
            if (count == 0) break;
            snapshot.Write(buffer, 0, count);
            if (snapshot.Length > limit) throw new IOException("profiles.ini 超过读取上限，未解析外部配置");
        }
        snapshot.Position = 0;
        using var reader = new StreamReader(snapshot);
        var text = reader.ReadToEnd();
        ct.ThrowIfCancellationRequested();
        return text;
    }

    public static IReadOnlyList<Registration> ReadProfileGroups(string root, IEnumerable<string> storeIds, CancellationToken ct,
        Action<string, Exception> onFailure, Func<string, bool>? isExcluded = null)
    {
        var results = new Dictionary<string, Registration>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in storeIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (id.Length is 0 or > 128 || !id.All(char.IsAsciiLetterOrDigit))
            { onFailure(root, new IOException("配置组标识无效")); continue; }
            var database = Path.Combine(root, "Profile Groups", id + ".sqlite");
            if (isExcluded?.Invoke(database) == true) continue;
            IReadOnlyList<string> paths;
            try { paths = SysMgr.Infra.FirefoxHistoryInspector.ReadProfileStorePaths(database, ct); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { onFailure(database, error); continue; }
            foreach (var stored in paths)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var path = ResolveGroupProfilePath(root, stored);
                    if (isExcluded?.Invoke(path) == true) continue;
                    FileSystemLinkGuard.EnsureNoLinks(path, requireExists: true);
                    if (!File.GetAttributes(path).HasFlag(FileAttributes.Directory) || !File.Exists(Path.Combine(path, "prefs.js")))
                        throw new IOException("配置组中的目录未确认 Firefox 配置标记");
                    results[path] = new(path, Internal.FileUtilities.IsUnder(path, root) ? Path.GetRelativePath(root, path) : null);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                    or NotSupportedException or System.Security.SecurityException) { onFailure(database, error); }
            }
        }
        return results.Values.ToArray();
    }

    internal static string ResolveGroupProfilePath(string root, string stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) throw new IOException("配置组路径为空");
        if (Path.IsPathFullyQualified(stored)) return Path.TrimEndingDirectorySeparator(BrowserLocationSettings.NormalizePath(stored));
        if (Path.IsPathRooted(stored)) throw new IOException("配置组包含不完整盘符路径");
        string? target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in stored.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (target is null) throw new IOException("配置组路径越出根目录后缺少新盘符");
                target = Path.GetDirectoryName(target);
            }
            else if (target is null)
            {
                if (part.Length != 2 || !char.IsAsciiLetter(part[0]) || part[1] != ':')
                    throw new IOException("配置组跨卷路径缺少有效盘符");
                target = part + Path.DirectorySeparatorChar;
            }
            else
            {
                if (part.Any(character => invalid.Contains(character))) throw new IOException("配置组目录名无效");
                target = Path.Combine(target, part);
            }
        }
        if (target is null) throw new IOException("配置组路径未指定目标目录");
        return Path.TrimEndingDirectorySeparator(BrowserLocationSettings.NormalizePath(target));
    }
}
