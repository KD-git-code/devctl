using System.Windows;
using System.Windows.Controls;

namespace DevCtl.UI.Themes.Observatory;

public partial class ObservatoryTelemetryBar : UserControl
{
    public ObservatoryTelemetryBar()
    {
        InitializeComponent();
    }

    public void SetActive(bool active)
    {
        Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    public void UpdateCoords(double normX, double normY)
    {
        if (Visibility != Visibility.Visible) return;
        TxtCoords.Text = $"XY {normX:F2} · {normY:F2}";
    }

    public void SetMorphState(ObservatoryMorphState state)
    {
        var label = state switch
        {
            ObservatoryMorphState.Orbital => "STATE: ORBITAL",
            ObservatoryMorphState.Network => "STATE: NETWORK",
            _ => "STATE: STRUCTURE"
        };
        if (Visibility == Visibility.Visible)
            GlyphScramble.Run(TxtMorphState, label, 240);
        else
            TxtMorphState.Text = label;
    }

    public void UpdateCounts(int activeProjects, int chats, int healthScore)
    {
        TxtTelemetryRight.Text = $"NODES {activeProjects} · CHATS {chats} · SYS {healthScore}%";
    }
}
