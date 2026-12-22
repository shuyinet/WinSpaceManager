using System.IO;

namespace SysMgr.App;

internal sealed record ApplicationDataPaths(string Directory, string ConfigurationFile, bool Portable)
{
    public static ApplicationDataPaths Resolve(string applicationDirectory, string localApplicationData, IEnumerable<string> arguments)
    {
        var application = Path.GetFullPath(applicationDirectory);
        var portableConfig = Path.Combine(application, "sysmgr_portable.json");
        var portable = arguments.Any(argument => argument.Equals("--portable", StringComparison.OrdinalIgnoreCase)) || File.Exists(portableConfig);
        var directory = portable ? Path.Combine(application, "sysmgr-data") : Path.Combine(Path.GetFullPath(localApplicationData), "sysmgr");
        return new(directory, portable ? portableConfig : Path.Combine(directory, "config.json"), portable);
    }
}
