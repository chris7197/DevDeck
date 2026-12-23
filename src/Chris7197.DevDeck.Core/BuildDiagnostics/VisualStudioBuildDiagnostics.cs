using System.Security.Cryptography;
using System.Text;

namespace chris7197.DevDeck.Core;

public enum BuildDiagnosticMode { First, Next, Show, Copy }
public sealed record BuildDiagnosticsResult(string Solution, BuildOutputAnalysis Analysis, string? NavigationMessage);

/// <summary>COM objects stay on the shared STA. First/next selection is scoped to the actual VS process and output.</summary>
public sealed class VisualStudioBuildDiagnostics(VisualStudioComDispatcher dispatcher)
{
    private const string OutputWindow = "{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}";
    private const string BuildPane = "{1BD8A850-02D1-11D1-BEE7-00A0C913D1F8}";
    private const int BuildInProgress = 2;
    private readonly Dictionary<uint, (long StartTicks, string Solution, string Hash, int Index)> _positions = new();

    public Task<BuildDiagnosticsResult> ReadAsync(ForegroundWindowInfo? target, BuildDiagnosticMode mode, CancellationToken token)
    {
        if (target is null || !target.ProcessName.Equals("devenv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Focus Visual Studio and press the build diagnostics key again.");
        bool navigate = mode is BuildDiagnosticMode.First or BuildDiagnosticMode.Next;
        return dispatcher.InvokeAsync(() =>
        {
            BuildDiagnosticsResult? result = null;
            bool found = VisualStudioRot.Visit((dte, pid, hwnd, solution) =>
            {
                if (pid != target.ProcessId) return false;
                EditorWindowGuard.RequireForeground(target, sameFocus: false, sameTitle: true);
                RequireFinished(dte);
                dynamic window = dte.Windows.Item(OutputWindow);
                dynamic panes = window.Object.OutputWindowPanes;
                dynamic? pane = null;
                foreach (object candidate in panes)
                {
                    dynamic p = candidate;
                    if (Guid.TryParse((string)p.Guid, out Guid paneId) && paneId == Guid.Parse(BuildPane))
                    {
                        pane = p;
                        break;
                    }
                    if (string.Equals((string)p.Name, "Build", StringComparison.OrdinalIgnoreCase))
                        pane = p;
                }
                if (pane is null) throw new InvalidOperationException("Visual Studio has no Build Output pane. Run a build first.");
                dynamic doc = pane.TextDocument;
                string output = ReadText(doc);
                RequireFinished(dte);
                EditorWindowGuard.RequireForeground(target, sameFocus: false, sameTitle: true);
                BuildOutputAnalysis analysis = BuildOutputParser.Parse(output);
                string? message = null;
                if (navigate && analysis.Errors.Count > 0)
                {
                    string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(output)));
                    int index = 0;
                    if (mode == BuildDiagnosticMode.Next && _positions.TryGetValue(pid, out var previous) &&
                        previous.StartTicks == target.ProcessStartTicks && PathHelper.SamePath(previous.Solution, solution) &&
                        previous.Hash == hash)
                        index = (previous.Index + 1) % analysis.Errors.Count;

                    // A new build or focus change must not navigate using stale output offsets.
                    RequireFinished(dte);
                    if (!string.Equals(ReadText(doc), output, StringComparison.Ordinal))
                        throw new InvalidOperationException("Build output changed while reading. Retry.");
                    RequireFinished(dte);
                    EditorWindowGuard.RequireForeground(target, sameFocus: false, sameTitle: true);
                    token.ThrowIfCancellationRequested();
                    VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                    BuildDiagnostic error = analysis.Errors[index];
                    try
                    {
                        if (error.SourcePath is { } path && error.SourceLine is int line && File.Exists(path))
                        {
                            dynamic sourceWindow = dte.ItemOperations.OpenFile(path);
                            VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                            dynamic source = sourceWindow.Document;
                            if (source is null || !PathHelper.SamePath((string)source.FullName, path))
                                throw new InvalidOperationException("Visual Studio did not open the expected source file.");
                            dynamic selection = source.Selection;
                            // Column reported by a tool may no longer exist in an edited file.
                            VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                            selection.MoveToLineAndOffset(line, 1, false);
                            if ((int)selection.ActivePoint.Line != line)
                                throw new InvalidOperationException("The reported source line is no longer available.");
                            message = $"Opened source for build error {index + 1} of {analysis.Errors.Count}.";
                        }
                        else
                        {
                            window.Activate();
                            VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                            pane.Activate();
                            VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                            dynamic selection = doc.Selection;
                            VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                            selection.MoveToLineAndOffset(error.OutputLine, 1, false);
                            if ((int)selection.ActivePoint.Line != error.OutputLine)
                                throw new InvalidOperationException("The reported Output line is no longer available.");
                            message = $"Opened Build Output for error {index + 1} of {analysis.Errors.Count}.";
                        }
                    }
                    catch (Exception ex) when (ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or
                        System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
                    {
                        // Some VS editors/panes do not expose a usable selection. Do not retry a
                        // potentially partially completed COM command. Return a searchable report instead.
                        VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                        token.ThrowIfCancellationRequested();
                        message = null;
                    }
                    VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                    if (_positions.Count >= 64 && !_positions.ContainsKey(pid)) _positions.Clear();
                    _positions[pid] = (target.ProcessStartTicks, solution, hash, index);
                }
                result = new(solution, analysis, message);
                return true;
            }, target.ProcessId);
            return found && result is not null ? result :
                throw new InvalidOperationException("The original Visual Studio instance is no longer available.");
        }, mayModifyVisualStudio: navigate, cancellationToken: token);
    }

    private static string ReadText(dynamic document) =>
        (string)document.StartPoint.CreateEditPoint().GetText(document.EndPoint);

    private static void RequireFinished(dynamic dte)
    {
        if ((int)dte.Solution.SolutionBuild.BuildState == BuildInProgress)
            throw new InvalidOperationException("Wait for the current Visual Studio build to finish, then retry.");
    }
}
