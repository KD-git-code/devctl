namespace DevCtl.Core.Models;

public static class ConnectorIds
{
    public const string Gsw = "gsw";
    public const string MlBridge = "mlbridge";
    public const string Kaggle = "kaggle";
    public const string Antigravity = "antigravity";
    public const string Obsidian = "obsidian";
}

public enum ConnectorStatus
{
    Enabled,
    Disabled,
    NotInstalled,
    NeedsSetup
}

public enum GitIdentityMode
{
    /// <summary>DevCtl + gsw multi-account profile switcher & per-repo GCM username pinning.</summary>
    Gsw,
    /// <summary>Delegate authentication & credential selection entirely to Git's native Credential Manager.</summary>
    NativeGcm
}

public sealed record ConnectorDescriptor(
    string Id,
    string Name,
    string Description,
    bool IsOptional,
    bool UserEnabled,
    ConnectorStatus Status,
    string StatusSummary,
    string? InstallUrl = null,
    string? SetupHint = null
)
{
    public bool IsOperational => UserEnabled && Status == ConnectorStatus.Enabled;
}
