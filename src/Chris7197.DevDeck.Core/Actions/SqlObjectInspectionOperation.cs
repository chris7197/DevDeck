using Microsoft.Data.SqlClient;

namespace chris7197.DevDeck.Core;

/// <summary>Two controller actions sharing the same editor snapshot and metadata resolver.</summary>
public sealed class SqlObjectInspectionOperation(
    bool dependencies, DeckSettings settings, IForegroundWindowReader foreground,
    IVisualStudioSolutionDiscovery visualStudio, VisualStudioComDispatcher dispatcher) : IDevDeckOperation
{
    public const string ScriptActionId = "com.chris7197.devdeck.sql.scriptobject";
    public const string DependenciesActionId = "com.chris7197.devdeck.sql.dependencies";
    private readonly DbFlightConnectionResolver _connections = new(settings);
    private readonly SqlObjectEditorReader _editor = new(visualStudio, dispatcher);

    public string Name => dependencies ? "DB Dependencies" : "Script DB Object";
    public string PluginActionId => dependencies ? DependenciesActionId : ScriptActionId;
    public string? IconName => dependencies ? DevDeckIcons.SqlDependencies : DevDeckIcons.SqlScriptObject;
    // Capture the actual editor first, never prompt for a different VS solution.
    public bool RequiresSolutionContext => false;
    public IReadOnlyList<string> CliCommands => [];
    public string CliUsage => "";
    public bool TryParseCliArguments(IReadOnlyList<string> args, out string? target)
    {
        target = null;
        return false;
    }

    public Task<DevDeckButtonState> GetStateAsync(DeveloperContext? context, CancellationToken token = default) =>
        GetConfiguredStateAsync(context, null, token);

    public Task<DevDeckButtonState> GetConfiguredStateAsync(DeveloperContext? context, DeckActionSettings? options,
        CancellationToken token = default)
    {
        string title = string.IsNullOrWhiteSpace(options?.Label) ? Name : options.Label!;
        string app = foreground.Read()?.ProcessName ?? "";
        if (!app.Equals("devenv", StringComparison.OrdinalIgnoreCase) &&
            !app.Equals("ssms", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new DevDeckButtonState(title, "Focus editor", DeckStatus.Unavailable,
                "Focus a SQL editor or select an object name in Visual Studio.", IconName: IconName));
        if (app.Equals("ssms", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(options?.DbTarget))
            return Task.FromResult(new DevDeckButtonState(title, "Set DB target", DeckStatus.Unavailable,
                "SSMS needs an explicit named DB target on this button.", IconName: IconName));
        try
        {
            // Offline settings preview only. Actual VS solution is resolved anew from
            // the foreground instance on press (never trust a cached context for execution).
            var target = _connections.Resolve(options?.DbTarget, context?.SolutionPath);
            return Task.FromResult(new DevDeckButtonState(title, target.Database, DeckStatus.Neutral,
                $"{target.Server} / {target.Database}\nRead-only metadata lookup on press.", IconName: IconName));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException or
            System.Xml.XmlException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return Task.FromResult(new DevDeckButtonState(title, "Check DB target", DeckStatus.Unavailable,
                "Configure a named target or a DB Flight solution config mapping.", IconName: IconName));
        }
    }

    public async Task<DevDeckOperationResult> ExecuteAsync(DevDeckOperationContext context)
    {
        CancellationToken token = context.CancellationToken;
        try
        {
            // Read before any progress UI or network work that may change focus.
            var editor = await _editor.CaptureAsync(EditorWindowGuard.InvocationWindow(context), token);
            string? name = context.ActionSettings?.DbTarget;
            if (editor.IsSsms && string.IsNullOrWhiteSpace(name))
                return new(false, "Configure a named DB Flight target for this SSMS button. DevDeck does not assume the last Visual Studio database is the active SSMS database.");

            var target = _connections.Resolve(name, editor.SolutionPath);
            await context.ProgressAsync("Reading metadata...");
            string path = await SqlObjectMetadataService.CaptureAsync(target, editor.Reference, dependencies, token);
            try { DeveloperReportStore.Open(path); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return new(true, "Retrieved metadata, but could not open the report. File: " + path);
            }
            return new(true, "Retrieved read-only metadata from " + target.Server + " / " + target.Database + ". File: " + path);
        }
        catch (TimeoutException ex)
        {
            return new(false, ex.Message);
        }
        catch (SqlException ex)
        {
            // Do not log a connection string, credentials, command text or server error payload.
            return new(false, $"SQL metadata lookup failed (SQL error {ex.Number}). Check the configured target, authentication and VIEW DEFINITION/catalog permissions.");
        }
        catch (InvalidOperationException ex)
        {
            return new(false, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or
            NotSupportedException or System.Xml.XmlException or System.Text.Json.JsonException or
            System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return new(false, $"Could not inspect the editor/database ({ex.GetType().Name}). Check focus and database configuration.");
        }
    }
}
