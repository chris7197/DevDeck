using System.Diagnostics;

namespace chris7197.DevDeck.Core;

public enum NotepadPlusPlusTarget { Project, Solution, File, Folder, ProjectFile }

/// <summary>Open an exact Visual Studio target on disk, without saving or modifying VS documents.</summary>
public sealed class OpenInNotepadPlusPlusOperation(
    DeckSettings settings, VisualStudioDocumentService documents, NotepadPlusPlusTarget target) : IDevDeckOperation
{
    // Keep the original workspace UUID so existing controller assignments continue working.
    public const string ProjectActionId = "com.chris7197.devdeck.openprojectnotepadpp";
    public const string ProjectFileActionId = "com.chris7197.devdeck.openprojectfilenotepadpp";
    public const string SolutionActionId = "com.chris7197.devdeck.opensolutionnotepadpp";
    public const string FileActionId = "com.chris7197.devdeck.openfilenotepadpp";
    public const string FolderActionId = "com.chris7197.devdeck.openfoldernotepadpp";

    public string Name => target switch
    {
        NotepadPlusPlusTarget.Project => "Open Project Workspace in Notepad++",
        NotepadPlusPlusTarget.ProjectFile => "Open Project File in Notepad++",
        _ => $"Open {target} in Notepad++"
    };
    public string PluginActionId => target switch
    {
        NotepadPlusPlusTarget.Project => ProjectActionId,
        NotepadPlusPlusTarget.ProjectFile => ProjectFileActionId,
        NotepadPlusPlusTarget.Solution => SolutionActionId,
        NotepadPlusPlusTarget.File => FileActionId,
        NotepadPlusPlusTarget.Folder => FolderActionId,
        _ => throw new ArgumentOutOfRangeException(nameof(target))
    };
    public string? IconName => DevDeckIcons.NotepadPlusPlus;
    public IReadOnlyList<string> CliCommands => [];
    public string CliUsage => "";
    public bool RequiresSolutionContext => true;
    public bool TryParseCliArguments(IReadOnlyList<string> args, out string? cliTarget)
    {
        cliTarget = null;
        return false;
    }

    public Task<DevDeckButtonState> GetStateAsync(DeveloperContext? context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string title = target switch
        {
            NotepadPlusPlusTarget.Project => "Project WS\nN++",
            NotepadPlusPlusTarget.ProjectFile => "Project File\nN++",
            _ => $"{target}\nN++"
        };
        if (string.IsNullOrWhiteSpace(context?.SolutionPath) || !File.Exists(context.SolutionPath))
            return Task.FromResult(new DevDeckButtonState(title, "Focus VS", DeckStatus.Unavailable,
                "Open a saved Visual Studio solution first.", IconName));
        if (NotepadPlusPlusLauncher.FindExecutable(settings.NotepadPlusPlusPath) is null)
            return Task.FromResult(new DevDeckButtonState(title, "Not found", DeckStatus.Unavailable,
                NotepadPlusPlusLauncher.MissingExecutableMessage(settings.NotepadPlusPlusPath), IconName));

        // Follow the existing VS Code/CSharpier status convention: solution-level status only.
        // Resolve the exact active document on press rather than adding COM polling for each key.
        string description = target switch
        {
            NotepadPlusPlusTarget.Project => "Open the active document's containing project folder as a Notepad++ workspace.",
            NotepadPlusPlusTarget.ProjectFile => "Open the active document's actual containing project file (e.g. .csproj) in Notepad++.",
            NotepadPlusPlusTarget.Solution => "Open the solution folder as a Notepad++ workspace.",
            NotepadPlusPlusTarget.File => "Open the active file on disk in Notepad++ at its current cursor position.",
            _ => "Open the directory containing the active file as a Notepad++ workspace."
        };
        return Task.FromResult(new DevDeckButtonState(title, context.SolutionName ?? "Ready",
            DeckStatus.Neutral, description + " Unsaved Visual Studio edits are not copied to Notepad++.", IconName));
    }

    public async Task<DevDeckOperationResult> ExecuteAsync(DevDeckOperationContext context)
    {
        string solution = context.Developer.RequireSolutionPath();
        if (!File.Exists(solution))
            return new(false, "The selected Visual Studio solution no longer exists.");
        string? executable = NotepadPlusPlusLauncher.FindExecutable(settings.NotepadPlusPlusPath);
        if (executable is null)
            return new(false, NotepadPlusPlusLauncher.MissingExecutableMessage(settings.NotepadPlusPlusPath));

        string path;
        VisualStudioActiveDocument? active = null;
        if (target == NotepadPlusPlusTarget.Solution)
        {
            path = Path.GetDirectoryName(solution)!;
        }
        else
        {
            uint pid = context.Developer.VisualStudioProcessId ?? throw new InvalidOperationException(
                "Select a running Visual Studio window with the required document open.");
            if (target is NotepadPlusPlusTarget.Project or NotepadPlusPlusTarget.ProjectFile)
            {
                VisualStudioActiveProject? project = await documents.GetActiveProjectAsync(pid, solution, context.CancellationToken);
                if (project is null)
                    return new(false, "Open a disk-backed file belonging to a loaded Visual Studio project first.");
                path = target == NotepadPlusPlusTarget.ProjectFile ? project.ProjectFilePath : project.ProjectDirectory;
            }
            else
            {
                active = await documents.GetActiveDocumentAsync(pid, solution, context.CancellationToken);
                if (active is null)
                    return new(false, "Open an existing file in the selected Visual Studio window first.");
                path = target == NotepadPlusPlusTarget.File ? active.FilePath : Path.GetDirectoryName(active.FilePath)!;
            }
        }

        await context.ProgressAsync("Opening...");
        bool workspace = target is NotepadPlusPlusTarget.Project or NotepadPlusPlusTarget.Solution or NotepadPlusPlusTarget.Folder;
        var info = NotepadPlusPlusLauncher.CreateStartInfo(executable, path, workspace, active?.Line, active?.Column);
        context.CancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Notepad++.");
        string notice = !workspace && active is { IsSaved: false }
            ? " Unsaved Visual Studio edits will not be present in Notepad++." : "";
        return new(true, $"Requested Notepad++ {(workspace ? "workspace" : "file")} for '{path}'.{notice}");
    }
}
