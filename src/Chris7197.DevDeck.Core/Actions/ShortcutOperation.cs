namespace chris7197.DevDeck.Core;

/// <summary>
/// Sends a shortcut to the CURRENT foreground app only when it matches the expected profile.
/// Never tries to activate an arbitrary window or send keys to a remembered context.
/// </summary>
public sealed class ShortcutOperation(
    string id, string title, string shortcut, string iconName,
    string requiredProfile, DevDeckProfiles profiles, IForegroundWindowReader foreground) : IDevDeckOperation
{
    public string Name => title;
    public string PluginActionId => id;
    public IReadOnlyList<string> CliCommands => [];
    public string? IconName => iconName;
    public string CliUsage => "";
    public bool RequiresSolutionContext => false;
    public bool TryParseCliArguments(IReadOnlyList<string> args, out string? target) { target = null; return false; }

    public Task<DevDeckButtonState> GetStateAsync(DeveloperContext? context, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DevDeckButtonState(Name, shortcut, DeckStatus.Neutral,
            $"{requiredProfile} keyboard shortcut: {shortcut}. Focus that application before pressing.", IconName: IconName));

    public Task<DevDeckOperationResult> ExecuteAsync(DevDeckOperationContext context)
    {
        ForegroundWindowInfo? window = EditorWindowGuard.InvocationWindow(context);
        if (window is null || !string.Equals(profiles.DetectProfile(window), requiredProfile, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new DevDeckOperationResult(false,
                $"Focus a {requiredProfile} window before using {Name}. No keys were sent."));
        try
        {
            KeyboardInputService.SendShortcut(window, shortcut, context.CancellationToken);
            return Task.FromResult(new DevDeckOperationResult(true, $"Sent {shortcut} to {window.ProcessName} (application execution not verified)."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new DevDeckOperationResult(false, ex.Message));
        }
    }

}
