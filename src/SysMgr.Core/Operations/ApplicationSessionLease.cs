namespace SysMgr.Core.Operations;

/// <summary>持有当前用户会话的实例互斥量；必须在取得所有权的线程释放。</summary>
public sealed class ApplicationSessionLease : IDisposable
{
    private readonly Mutex _mutex;
    private ApplicationSessionLease(Mutex mutex) => _mutex = mutex;

    public static ApplicationSessionLease? TryAcquire(string name)
    {
        var mutex = new Mutex(false, name);
        try
        {
            bool owned;
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            if (owned) return new(mutex);
            mutex.Dispose();
            return null;
        }
        catch { mutex.Dispose(); throw; }
    }

    public void Dispose()
    {
        try { _mutex.ReleaseMutex(); }
        finally { _mutex.Dispose(); }
    }
}
