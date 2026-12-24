namespace ZZZScannerNext.Scanning;

// Do not publish any results until the batch operation has returned. Once a slot
// has been published it must never be replayed by another exception handler.
internal static class IsolatedOcr
{
    public static bool Recoverable(Exception error) => error is not
        (OperationCanceledException or OutOfMemoryException or AccessViolationException or ObjectDisposedException);

    internal static int Run<TBatch, TResult>(int count, Func<TBatch> recognizeBatch,
        Func<TBatch, int, TResult> read, Func<int, Exception, TResult> retry,
        Action<TResult> publish, Func<bool> stopped) where TBatch : class
    {
        if (stopped()) return 0;
        TBatch? batch = null;
        Exception? batchError = null;
        try { batch = recognizeBatch(); }
        catch (Exception error) when (Recoverable(error)) { batchError = error; }
        var retries = 0;
        for (var i = 0; i < count && !stopped(); i++)
        {
            TResult result;
            if (batchError is not null)
            {
                retries++;
                result = retry(i, batchError);
            }
            else
            {
                try { result = read(batch!, i); }
                catch (Exception error) when (Recoverable(error))
                {
                    if (stopped()) break;
                    retries++;
                    result = retry(i, error);
                }
            }
            if (!stopped()) publish(result);
        }
        return retries;
    }
}
