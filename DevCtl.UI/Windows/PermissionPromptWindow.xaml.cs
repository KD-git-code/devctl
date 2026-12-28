using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Security;

namespace DevCtl.UI.Windows;

public partial class PermissionPromptWindow : Window
{
    public PermissionPromptOutcome Outcome { get; private set; } = PermissionPromptOutcome.Cancelled;

    public PermissionPromptWindow(PermissionPromptRequest req)
    {
        InitializeComponent();

        TxtTitle.Text = req.Title;
        TxtSummary.Text = req.ActionSummary;
        TxtCmd.Text = req.FormattedCommandLine;
        TxtCwd.Text = $"Working directory: {req.WorkingDirectory}";

        if (!string.IsNullOrWhiteSpace(req.GitIdentitySummary))
        {
            TxtIdentity.Visibility = Visibility.Visible;
            TxtIdentity.Text = $"Git Identity: {req.GitIdentitySummary}";
        }

        (TxtRisk.Text, RiskBadge.Background, TxtRisk.Foreground) = req.RiskLevel switch
        {
            CommandRiskLevel.Destructive => ("DESTRUCTIVE", Res("Semantic.DangerSoft"), Res("Semantic.Danger")),
            CommandRiskLevel.Mutating => ("MUTATING", Res("Semantic.WarningSoft"), Res("Semantic.Warning")),
            _ => ("EXECUTION", Res("Accent.VectorSoft"), Res("Accent.Vector"))
        };

        if (req.RequiresTrustApproval)
        {
            WarningBanner.Visibility = Visibility.Visible;
            TxtWarning.Text = req.WarningNote ??
                $"Repository '{req.ProjectName}' is currently Untrusted. Running tests, builds, or hooks executes scripts inside this folder. Trust it only if you own or have reviewed the code.";
            BtnTrustAndRun.Visibility = Visibility.Visible;
            BtnAllowOnce.Content = "Run Once";
        }
        else if (!string.IsNullOrWhiteSpace(req.WarningNote))
        {
            WarningBanner.Visibility = Visibility.Visible;
            TxtWarning.Text = req.WarningNote;
            BtnAllowOnce.Style = Application.Current.Resources["BtnPrimary"] as Style;
            BtnAllowOnce.Content = req.RiskLevel == CommandRiskLevel.Destructive ? "Confirm Destructive Action" : "Confirm & Run";
        }
        else
        {
            BtnAllowOnce.Style = Application.Current.Resources["BtnPrimary"] as Style;
            BtnAllowOnce.Content = "Confirm & Run";
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Outcome = PermissionPromptOutcome.Cancelled;
        DialogResult = false;
        Close();
    }

    private void BtnAllowOnce_Click(object sender, RoutedEventArgs e)
    {
        Outcome = PermissionPromptOutcome.AllowOnce;
        DialogResult = true;
        Close();
    }

    private void BtnTrustAndRun_Click(object sender, RoutedEventArgs e)
    {
        Outcome = PermissionPromptOutcome.TrustAndAllow;
        DialogResult = true;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Outcome = PermissionPromptOutcome.Cancelled;
            DialogResult = false;
            Close();
        }
    }

    private static Brush Res(string key) => Application.Current.Resources[key] as Brush ?? Brushes.White;
}
