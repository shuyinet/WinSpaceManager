namespace SysMgr.Modules.Internal;

internal static class AsyncEnumeration
{
    public static async IAsyncEnumerable<T[]> ReadBatchesAsync<T>(Func<IEnumerator<T>> factory, int batchSize,
        Action<Exception> onReadFailure, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        IEnumerator<T>? iterator = null;
        try
        {
            while (true)
            {
                var batch = new List<T>(batchSize);
                var failed = false;
                try
                {
                    await Task.Run(() =>
                    {
                        iterator ??= factory();
                        while (batch.Count < batchSize)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!iterator.MoveNext()) break;
                            batch.Add(iterator.Current);
                        }
                    }, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { failed = true; onReadFailure(ex); }
                if (batch.Count > 0) yield return batch.ToArray();
                if (failed || batch.Count < batchSize) yield break;
            }
        }
        finally { iterator?.Dispose(); }
    }
}
