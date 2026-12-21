namespace chris7197.DevDeck.Core;

/// <summary>Entire desktop input/clipboard transaction is exclusive across DevDeck hosts
/// in the same Windows session. Acquire/release on the same native thread.</summary>
internal sealed class DesktopAutomationLease : IDisposable
{
    private readonly Mutex _mutex;
    private bool _disposed;

    private DesktopAutomationLease(Mutex mutex) => _mutex = mutex;

    public static DesktopAutomationLease Acquire()
    {
        var mutex = new Mutex(false, @"Local\chris7197.DevDeck.DesktopAutomation");
        try
        {
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new InvalidOperationException("Another DevDeck host is using desktop automation. Try again shortly.");
            return new DesktopAutomationLease(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _mutex.ReleaseMutex(); }
        finally { _mutex.Dispose(); }
    }
}
