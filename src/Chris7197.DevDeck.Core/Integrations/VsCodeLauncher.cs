using System.Diagnostics;
using System.Runtime.InteropServices;

namespace chris7197.DevDeck.Core;

public static class VsCodeLauncher
{
    public static string? FindCli()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string path in new[]
        {
            Path.Combine(local, "Programs", "Microsoft VS Code", "bin", "code.cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "bin", "code.cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft VS Code", "bin", "code.cmd")
        }) if (File.Exists(path)) return path;
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            string candidate = Path.Combine(directory.Trim('"'), "code.cmd");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static async Task<bool> TryFocusChatAsync(string folder, CancellationToken cancellationToken)
    {
        // Wait for VS Code to become foreground. Never inject shortcuts into an unrelated app.
        for (int attempt = 0; attempt < 35; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ForegroundWindowInfo? target = new WindowsForegroundWindowReader().Read();
            if (target is not null && target.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    KeyboardInputService.SendShortcut(target, "CTRL+ALT+I", cancellationToken);
                    await Task.Delay(300, cancellationToken);
                    // Opening chat can change the focused control. Its window and process
                    // must still be the same; capture the new actual focus for the next chord.
                    ForegroundWindowInfo? current = new WindowsForegroundWindowReader().Read();
                    if (current is null || !EditorWindowGuard.SameTarget(target, current, sameFocus: false, sameTitle: false))
                        return false;
                    KeyboardInputService.SendShortcut(current, "CTRL+DOWN", cancellationToken);
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }
            // A newly opened window may take a few seconds before it is ready.
            await Task.Delay(200, cancellationToken);
        }
        return false;
    }
}
