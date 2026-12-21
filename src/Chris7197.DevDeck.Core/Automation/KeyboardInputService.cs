using System.Runtime.InteropServices;

namespace chris7197.DevDeck.Core;

/// <summary>Single keyboard injection path. Success means Windows accepted the input, not that the app executed the command.</summary>
public static class KeyboardInputService
{
    private static readonly object Sync = new();
    private static readonly ushort[] Modifiers = [0x10, 0x11, 0x12, 0x5B, 0x5C];

    public static ushort[] ParseShortcut(string shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut)) throw new ArgumentException("Shortcut cannot be blank.");
        string[] parts = shortcut.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 4) throw new ArgumentException("Invalid shortcut length.");
        ushort[] keys = parts.Select(KeyCode).ToArray();
        if (keys.Distinct().Count() != keys.Length || Modifiers.Contains(keys[^1]) ||
            keys.Take(keys.Length - 1).Any(k => !Modifiers.Contains(k)))
            throw new ArgumentException("Use unique modifiers followed by one non-modifier key.");
        return keys;
    }

    public static void SendShortcut(ForegroundWindowInfo target, string shortcut, CancellationToken token = default,
        bool sameFocus = true, bool sameTitle = true)
    {
        ushort[] keys = ParseShortcut(shortcut);
        lock (Sync)
        {
            token.ThrowIfCancellationRequested();
            if (DesktopAutomationWorker.IsBusy && !DesktopAutomationWorker.IsWorkerThread)
                throw new InvalidOperationException("An earlier desktop automation call is still running. Wait before sending another shortcut.");
            // The desktop STA already owns the named transaction lease; direct
            // keyboard calls must acquire it too, including from another DevDeck host.
            using DesktopAutomationLease? lease = DesktopAutomationWorker.IsWorkerThread ? null : DesktopAutomationLease.Acquire();
            // Never release a physical key the user is holding, or send a different chord.
            if (Modifiers.Concat(keys).Distinct().Any(IsDown))
                throw new InvalidOperationException("Release held modifier/shortcut keys and try again. No keys were sent.");

            var inputs = new INPUT[keys.Length * 2];
            for (int i = 0; i < keys.Length; i++)
                inputs[i] = KeyboardInput(keys[i], keyUp: false);
            for (int i = 0; i < keys.Length; i++)
                inputs[keys.Length + i] = KeyboardInput(keys[keys.Length - 1 - i], keyUp: true);

            token.ThrowIfCancellationRequested();
            EditorWindowGuard.RequireForeground(target, sameFocus, sameTitle);
            token.ThrowIfCancellationRequested();
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            if (sent == inputs.Length) return;

            int error = Marshal.GetLastWin32Error();
            // A partial chord must never be replayed. Release only the injected keys
            // whose down events were accepted and whose up events were not accepted.
            int downs = Math.Min((int)sent, keys.Length);
            int ups = Math.Max(0, (int)sent - keys.Length);
            INPUT[] release = Enumerable.Range(0, Math.Max(0, downs - ups))
                .Select(i => KeyboardInput(keys[downs - ups - 1 - i], keyUp: true)).ToArray();
            if (release.Length != 0) _ = SendInput((uint)release.Length, release, Marshal.SizeOf<INPUT>());
            throw new InvalidOperationException($"Windows accepted {sent}/{inputs.Length} key events (Win32 error {error}). " +
                "Check focus, elevation and keyboard utilities. The command outcome may be unknown; inspect the application before retrying.");
        }
    }

    private static bool IsDown(ushort key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static ushort KeyCode(string token) => token.ToUpperInvariant() switch
    {
        "CTRL" => 0x11, "SHIFT" => 0x10, "ALT" => 0x12,
        "F5" => 0x74, "F12" => 0x7B,
        "A" => 0x41, "C" => 0x43, "V" => 0x56, "I" => 0x49,
        "N" => 0x4E, "M" => 0x4D, "R" => 0x52, "W" => 0x57,
        "RIGHT" => 0x27, "DOWN" => 0x28,
        _ => throw new ArgumentException($"Unsupported shortcut key '{token}'.")
    };

    private static INPUT KeyboardInput(ushort key, bool keyUp) => new()
    {
        Type = 1,
        Data = new INPUTUNION
        {
            Keyboard = new KEYBDINPUT
            {
                VirtualKey = key,
                Flags = (keyUp ? 2u : 0u) | (key is 0x27 or 0x28 ? 1u : 0u)
            }
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint Type; public INPUTUNION Data; }
    // Include all union members so INPUT has the correct 40/28-byte native layout.
    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public HARDWAREINPUT Hardware;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort VirtualKey, ScanCode; public uint Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int X, Y; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT { public uint Message; public ushort ParamL, ParamH; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, [In] INPUT[] inputs, int inputSize);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
