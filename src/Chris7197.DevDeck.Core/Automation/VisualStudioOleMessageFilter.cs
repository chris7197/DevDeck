using System.Runtime.InteropServices;

namespace chris7197.DevDeck.Core;

/// <summary>Retries only COM's explicit SERVERCALL_RETRYLATER, never an entire modifying action.
/// Registered on the owning STA and restored at thread exit.</summary>
[ComVisible(true)]
internal sealed class VisualStudioOleMessageFilter : IOleMessageFilter, IDisposable
{
    private const int RetryLater = 2;
    private readonly bool _initialized;
    private readonly bool _registered;
    private readonly IOleMessageFilter? _previous;
    private Func<bool>? _canRetry;

    public VisualStudioOleMessageFilter()
    {
        // Match CoInitializeEx's reference count even if .NET initialized the STA already.
        int initialization = CoInitializeEx(IntPtr.Zero, 2); // COINIT_APARTMENTTHREADED
        _initialized = initialization >= 0;
        if (!_initialized) return; // Existing dispatcher retry/timeout behavior remains.
        try
        {
            _registered = CoRegisterMessageFilter(this, out IOleMessageFilter? previous) >= 0;
            _previous = previous;
        }
        catch
        {
            CoUninitialize();
            throw;
        }
    }

    public void Begin(Func<bool> canRetry) => _canRetry = canRetry;
    public void End() => _canRetry = null;

    public int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo) => 0;
    public int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType) =>
        rejectType == RetryLater && (uint)tickCount < 1500 && _canRetry?.Invoke() == true ? 150 : -1;

    // PENDINGMSG_WAITDEFPROCESS: let COM perform its normal STA message handling.
    public int MessagePending(IntPtr callee, int tickCount, int pendingType) => 2;

    public void Dispose()
    {
        try { if (_registered) _ = CoRegisterMessageFilter(_previous, out _); }
        finally { if (_initialized) CoUninitialize(); }
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoRegisterMessageFilter(IOleMessageFilter? newFilter, out IOleMessageFilter? oldFilter);
}

[ComImport]
[ComVisible(true)]
[Guid("00000016-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOleMessageFilter
{
    [PreserveSig] int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo);
    [PreserveSig] int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType);
    [PreserveSig] int MessagePending(IntPtr callee, int tickCount, int pendingType);
}
