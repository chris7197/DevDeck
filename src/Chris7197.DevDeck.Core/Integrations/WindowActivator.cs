using System.Runtime.InteropServices;

namespace chris7197.DevDeck.Core;

public static class WindowActivator
{
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();

    public static bool Activate(IntPtr hwnd) => Activate(hwnd, null);

    public static bool Activate(IntPtr hwnd, string? expectedProcessName)
    {
        var windowReader = new WindowsForegroundWindowReader();
        ForegroundWindowInfo? target = windowReader.ReadWindow(hwnd);
        if (target is null || (expectedProcessName is not null &&
            !target.ProcessName.Equals(expectedProcessName, StringComparison.OrdinalIgnoreCase))) return false;
        // Do not un-maximise an already visible/maximised Visual Studio window.
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
        if (!EditorWindowGuard.SameTarget(target, windowReader.ReadWindow(hwnd), false, false))
            return false;
        SetForegroundWindow(hwnd);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (EditorWindowGuard.StillForeground(target, sameFocus: false, sameTitle: false)) return true;
            Thread.Sleep(40);
        }
        // Foreground restrictions are intentional. Never work around them using
        // Alt-key injection, AttachThreadInput, or repeated forced activation.
        return false;
    }

    public static bool IsForegroundProcess(string processName) =>
        string.Equals(new WindowsForegroundWindowReader().Read()?.ProcessName, processName, StringComparison.OrdinalIgnoreCase);

    // Retain the existing public helpers for callers; all input now uses the shared path.
    public static void FocusChatShortcut() => SendToCode("CTRL+ALT+I");
    public static void FocusChatInputShortcut() => SendToCode("CTRL+DOWN");

    private static void SendToCode(string shortcut)
    {
        ForegroundWindowInfo? window = new WindowsForegroundWindowReader().Read();
        if (window is null || !window.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("VS Code is not foreground. No keys were sent.");
        KeyboardInputService.SendShortcut(window, shortcut);
    }
}
