namespace chris7197.DevDeck.Core;

/// <summary>
/// One active STA desktop/clipboard/UIA request per host. A hung UIA provider cannot
/// be killed in-process. On timeout signal cancellation and retain the reservation
/// until the original callback really exits; never start replacement STA workers.
/// </summary>
public static class DesktopAutomationWorker
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _busy;
    [ThreadStatic] private static bool _workerThread;

    public static bool IsBusy => Volatile.Read(ref _busy) != 0;
    internal static bool IsWorkerThread => _workerThread;

    public static async Task<T> RunAsync<T>(Func<CancellationToken, T> callback, CancellationToken token = default,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        token.ThrowIfCancellationRequested();
        TimeSpan deadline = timeout ?? TimeSpan.FromSeconds(12);
        if (deadline <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (!Gate.Wait(0))
            throw new InvalidOperationException("Desktop automation is busy or waiting for an earlier call to finish. Try again shortly.");
        Volatile.Write(ref _busy, 1);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken workerToken = cancellation.Token;
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var thread = new Thread(() =>
            {
                _workerThread = true;
                T value = default!;
                Exception? failure = null;
                try
                {
                    workerToken.ThrowIfCancellationRequested();
                    using var lease = DesktopAutomationLease.Acquire();
                    workerToken.ThrowIfCancellationRequested();
                    value = callback(workerToken);
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    _workerThread = false;
                    Volatile.Write(ref _busy, 0);
                    Gate.Release();
                }
                // Release before publishing completion, so a follow-up request is
                // not spuriously rejected just after a successful operation.
                if (failure is OperationCanceledException && workerToken.IsCancellationRequested)
                    result.TrySetCanceled(workerToken);
                else if (failure is not null) result.TrySetException(failure);
                else result.TrySetResult(value);
            }) { IsBackground = true, Name = "DevDeck desktop automation STA" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch
        {
            Volatile.Write(ref _busy, 0);
            Gate.Release();
            throw;
        }

        try { return await result.Task.WaitAsync(deadline, token).ConfigureAwait(false); }
        catch (TimeoutException) when (!result.Task.IsCompleted)
        {
            cancellation.Cancel();
            // Observe a late fault; it must not become an unobserved task exception.
            _ = result.Task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new TimeoutException("Desktop automation timed out. The original call may still be running; " +
                "inspect the editor/clipboard before retrying. DevDeck will resume when that call returns.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cancellation.Cancel();
            _ = result.Task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }
}
