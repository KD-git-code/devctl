using DevCtl.Core.Models;

namespace DevCtl.UI.Services;

/// <summary>
/// L1 persistent UI view-state singleton owned by WorkstationState.
/// Keeps Meridian telemetry curves, selected carousel deck, Kaggle radar/logs, Repositories filters,
/// and per-project Vector sub-tabs alive seamlessly across navigation with 0 ms tab restore!
/// </summary>
public sealed class WorkstationViewState
{
    public object Sync { get; } = new();

    // Meridian Observatory live state
    public List<TelemetrySample> TelemetryHistory { get; } = new();
    public int MeridianActiveDeck { get; set; } = 0;
    public int MeridianWindowSamples { get; set; } = 40;
    public bool MeridianAutoCycle { get; set; } = false;
    public string MeridianDocFilter { get; set; } = "ALL";
    public string MeridianPkgFilter { get; set; } = "ALL";
    public string? MeridianSelectedEnvId { get; set; }
    public string? MeridianActiveKaggleSlug { get; set; }
    public string MeridianActiveKaggleStatus { get; set; } = "IDLE";
    public bool MeridianHidePydevd { get; set; } = true;
    public List<KaggleLogEntry> MeridianKaggleLogs { get; } = new();

    // Repositories view state
    public string ReposFilter { get; set; } = "ALL";
    public string ReposSort { get; set; } = "smart";
    public string ReposSearch { get; set; } = "";

    // Per-project Vector tab memory
    public Dictionary<string, string> LastVectorTabByProject { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Intelligence Canvas persistent L1 view state
    public string IntelligenceFilter { get; set; } = "ALL";
    public string IntelligenceSearch { get; set; } = "";
    public string? IntelligenceSelectedNodeId { get; set; }
    public double IntelligenceZoom { get; set; } = 0.88;
    public double IntelligencePanX { get; set; } = 28;
    public double IntelligencePanY { get; set; } = 74;
    public bool IntelligenceHasViewport { get; set; }
    public HashSet<string> IntelligenceExpandedNodeIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Cross-view drilldown intent (e.g. clicking an Audit item on Forge Dashboard -> AuditLogView selects it)
    public (string CommandId, string Target, DateTime TimestampUtc)? PendingAuditFocus { get; set; }

    public void AddTelemetrySample(TelemetrySample sample)
    {
        lock (Sync)
        {
            TelemetryHistory.Add(sample);
            if (TelemetryHistory.Count > 360)
                TelemetryHistory.RemoveAt(0);
        }
    }

    public IReadOnlyList<TelemetrySample> GetTelemetrySnapshot()
    {
        lock (Sync)
        {
            return TelemetryHistory.ToList();
        }
    }
}
