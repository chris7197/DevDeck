using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace chris7197.DevDeck.Core;

/// <summary>Sequence-checked clipboard reads and writes. Call synchronous operations from the desktop STA only.</summary>
internal static class ClipboardAutomation
{
    public static Task<string> ReadTextAsync(CancellationToken token = default) =>
        DesktopAutomationWorker.RunAsync(ct => ReadText(ct).Text, token);

    public static (string Text, uint Sequence) ReadText(CancellationToken token)
    {
        for (int i = 0; i < 5; i++)
        {
            token.ThrowIfCancellationRequested();
            uint before = Sequence;
            try
            {
                string value = Clipboard.ContainsText() ? Clipboard.GetText(TextDataFormat.UnicodeText) : "";
                if (before != 0 && before == Sequence) return (value, before);
            }
            catch (ExternalException) { }
            Thread.Sleep(60);
        }
        throw new InvalidOperationException("The clipboard is busy or changing. Copy again and retry.");
    }

    public static ClipboardSnapshot Capture(CancellationToken token)
    {
        for (int i = 0; i < 5; i++)
        {
            token.ThrowIfCancellationRequested();
            uint before = Sequence;
            try
            {
                IDataObject? original = Clipboard.GetDataObject();
                if (before != 0 && before == Sequence) return new(original, before);
            }
            catch (ExternalException) { }
            Thread.Sleep(60);
        }
        throw new InvalidOperationException("Could not preserve the current clipboard. Nothing was overwritten.");
    }

    public static uint ReplaceText(string text, uint expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireUnchanged(expected);
        Clipboard.SetText(text, TextDataFormat.UnicodeText);
        uint written = Sequence;
        // OLE may flush ownership to Windows, so verify the actual text and its
        // sequence rather than assuming GetClipboardOwner always returns our process.
        var verified = ReadText(token);
        if (written == 0 || verified.Sequence != written || !string.Equals(verified.Text, text, StringComparison.Ordinal))
            throw new InvalidOperationException("The clipboard changed while DevDeck was writing it. No paste was attempted.");
        return written;
    }

    public static void RequireUnchanged(uint expected)
    {
        if (expected == 0 || Sequence != expected)
            throw new InvalidOperationException("The clipboard changed during automation. No further input was sent.");
    }

    public static void TryRestore(ClipboardSnapshot snapshot, uint lastOwnedSequence)
    {
        if (lastOwnedSequence == 0 || Sequence != lastOwnedSequence) return;
        try
        {
            if (snapshot.Data is not null) Clipboard.SetDataObject(snapshot.Data, true);
            else Clipboard.Clear();
        }
        catch (ExternalException) { /* Best effort; another process can lock the clipboard. */ }
    }

    public static uint Sequence => GetClipboardSequenceNumber();
    public static uint OwnerProcessId
    {
        get
        {
            IntPtr owner = GetClipboardOwner();
            if (owner == IntPtr.Zero) return 0;
            GetWindowThreadProcessId(owner, out uint pid);
            return pid;
        }
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}

internal sealed record ClipboardSnapshot(IDataObject? Data, uint Sequence);
