namespace chris7197.DevDeck.Core;

/// <summary>Use the actual press-time window for actions that rely on focus; never the profile's cached window.</summary>
public static class EditorWindowGuard
{
    public static ForegroundWindowInfo? InvocationWindow(DevDeckOperationContext context) =>
        context.ForegroundCaptured ? context.ForegroundWindow : new WindowsForegroundWindowReader().Read();

    // Pure comparison used by the offline reliability tests. Missing identity fails closed.
    public static bool SameTarget(ForegroundWindowInfo? expected, ForegroundWindowInfo? current,
        bool sameFocus = true, bool sameTitle = true)
    {
        if (expected is null || current is null || expected.WindowHandle == IntPtr.Zero || expected.ProcessId == 0 ||
            current.WindowHandle != expected.WindowHandle || current.ProcessId != expected.ProcessId ||
            current.ThreadId != expected.ThreadId ||
            !current.ProcessName.Equals(expected.ProcessName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (expected.ProcessStartTicks != 0 && current.ProcessStartTicks != expected.ProcessStartTicks)
            return false;
        if (sameFocus && (expected.FocusHandle == IntPtr.Zero || current.FocusHandle != expected.FocusHandle))
            return false;
        if (sameTitle && !string.Equals(expected.Title, current.Title, StringComparison.Ordinal))
            return false;

        return !current.IsMenuOrMoveActive;
    }

    public static bool StillForeground(ForegroundWindowInfo? expected, bool sameFocus = true, bool sameTitle = true) =>
        SameTarget(expected, new WindowsForegroundWindowReader().Read(), sameFocus, sameTitle);

    public static void RequireForeground(ForegroundWindowInfo? expected, bool sameFocus = true, bool sameTitle = true)
    {
        if (!StillForeground(expected, sameFocus, sameTitle))
            throw new InvalidOperationException("The intended window, focused control or document changed (or focus could not be verified). No further input was sent. Refocus the editor and retry.");
    }

    /// <summary>Only the process and handles are logged; titles may contain document names or query text.</summary>
    public static string Describe(ForegroundWindowInfo? window) => window is null ? "unavailable" :
        $"{window.ProcessName} pid={window.ProcessId} hwnd=0x{window.WindowHandle.ToInt64():X} focus=0x{window.FocusHandle.ToInt64():X}";
}
