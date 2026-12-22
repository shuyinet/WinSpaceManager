using System.Text;

namespace SysMgr.Core.Operations;

/// <summary>按数据目录持有实例锁；进程退出后由系统释放文件句柄。</summary>
public sealed class ApplicationInstanceLease : IDisposable
{
    private readonly FileStream _stream;
    private ApplicationInstanceLease(FileStream stream) => _stream = stream;

    public static ApplicationInstanceLease? TryAcquire(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        FileStream stream;
        try
        {
            stream = new FileStream(Path.Combine(dataDirectory, "application.instance.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
        try
        {
            stream.SetLength(0);
            var bytes = Encoding.UTF8.GetBytes(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            stream.Write(bytes);
            stream.Flush();
            return new ApplicationInstanceLease(stream);
        }
        catch { stream.Dispose(); throw; }
    }

    public static int? ReadOwnerProcessId(string dataDirectory)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(dataDirectory, "application.instance.lock"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return int.TryParse(reader.ReadToEnd(), out var id) && id > 0 ? id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => _stream.Dispose();
}
