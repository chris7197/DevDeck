namespace chris7197.DevDeck.Core;

internal sealed record SqlObjectEditorContext(SqlObjectReference Reference, string? SolutionPath, bool IsSsms);

/// <summary>Read live editor selection/caret without changing the buffer, selection or clipboard.</summary>
internal sealed class SqlObjectEditorReader(IVisualStudioSolutionDiscovery visualStudio, VisualStudioComDispatcher dispatcher)
{
    public async Task<SqlObjectEditorContext> CaptureAsync(ForegroundWindowInfo? target, CancellationToken token)
    {
        if (target is null) throw new InvalidOperationException("No verified foreground IDE at key-down.");
        EditorWindowGuard.RequireForeground(target);
        string process = target.ProcessName;
        if (string.Equals(process, "ssms", StringComparison.OrdinalIgnoreCase))
        {
            return await DesktopAutomationWorker.RunAsync(ct =>
            {
                ct.ThrowIfCancellationRequested();
                EditorWindowGuard.RequireForeground(target);
                if (!SsmsDocumentService.TryCapture(target.WindowHandle, out var document, out string reason) || document is null)
                    throw new InvalidOperationException("Cannot read the focused SSMS query editor. " + reason);
                if (!document.TryGetSelectionAndCaret(out string selected, out int offset))
                    throw new InvalidOperationException("SSMS did not expose a single reliable selection/caret.");
                ct.ThrowIfCancellationRequested();
                EditorWindowGuard.RequireForeground(target);
                if (!document.StillFocused() || !document.IsCurrentText(document.Text) ||
                    !document.TryGetSelectionAndCaret(out string currentSelection, out int currentOffset) ||
                    !string.Equals(currentSelection, selected, StringComparison.Ordinal) || currentOffset != offset)
                    throw new InvalidOperationException("SSMS editor or selection changed. Retry.");
                return new SqlObjectEditorContext(Resolve(selected, document.Text, offset), null, true);
            }, token, TimeSpan.FromSeconds(10));
        }

        if (!string.Equals(process, "devenv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Focus a SQL editor in Visual Studio or SSMS first.");

        VisualStudioSolutionInstance? instance = await visualStudio.GetFocusedSolutionAsync(token);
        if (instance is null || instance.ProcessId != target.ProcessId)
            throw new InvalidOperationException("Focus the original Visual Studio solution first.");
        EditorWindowGuard.RequireForeground(target);

        return await dispatcher.InvokeAsync(() =>
        {
            SqlObjectEditorContext? result = null;
            bool found = VisualStudioRot.Visit((dte, pid, window, path) =>
            {
                if (pid != instance.ProcessId) return false;
                if (!PathHelper.SamePath(path, instance.SolutionPath))
                    throw new InvalidOperationException("Visual Studio solution changed. Retry.");
                EditorWindowGuard.RequireForeground(target);
                dynamic document = dte.ActiveDocument;
                if (document is null)
                    throw new InvalidOperationException("Open a text document in Visual Studio first.");
                dynamic selection = document.Selection;
                if (selection is null) throw new InvalidOperationException("No text editor selection is available.");
                string documentPath = (string)document.FullName;
                string selectedText = (string)selection.Text;
                int line = (int)selection.ActivePoint.Line;
                int column = (int)selection.ActivePoint.LineCharOffset;
                SqlObjectReference reference;
                if (!string.IsNullOrWhiteSpace(selectedText))
                {
                    // A selected SQL identifier works in C#, XML and other text documents too.
                    reference = Resolve(selectedText, "", -1);
                }
                else
                {
                    if (!((string)document.Name).EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Select a SQL object name, or place the caret in a .sql file.");
                    dynamic textDocument = document.Object("TextDocument");
                    string source = (string)textDocument.StartPoint.CreateEditPoint().GetText(textDocument.EndPoint);
                    int offset = SqlObjectReference.OffsetFromLineColumn(source,
                        line, column);
                    reference = Resolve("", source, offset);
                }
                token.ThrowIfCancellationRequested();
                EditorWindowGuard.RequireForeground(target);
                dynamic active = dte.ActiveDocument;
                if (active is null || !string.Equals((string)active.FullName, documentPath, StringComparison.OrdinalIgnoreCase) ||
                    (int)selection.ActivePoint.Line != line || (int)selection.ActivePoint.LineCharOffset != column ||
                    !string.Equals((string)selection.Text, selectedText, StringComparison.Ordinal))
                    throw new InvalidOperationException("Visual Studio document or selection changed while reading it.");
                result = new(reference, path, false);
                return true;
            }, instance.ProcessId);
            return found && result is not null ? result :
                throw new InvalidOperationException("The focused Visual Studio instance is unavailable.");
        }, cancellationToken: token);
    }

    private static SqlObjectReference Resolve(string selection, string text, int offset) =>
        (string.IsNullOrWhiteSpace(selection)
            ? SqlObjectReference.AtCaret(text, offset)
            : SqlObjectReference.FromSelection(selection))
        ?? throw new InvalidOperationException("Place the caret on an object name or select one complete name (schema.object). Cross-database/server names are not supported.");

}
