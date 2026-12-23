using System.Text.RegularExpressions;

namespace chris7197.DevDeck.Core;

public sealed class BuildDiagnosticsOperation(BuildDiagnosticMode mode, VisualStudioBuildDiagnostics diagnostics, IForegroundWindowReader foreground) : IDevDeckOperation
{
    public const string FirstActionId = "com.chris7197.devdeck.build.firsterror";
    public const string NextActionId = "com.chris7197.devdeck.build.nexterror";
    public const string ShowActionId = "com.chris7197.devdeck.build.showerrors";
    public const string CopyActionId = "com.chris7197.devdeck.build.copyerrors";

    public string Name => mode switch
    {
        BuildDiagnosticMode.First => "First Build Error",
        BuildDiagnosticMode.Next => "Next Build Error",
        BuildDiagnosticMode.Show => "Show Build Errors",
        _ => "Copy Build Errors"
    };
    public string PluginActionId => mode switch
    {
        BuildDiagnosticMode.First => FirstActionId,
        BuildDiagnosticMode.Next => NextActionId,
        BuildDiagnosticMode.Show => ShowActionId,
        _ => CopyActionId
    };
    public string? IconName => DevDeckIcons.LastError;
    public bool RequiresSolutionContext => false;
    public IReadOnlyList<string> CliCommands => [];
    public string CliUsage => "";
    public bool TryParseCliArguments(IReadOnlyList<string> args, out string? target)
    {
        target = null;
        return false;
    }

    public Task<DevDeckButtonState> GetStateAsync(DeveloperContext? context, CancellationToken cancellationToken = default) =>
        GetConfiguredStateAsync(context, null, cancellationToken);

    public Task<DevDeckButtonState> GetConfiguredStateAsync(DeveloperContext? context, DeckActionSettings? options, CancellationToken cancellationToken = default)
    {
        string title = string.IsNullOrWhiteSpace(options?.Label) ? Name : options.Label!;
        return Task.FromResult(string.Equals(foreground.Read()?.ProcessName, "devenv", StringComparison.OrdinalIgnoreCase)
            ? new DevDeckButtonState(title, IconName: IconName)
            : new DevDeckButtonState(title, "Focus Visual Studio", DeckStatus.Unavailable, IconName: IconName));
    }

    public async Task<DevDeckOperationResult> ExecuteAsync(DevDeckOperationContext context)
    {
        CancellationToken token = context.CancellationToken;
        try
        {
            uint clipboardSequence = mode == BuildDiagnosticMode.Copy ? ClipboardAutomation.Sequence : 0;
            var result = await diagnostics.ReadAsync(EditorWindowGuard.InvocationWindow(context), mode, token);
            token.ThrowIfCancellationRequested();
            if (result.NavigationMessage is not null)
                return new(true, result.NavigationMessage);
            if (mode == BuildDiagnosticMode.Copy && result.Analysis.Errors.Count > 0)
            {
                string text = BuildDiagnosticsReport.FormatClipboard(result);
                await DesktopAutomationWorker.RunAsync(ct =>
                {
                    ClipboardAutomation.ReplaceText(text, clipboardSequence, ct);
                    return true;
                }, token);
                return new(true, $"Copied {result.Analysis.Errors.Count} distinct build errors with context.");
            }
            // No structured errors? Do not report success misleadingly or overwrite the clipboard.
            string report = BuildDiagnosticsReport.Create(result);
            DeveloperReportStore.Open(report);
            if (result.Analysis.Errors.Count == 0)
                return new(true, "No recognised errors; opened retained Build Output for inspection. Clipboard unchanged.", NoChanges: true);
            return new(true, $"Opened report with {result.Analysis.Errors.Count} distinct build errors.");
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            return new(false, ex.Message);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
            or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException or RegexMatchTimeoutException)
        {
            // Build messages can contain credentials and file paths. Do not log raw output or COM payloads.
            return new(false, $"Build diagnostics failed ({ex.GetType().Name}). Check that the original Visual Studio window and Build Output pane are available.");
        }
    }
}
