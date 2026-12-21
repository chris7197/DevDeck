using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace chris7197.DevDeck.Core;

/// <summary>One formatter across SSMS, Visual Studio and the clipboard. Never edit an unverified target.</summary>
public sealed class FormatSqlOperation(
    IForegroundWindowReader foreground,
    IVisualStudioSolutionDiscovery visualStudio,
    VisualStudioComDispatcher dispatcher,
    chris7197SqlFormatter formatter,
    DeckSettings settings,
    DeckLog log) : IDevDeckOperation
{
    public const string ActionId = "com.chris7197.devdeck.sql.format";
    public string Name => "Format SQL";
    public string PluginActionId => ActionId;
    public string? IconName => DevDeckIcons.FormatSql;
    public IReadOnlyList<string> CliCommands => [];
    public string CliUsage => "";
    public bool RequiresSolutionContext => false;
    public bool TryParseCliArguments(IReadOnlyList<string> args, out string? target)
    {
        target = null;
        return false;
    }

    public Task<DevDeckButtonState> GetStateAsync(DeveloperContext? context, CancellationToken cancellationToken = default)
    {
        string app = AppName(foreground.Read()) switch
        {
            "devenv" => "Visual Studio",
            "ssms" => "SSMS editor",
            _ => "Clipboard"
        };
        return Task.FromResult(new DevDeckButtonState("Format SQL", app, DeckStatus.Neutral,
            "SSMS: verified whole-buffer formatting (clipboard output if selection cannot be verified). " +
            "VS: selection or whole .sql document. Elsewhere: clipboard only. Invalid SQL is never replaced.", IconName: IconName));
    }

    public async Task<DevDeckOperationResult> ExecuteAsync(DevDeckOperationContext context)
    {
        bool stripDbo = context.ActionSettings?.SqlRemoveDboPrefixes ?? settings.SqlFormatting.RemoveDboPrefixes;
        ForegroundWindowInfo? target = EditorWindowGuard.InvocationWindow(context);
        if (target is null && context.ForegroundCaptured)
            return new(false, "Could not identify the foreground window at key-down. Retry.");
        try
        {
            log.WriteTrace("Format SQL target: " + EditorWindowGuard.Describe(target));
            switch (AppName(target))
            {
                case "devenv":
                    return await FormatVisualStudioAsync(context, target!, stripDbo);
                case "ssms":
                    return await SsmsSqlEditorFormatter.FormatAsync(target!, formatter, stripDbo, log, context.CancellationToken);
                default:
                    // Explicit clipboard mode: do not redirect to an IDE if focus changes.
                    return await FormatClipboardAsync(stripDbo, context.CancellationToken);
            }
        }
        catch (SqlFormattingException ex) { return new(false, ex.Message); }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException or ExternalException or
            InvalidOperationException or TimeoutException)
        { return new(false, $"Editor automation failed: {ex.Message}"); }
    }

    private static string AppName(ForegroundWindowInfo? window) =>
        window?.ProcessName.ToLowerInvariant() switch
        {
            "devenv" or "devenv.exe" => "devenv",
            "ssms" or "ssms.exe" => "ssms",
            _ => "clipboard"
        };

    private async Task<DevDeckOperationResult> FormatVisualStudioAsync(
        DevDeckOperationContext context, ForegroundWindowInfo target, bool stripDbo)
    {
        CancellationToken token = context.CancellationToken;
        EditorWindowGuard.RequireForeground(target);
        VisualStudioSolutionInstance? selected = await visualStudio.GetFocusedSolutionAsync(token);
        if (selected is null || selected.ProcessId != target.ProcessId)
            return new(false, "Select an open Visual Studio solution containing a SQL document.");
        EditorWindowGuard.RequireForeground(target);

        return await dispatcher.InvokeAsync(() =>
        {
            DevDeckOperationResult? result = null;
            bool found = VisualStudioRot.Visit((dte, pid, hwnd, path) =>
            {
                if (pid != selected.ProcessId) return false;
                if (!PathHelper.SamePath(path, selected.SolutionPath) || !VisualStudioRot.IsValidWindow(hwnd))
                    throw new InvalidOperationException("Visual Studio changed solutions. No SQL was replaced.");
                EditorWindowGuard.RequireForeground(target);
                dynamic document = dte.ActiveDocument;
                if (document is null ||
                    !((string)document.Name).EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                {
                    result = new(false, "Open an editable .sql document in Visual Studio first.");
                    return true;
                }
                string documentPath = (string)document.FullName;
                dynamic selection = document.Selection;
                if (selection is null)
                {
                    result = new(false, "The active Visual Studio document is not a text editor.");
                    return true;
                }

                // Read without SelectAll first, so a long format/validation cannot
                // leave a user with the entire document selected or edit a changed range.
                bool wholeDocument = (bool)selection.IsEmpty;
                int line = (int)selection.ActivePoint.Line;
                int column = (int)selection.ActivePoint.LineCharOffset;
                int anchorLine = (int)selection.AnchorPoint.Line;
                int anchorColumn = (int)selection.AnchorPoint.LineCharOffset;
                string source = wholeDocument ? ReadDocument((object)document) : (string)selection.Text;
                string updated = formatter.Format(source, stripDbo);
                if (string.Equals(source, updated, StringComparison.Ordinal))
                {
                    result = new(true, "SQL is already formatted.");
                    return true;
                }

                void RequireUnchanged()
                {
                    token.ThrowIfCancellationRequested();
                    VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                    EditorWindowGuard.RequireForeground(target);
                    dynamic active = dte.ActiveDocument;
                    if (active is null || !string.Equals((string)active.FullName, documentPath, StringComparison.OrdinalIgnoreCase) ||
                        (bool)selection.IsEmpty != wholeDocument ||
                        (int)selection.ActivePoint.Line != line || (int)selection.ActivePoint.LineCharOffset != column ||
                        (int)selection.AnchorPoint.Line != anchorLine || (int)selection.AnchorPoint.LineCharOffset != anchorColumn ||
                        !string.Equals(wholeDocument ? ReadDocument((object)document) : (string)selection.Text, source, StringComparison.Ordinal))
                        throw new InvalidOperationException("The Visual Studio document or selection changed while formatting. Nothing was replaced.");
                    EditorWindowGuard.RequireForeground(target);
                    VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                }

                bool undoOpened = false, selectedAll = false, inserted = false;
                try
                {
                    RequireUnchanged();
                    if (!(bool)dte.UndoContext.IsOpen)
                    {
                        dte.UndoContext.Open("Format SQL");
                        undoOpened = true;
                    }
                    RequireUnchanged();
                    if (wholeDocument)
                    {
                        selection.SelectAll();
                        selectedAll = true;
                        if (!string.Equals((string)selection.Text, source, StringComparison.Ordinal))
                            throw new InvalidOperationException("Visual Studio did not select the original document. No SQL was replaced.");
                    }
                    dynamic currentDocument = dte.ActiveDocument;
                    if (currentDocument is null ||
                        !string.Equals((string)currentDocument.FullName, documentPath, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals((string)selection.Text, source, StringComparison.Ordinal))
                        throw new InvalidOperationException("The active document or selection changed before replacement.");
                    EditorWindowGuard.RequireForeground(target);
                    token.ThrowIfCancellationRequested();
                    VisualStudioComDispatcher.ThrowIfRequestAbandoned();
                    selection.Insert(updated, 0);
                    inserted = true;
                    result = new(true, "Formatted active SQL in Visual Studio. Ctrl+Z undoes the edit.");
                    return true;
                }
                finally
                {
                    // Restore the caret only if we still own the exact full selection.
                    if (selectedAll && !inserted && EditorWindowGuard.StillForeground(target))
                    {
                        try
                        {
                            if (string.Equals((string)selection.Text, source, StringComparison.Ordinal))
                                selection.MoveToLineAndOffset(line, column, false);
                        }
                        catch (Exception) { }
                    }
                    if (undoOpened) dte.UndoContext.Close();
                }
            }, selected.ProcessId);
            return found ? result ?? new(false, "Unable to access the SQL editor.") :
                new(false, "Visual Studio closed before the SQL could be formatted.");
        }, mayModifyVisualStudio: true, cancellationToken: token);
    }

    private static string ReadDocument(dynamic document)
    {
        dynamic textDocument = document.Object("TextDocument");
        return (string)textDocument.StartPoint.CreateEditPoint().GetText(textDocument.EndPoint);
    }

    private Task<DevDeckOperationResult> FormatClipboardAsync(bool stripDbo, CancellationToken token) =>
        DesktopAutomationWorker.RunAsync(ct =>
        {
            var source = ClipboardAutomation.ReadText(ct);
            string updated = formatter.Format(source.Text, stripDbo);
            if (string.Equals(source.Text, updated, StringComparison.Ordinal))
                return new DevDeckOperationResult(true, "Clipboard SQL is already formatted.");
            ClipboardAutomation.ReplaceText(updated, source.Sequence, ct);
            return new DevDeckOperationResult(true, "Formatted SQL copied to clipboard. Paste it where needed.");
        }, token, TimeSpan.FromSeconds(20));
}

/// <summary>SSMS UI Automation first. Never infer a complete SQL selection from a clipboard copy alone.</summary>
internal static class SsmsSqlEditorFormatter
{
    public static Task<DevDeckOperationResult> FormatAsync(ForegroundWindowInfo target, chris7197SqlFormatter formatter,
        bool stripDbo, DeckLog log, CancellationToken token) =>
        DesktopAutomationWorker.RunAsync(ct => Format(target, formatter, stripDbo, log, ct), token, TimeSpan.FromSeconds(20));

    private static DevDeckOperationResult Format(ForegroundWindowInfo target, chris7197SqlFormatter formatter,
        bool stripDbo, DeckLog log, CancellationToken token)
    {
        EditorWindowGuard.RequireForeground(target);
        if (!SsmsDocumentService.TryCapture(target.WindowHandle, out SsmsDocumentSnapshot? document, out _)
            || document is null)
        {
            log.WriteWarning("SSMS SQL: active editor/TextPattern could not be verified.");
            return new(false, "SSMS could not expose a verifiable SQL query buffer. Select/copy SQL manually, " +
                "focus a non-IDE window, then press Format SQL to format the clipboard. No keys were sent.");
        }
        log.WriteTrace("SSMS SQL: UIA buffer captured for " + EditorWindowGuard.Describe(target));
        if (string.IsNullOrWhiteSpace(document.Text)) return new(false, "The SSMS query is empty.");
        string updated = formatter.Format(document.Text, stripDbo);
        if (string.Equals(document.Text, updated, StringComparison.Ordinal))
            return new(true, "SSMS SQL is already formatted.");

        void RequireUnchanged()
        {
            token.ThrowIfCancellationRequested();
            EditorWindowGuard.RequireForeground(target);
            if (!document.IsCurrentText(document.Text))
                throw new InvalidOperationException("SSMS query text or editor changed while formatting. Nothing was pasted.");
        }

        RequireUnchanged();
        ClipboardSnapshot clipboard = ClipboardAutomation.Capture(token);
        uint ownedSequence = 0;
        bool keepClipboard = false, pasteAttempted = false;
        try
        {
            // Prefer native UIA selection. Where selecting via UIA fails, Ctrl+A
            // may work; verify the selection against the actual document before paste.
            bool selected = document.TrySelectWholeDocument(out _, token);
            if (!selected)
            {
                RequireUnchanged();
                log.WriteTrace("SSMS SQL: UIA selection unavailable; trying guarded Select All.");
                KeyboardInputService.SendShortcut(target, "CTRL+A", token);
                for (int i = 0; i < 4 && !selected; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Thread.Sleep(60);
                    RequireUnchanged();
                    selected = document.IsWholeDocumentSelected();
                }
            }
            RequireUnchanged();
            ownedSequence = ClipboardAutomation.ReplaceText(updated, clipboard.Sequence, token);

            if (!selected || !document.IsWholeDocumentSelected())
            {
                // Selection is not provable. Return useful output instead of risking
                // an insertion into a partial selection, search box or different query.
                keepClipboard = true;
                log.WriteWarning("SSMS SQL: clipboard-only output; full selection not verified.");
                return new(true, "SQL formatted on the clipboard only. SSMS did not confirm a full selection. Select the query yourself and paste when ready.");
            }

            RequireUnchanged();
            if (!document.IsWholeDocumentSelected())
                throw new InvalidOperationException("The full SSMS selection changed before paste.");
            ClipboardAutomation.RequireUnchanged(ownedSequence);
            token.ThrowIfCancellationRequested();
            // A partial SendInput may have delivered some of the paste chord;
            // never automatically undo or retry it, or restore clipboard over it.
            pasteAttempted = true;
            KeyboardInputService.SendShortcut(target, "CTRL+V", token);
            keepClipboard = true;
            if (document.WaitForText(updated, token))
            {
                log.Write("SSMS SQL: verified post-paste document.");
                return new(true, "Formatted SSMS query; replacement verified. Ctrl+Z undoes it.");
            }
            log.WriteWarning("SSMS SQL: paste sent; replacement not verified.");
            return new(false, "Paste was sent, but SSMS did not confirm the replacement. Inspect the original tab before retrying.");
        }
        finally
        {
            if (!pasteAttempted && EditorWindowGuard.StillForeground(target))
                document.RestoreSelection();
            if (!keepClipboard && !pasteAttempted)
                ClipboardAutomation.TryRestore(clipboard, ownedSequence);
        }
    }
}
