using System.Diagnostics;
using System.Globalization;
using System.Security;
using Microsoft.Win32;

namespace chris7197.DevDeck.Core;

public static class NotepadPlusPlusLauncher
{
    private const string ExecutableName = "notepad++.exe";

    public static string? FindExecutable(string? configuredPath)
    {
        // A configured override is authoritative: never silently run another installation.
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return ExistingExecutable(configuredPath);

        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + ExecutableName);
                    if (ExistingExecutable(key?.GetValue(null) as string) is string path)
                        return path;
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
                {
                    // Registry discovery is optional; continue with installed paths and PATH.
                }
            }
        }

        foreach (Environment.SpecialFolder folder in new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.LocalApplicationData
        })
        {
            string directory = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(directory)) continue;
            string installRoot = folder == Environment.SpecialFolder.LocalApplicationData
                ? Path.Combine(directory, "Programs") : directory;
            if (ExistingExecutable(Path.Combine(installRoot, "Notepad++", ExecutableName)) is string path)
                return path;
        }

        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            // Do not search relative PATH entries or the solution's working directory.
            if (!Path.IsPathFullyQualified(directory)) continue;
            if (ExistingExecutable(Path.Combine(directory, ExecutableName)) is string path)
                return path;
        }
        return null;
    }

    public static string MissingExecutableMessage(string? configuredPath) =>
        string.IsNullOrWhiteSpace(configuredPath)
            ? "Notepad++ was not found. Install it or set NotepadPlusPlusPath in settings.json."
            : "NotepadPlusPlusPath must point to an existing notepad++.exe using an absolute path. Check settings.json.";

    public static ProcessStartInfo CreateStartInfo(string executable, string targetPath, bool workspace,
        int? line = null, int? column = null)
    {
        if (ExistingExecutable(executable) is not string resolvedExecutable)
            throw new FileNotFoundException("Notepad++ executable is no longer available.", executable);
        if (!Path.IsPathFullyQualified(targetPath) ||
            !(workspace ? Directory.Exists(targetPath) : File.Exists(targetPath)))
            throw new FileNotFoundException("The selected Notepad++ target no longer exists.", targetPath);

        var info = new ProcessStartInfo(resolvedExecutable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(resolvedExecutable)!
        };
        if (workspace)
        {
            // Notepad++ ignores this switch when forwarding to an already-running
            // single-instance process. Start a clean, separate workspace window.
            info.ArgumentList.Add("-multiInst");
            info.ArgumentList.Add("-nosession");
            info.ArgumentList.Add("-openFoldersAsWorkspace");
        }
        else
        {
            if (line is > 0) info.ArgumentList.Add("-n" + line.Value.ToString(CultureInfo.InvariantCulture));
            if (column is > 0) info.ArgumentList.Add("-c" + column.Value.ToString(CultureInfo.InvariantCulture));
        }
        // ArgumentList handles spaces in folder/file names without manual quoting or a shell.
        info.ArgumentList.Add(Path.GetFullPath(targetPath));
        return info;
    }

    private static string? ExistingExecutable(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        string path = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path))
            return null;
        return Path.GetFullPath(path);
    }
}
