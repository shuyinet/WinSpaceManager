namespace SysMgr.Modules.Cleanup;

public static class BrowserLocationSettings
{
    public static Dictionary<JunkBrowser, string> Parse(string text)
    {
        var result = new Dictionary<JunkBrowser, string>();
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var separator = line.IndexOf('=');
            if (separator < 1 || !Enum.TryParse<JunkBrowser>(line[..separator].Trim(), true, out var browser)
                || !Enum.IsDefined(browser)) throw new ArgumentException("每行填写 浏览器名称=绝对路径");
            var path = line[(separator + 1)..].Trim();
            if (!result.TryAdd(browser, NormalizePath(path))) throw new ArgumentException($"浏览器重复：{browser}");
        }
        return result;
    }

    internal static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("浏览器目录必须为绝对路径");
        var fullPath = Path.GetFullPath(path);
        if (string.Equals(Path.TrimEndingDirectorySeparator(fullPath),
            Path.TrimEndingDirectorySeparator(Path.GetPathRoot(fullPath)!), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("浏览器目录不能是磁盘或共享根目录，请选择实际资料文件夹");
        return fullPath;
    }
}
