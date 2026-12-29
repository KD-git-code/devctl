using DevCtl.Core.Models;
using DevCtl.Infrastructure.Execution;
using DevCtl.Infrastructure.Persistence;

namespace DevCtl.Infrastructure.Integrations;

/// <summary>
/// Evaluates optional &amp; bundled external connector integrations (gsw, mlbridge, Kaggle, Antigravity, Obsidian).
/// Keeps every non-core integration strictly opt-in/graceful so fresh users without Kaggle, mlbridge, or
/// Obsidian never see broken probes or background error spam.
/// </summary>
public sealed class ConnectorRegistryService
{
    public const string MlBridgeRepoUrl = "https://github.com/KD-git-code/mlbridge";
    public const string GswRepoUrl = "https://github.com/KD-git-code/gsw";
    public const string KaggleDocsUrl = "https://github.com/Kaggle/kaggle-api#api-credentials";

    private readonly DevCtlConfig _config;
    private readonly DevCtlDb _db;

    public ConnectorRegistryService(DevCtlConfig config, DevCtlDb db)
    {
        _config = config;
        _db = db;
    }

    public static string MlBridgePluginManifestPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "mlbridge", "devctl-plugin.json");

    public static string KaggleCredentialsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".kaggle", "kaggle.json");

    public IReadOnlyList<ConnectorDescriptor> InspectAll()
    {
        return new[]
        {
            InspectGsw(),
            InspectMlBridge(),
            InspectKaggle(),
            InspectAntigravity(),
            InspectObsidian()
        };
    }

    public ConnectorDescriptor Inspect(string connectorId) => connectorId.ToLowerInvariant() switch
    {
        ConnectorIds.Gsw => InspectGsw(),
        ConnectorIds.MlBridge => InspectMlBridge(),
        ConnectorIds.Kaggle => InspectKaggle(),
        ConnectorIds.Antigravity => InspectAntigravity(),
        ConnectorIds.Obsidian => InspectObsidian(),
        _ => new ConnectorDescriptor(connectorId, connectorId, "Unknown connector", true, false, ConnectorStatus.Disabled, "Unknown")
    };

    public bool IsOperational(string connectorId) => Inspect(connectorId).IsOperational;

    private ConnectorDescriptor InspectGsw()
    {
        var mode = _db.GetGitIdentityMode();
        bool enabled = mode == GitIdentityMode.Gsw;
        bool hasCli = ProcessRunner.FindOnPath("gsw") is not null;
        if (!enabled)
        {
            return new ConnectorDescriptor(
                ConnectorIds.Gsw, "Git Account Switcher (gsw)",
                "Per-repo multi-account Git identity & GCM username pinning (opt out anytime to native Git GCM).",
                IsOptional: true, UserEnabled: false, Status: ConnectorStatus.Disabled,
                StatusSummary: "Opted out — delegating auth to native Git Credential Manager (GCM)",
                InstallUrl: GswRepoUrl);
        }

        return new ConnectorDescriptor(
            ConnectorIds.Gsw, "Git Account Switcher (gsw)",
            "Per-repo multi-account Git identity & GCM username pinning (opt out anytime to native Git GCM).",
            IsOptional: true, UserEnabled: true,
            Status: hasCli ? ConnectorStatus.Enabled : ConnectorStatus.NeedsSetup,
            StatusSummary: hasCli ? "Active · CLI & DevCtl profile sync ready" : "DevCtl built-in switcher active (standalone gsw CLI not on PATH)",
            InstallUrl: GswRepoUrl,
            SetupHint: "Run install.ps1 inside dev\\systems\\gsw to add the standalone gsw CLI.");
    }

    private ConnectorDescriptor InspectMlBridge()
    {
        bool hasCli = ProcessRunner.FindOnPath("mlbridge") is not null;
        bool hasManifest = File.Exists(MlBridgePluginManifestPath);
        bool hasDb = File.Exists(_config.MlBridgeDbPath);
        bool detected = hasCli || hasManifest || hasDb;
        bool userEnabled = _db.IsConnectorEnabled(ConnectorIds.MlBridge, defaultEnabled: detected);

        if (!userEnabled)
        {
            return new ConnectorDescriptor(
                ConnectorIds.MlBridge, "MLBridge Plugin",
                "Optional Local <-> Kaggle code/notebook sync, output puller & SQLite experiment ledger.",
                IsOptional: true, UserEnabled: false, Status: ConnectorStatus.Disabled,
                StatusSummary: detected ? "Installed but disabled by user" : "Disabled (optional plugin)",
                InstallUrl: MlBridgeRepoUrl,
                SetupHint: "Install mlbridge and run `mlbridge devctl-init` to integrate automatically.");
        }

        if (!hasCli)
        {
            return new ConnectorDescriptor(
                ConnectorIds.MlBridge, "MLBridge Plugin",
                "Optional Local <-> Kaggle code/notebook sync, output puller & SQLite experiment ledger.",
                IsOptional: true, UserEnabled: true, Status: ConnectorStatus.NotInstalled,
                StatusSummary: "Not installed on PATH — click Install mlbridge or run `mlbridge devctl-init`",
                InstallUrl: MlBridgeRepoUrl,
                SetupHint: "Clone mlbridge, run `uv tool install --editable .`, then run `mlbridge devctl-init`.");
        }

        var detail = hasManifest
            ? "Connected via `mlbridge devctl-init` plugin handshake"
            : "Detected on PATH · run `mlbridge devctl-init` anytime to register manifest";
        return new ConnectorDescriptor(
            ConnectorIds.MlBridge, "MLBridge Plugin",
            "Optional Local <-> Kaggle code/notebook sync, output puller & SQLite experiment ledger.",
            IsOptional: true, UserEnabled: true, Status: ConnectorStatus.Enabled,
            StatusSummary: detail,
            InstallUrl: MlBridgeRepoUrl);
    }

    private ConnectorDescriptor InspectKaggle()
    {
        bool hasCli = ProcessRunner.FindOnPath("kaggle") is not null;
        bool hasCreds = File.Exists(KaggleCredentialsPath) ||
                        (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KAGGLE_USERNAME")) &&
                         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KAGGLE_KEY")));
        bool userEnabled = _db.IsConnectorEnabled(ConnectorIds.Kaggle, defaultEnabled: hasCli && hasCreds);

        if (!userEnabled)
        {
            return new ConnectorDescriptor(
                ConnectorIds.Kaggle, "Kaggle Live Bridge",
                "Optional live notebook radar, Save & Run All log streaming (-f), and output pulling.",
                IsOptional: true, UserEnabled: false, Status: ConnectorStatus.Disabled,
                StatusSummary: "Disabled — Kaggle Live Bridge stays locked with zero background probes",
                InstallUrl: KaggleDocsUrl,
                SetupHint: "Enable Kaggle integration and place your API token at ~/.kaggle/kaggle.json.");
        }

        if (!hasCli)
        {
            return new ConnectorDescriptor(
                ConnectorIds.Kaggle, "Kaggle Live Bridge",
                "Optional live notebook radar, Save & Run All log streaming (-f), and output pulling.",
                IsOptional: true, UserEnabled: true, Status: ConnectorStatus.NotInstalled,
                StatusSummary: "kaggle CLI not found on PATH",
                InstallUrl: KaggleDocsUrl,
                SetupHint: "Install via `uv tool install kaggle` and add ~/.kaggle/kaggle.json.");
        }

        if (!hasCreds)
        {
            return new ConnectorDescriptor(
                ConnectorIds.Kaggle, "Kaggle Live Bridge",
                "Optional live notebook radar, Save & Run All log streaming (-f), and output pulling.",
                IsOptional: true, UserEnabled: true, Status: ConnectorStatus.NeedsSetup,
                StatusSummary: "kaggle CLI installed, but ~/.kaggle/kaggle.json credentials not found",
                InstallUrl: KaggleDocsUrl,
                SetupHint: "Download kaggle.json from Kaggle Account Settings into ~/.kaggle/kaggle.json.");
        }

        return new ConnectorDescriptor(
            ConnectorIds.Kaggle, "Kaggle Live Bridge",
            "Optional live notebook radar, Save & Run All log streaming (-f), and output pulling.",
            IsOptional: true, UserEnabled: true, Status: ConnectorStatus.Enabled,
            StatusSummary: "Active · kaggle CLI + API credentials detected",
            InstallUrl: KaggleDocsUrl);
    }

    private ConnectorDescriptor InspectAntigravity()
    {
        bool dirExists = Directory.Exists(_config.AntigravityDataDir);
        bool userEnabled = _db.IsConnectorEnabled(ConnectorIds.Antigravity, defaultEnabled: dirExists);

        if (!userEnabled)
        {
            return new ConnectorDescriptor(
                ConnectorIds.Antigravity, "Antigravity Chats",
                "Optional local Antigravity conversation index & deep-link launcher.",
                IsOptional: true, UserEnabled: false, Status: ConnectorStatus.Disabled,
                StatusSummary: "Disabled — Antigravity DB watcher paused");
        }

        return new ConnectorDescriptor(
            ConnectorIds.Antigravity, "Antigravity Chats",
            "Optional local Antigravity conversation index & deep-link launcher.",
            IsOptional: true, UserEnabled: true,
            Status: dirExists ? ConnectorStatus.Enabled : ConnectorStatus.NotInstalled,
            StatusSummary: dirExists ? $"Active · watching {_config.AntigravityDataDir}" : "Antigravity data folder not detected");
    }

    private ConnectorDescriptor InspectObsidian()
    {
        bool dirExists = Directory.Exists(_config.VaultsRoot);
        bool userEnabled = _db.IsConnectorEnabled(ConnectorIds.Obsidian, defaultEnabled: dirExists);

        if (!userEnabled)
        {
            return new ConnectorDescriptor(
                ConnectorIds.Obsidian, "Obsidian Vaults",
                "Optional local Markdown knowledge-vault quick launcher & Doctor verification.",
                IsOptional: true, UserEnabled: false, Status: ConnectorStatus.Disabled,
                StatusSummary: "Disabled (optional)");
        }

        int vaultCount = 0;
        if (dirExists)
        {
            try { vaultCount = Directory.EnumerateDirectories(_config.VaultsRoot).Count(); }
            catch { }
        }

        return new ConnectorDescriptor(
            ConnectorIds.Obsidian, "Obsidian Vaults",
            "Optional local Markdown knowledge-vault quick launcher & Doctor verification.",
            IsOptional: true, UserEnabled: true,
            Status: dirExists ? ConnectorStatus.Enabled : ConnectorStatus.NeedsSetup,
            StatusSummary: dirExists ? $"Active · {vaultCount} vault folder(s) at {_config.VaultsRoot}" : $"Configured folder not found ({_config.VaultsRoot})");
    }
}
