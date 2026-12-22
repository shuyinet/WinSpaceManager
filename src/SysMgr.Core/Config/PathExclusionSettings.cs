namespace SysMgr.Core.Config;

public static class PathExclusionSettings
{
    private sealed record Preferences(string ExcludePaths = "");
    public static async Task<string[]> LoadAsync(IConfigStore config, CancellationToken ct)
        => Parse((await config.GetAsync<Preferences>("app", ct))?.ExcludePaths);

    public static string[] Parse(string? text) => (text ?? "").Replace("\r\n", "\n").Split('\n')
        .Select(path => path.Trim()).Where(path => path.Length > 0)
        .Select(path => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
            : throw new ArgumentException("排除路径必须为绝对路径"))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
