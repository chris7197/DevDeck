namespace chris7197.DevDeck.Core;

[Flags]
public enum DevDeckActionResources
{
    None = 0,
    ProjectMutation = 1,
    Editor = 2,
    Keyboard = 4,
    Clipboard = 8
}

/// <summary>Non-blocking per-host reservations. Conflicting actions fail before any context selection or input.</summary>
public sealed class DevDeckActionCoordinator(int maxConcurrent = 3)
{
    private readonly object _sync = new();
    private readonly HashSet<string> _busyKeys = new(StringComparer.Ordinal);
    private int _running;
    private DevDeckActionResources _inUse;

    /// <summary>Conservative editor reservation is application-wide, since document identity
    /// cannot safely be read synchronously at key-down. Database/log-only work can run concurrently.</summary>
    public static DevDeckActionResources ResourcesFor(string operationId)
    {
        const DevDeckActionResources editor = DevDeckActionResources.Editor;
        const DevDeckActionResources input = DevDeckActionResources.Keyboard;
        const DevDeckActionResources clipboard = DevDeckActionResources.Clipboard;
        const DevDeckActionResources project = DevDeckActionResources.ProjectMutation;

        if (operationId.StartsWith("com.chris7197.devdeck.ssms.", StringComparison.Ordinal) ||
            operationId.StartsWith("com.chris7197.devdeck.browser.", StringComparison.Ordinal))
            return editor | input;

        return operationId switch
        {
            // Git saves live documents; migration/project actions can alter the open solution.
            "com.chris7197.devdeck.syncmain" or "com.chris7197.devdeck.newmigration"
                or RunProjectOperation.ActionId => project | editor,
            "com.chris7197.devdeck.csharpier.format" or OpenProjectFileOperation.ActionId
                or OpenProjectDeveloperPromptOperation.ActionId => project | editor,
            FormatSqlOperation.ActionId => editor | input | clipboard,
            CloseOtherTabsOperation.ActionId or CloseOtherTabsOperation.OldVisualStudioActionId => editor | input,
            BuildDiagnosticsOperation.FirstActionId or BuildDiagnosticsOperation.NextActionId or BuildDiagnosticsOperation.ShowActionId => editor,
            BuildDiagnosticsOperation.CopyActionId => editor | clipboard,
            SqlObjectInspectionOperation.ScriptActionId or SqlObjectInspectionOperation.DependenciesActionId => editor,
            "com.chris7197.devdeck.investigate" => editor | clipboard,
            "com.chris7197.devdeck.openvscode" => editor | input,
            "com.chris7197.devdeck.opensolution" or "com.chris7197.devdeck.lasterror" => editor,
            _ => DevDeckActionResources.None
        };
    }

    public IDisposable? TryBegin(string keyContext, string operationId)
    {
        DevDeckActionResources resources = ResourcesFor(operationId);
        lock (_sync)
        {
            if (_busyKeys.Contains(keyContext) || _running >= maxConcurrent || (_inUse & resources) != 0)
                return null;
            _busyKeys.Add(keyContext);
            _running++;
            _inUse |= resources;
            return new Lease(this, keyContext, resources);
        }
    }

    private void End(string keyContext, DevDeckActionResources resources)
    {
        lock (_sync)
        {
            if (!_busyKeys.Remove(keyContext)) return;
            _running--;
            _inUse &= ~resources;
        }
    }

    private sealed class Lease(DevDeckActionCoordinator owner, string keyContext, DevDeckActionResources resources) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.End(keyContext, resources);
        }
    }
}
