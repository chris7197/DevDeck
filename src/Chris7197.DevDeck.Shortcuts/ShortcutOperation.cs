using chris7197.DevDeck.Core;

namespace chris7197.DevDeck.Shortcuts;

/// <summary>
/// Sends a shortcut to the CURRENT foreground app only when it matches the expected profile.
/// Never tries to activate an arbitrary window or send keys to a remembered context.
/// </summary>
public sealed class ShortcutOperation(
    string id, string title, string shortcut, string iconName,
    string requiredProfile, DevDeckProfiles profiles, IForegroundWindowReader foreground) : IDevDeckOperation
{
    public string Name => title;
    public bool IsShortcut => true;
    public string PluginActionId => id;
    public string? IconName => iconName;
    public bool RequiresSolutionContext => false;

    public Task<DevDeckButtonState> GetConfiguredStateAsync(DeveloperContext? context,
        DeckActionSettings? actionSettings, CancellationToken cancellationToken = default)
    {
        string configured = ShortcutFor(actionSettings);
        return Task.FromResult(new DevDeckButtonState(Name, configured, DeckStatus.Neutral,
            $"{requiredProfile} keyboard shortcut: {configured}. Focus that application before pressing.", IconName: IconName));
    }

    public Task<DevDeckButtonState> GetStateAsync(DeveloperContext? context, CancellationToken cancellationToken = default) =>
        GetConfiguredStateAsync(context, null, cancellationToken);

    private string ShortcutFor(DeckActionSettings? actionSettings)
    {
        string configured = actionSettings?.GetPluginSettings<ShortcutButtonSettings>()?.Shortcut ?? shortcut;
        // Reject invalid shortcuts *before* generating Win32 keyboard events.
        ValidateShortcut(configured);
        return configured;
    }

    public sealed class ShortcutButtonSettings
    {
        public string? Shortcut { get; set; }
    }

    public static void ValidateShortcut(string shortcut)
    {
        _ = KeyboardInputService.ParseShortcut(shortcut);
    }

    public Task<DevDeckOperationResult> ExecuteAsync(DevDeckOperationContext context)
    {
        ForegroundWindowInfo? window = EditorWindowGuard.InvocationWindow(context);
        if (window is null || !string.Equals(profiles.DetectProfile(window), requiredProfile, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new DevDeckOperationResult(false,
                $"Focus a {requiredProfile} window before using {Name}. No keys were sent."));
        try
        {
            string configured = ShortcutFor(context.ActionSettings);
            KeyboardInputService.SendShortcut(window, configured, context.CancellationToken);
            return Task.FromResult(new DevDeckOperationResult(true, $"Sent {configured} to {window.ProcessName} (application execution not verified)."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new DevDeckOperationResult(false, ex.Message));
        }
    }

}
