using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using DevCtl.Core.Security;

namespace DevCtl.UI.Avalonia.Windows;

public partial class PermissionPromptDialog : Window
{
    public PermissionPromptOutcome Outcome { get; private set; } = PermissionPromptOutcome.Cancelled;

    public PermissionPromptDialog()
    {
        InitializeComponent();
    }

    public PermissionPromptDialog(PermissionPromptRequest request) : this()
    {
        ArgumentNullException.ThrowIfNull(request);

        TitleText.Text = string.IsNullOrWhiteSpace(request.Title) ? "Confirm Action" : request.Title;
        SummaryText.Text = request.ActionSummary;
        ProjectText.Text = string.IsNullOrWhiteSpace(request.ProjectName) ? "Workstation" : request.ProjectName;
        WorkingDirText.Text = request.WorkingDirectory;
        CommandPreviewText.Text = request.FormattedCommandLine;

        if (!string.IsNullOrWhiteSpace(request.GitIdentitySummary))
        {
            GitLabel.IsVisible = true;
            GitText.IsVisible = true;
            GitText.Text = request.GitIdentitySummary;
        }

        if (!string.IsNullOrWhiteSpace(request.WarningNote))
        {
            WarningBanner.IsVisible = true;
            WarningText.Text = request.WarningNote;
        }

        bool isDestructive = request.RiskLevel == CommandRiskLevel.Destructive;
        RiskText.Text = isDestructive ? "DESTRUCTIVE" : request.RiskLevel == CommandRiskLevel.Mutating ? "MUTATING" : "READ-ONLY";
        var accentHex = isDestructive ? "#CE6A75" : request.RiskLevel == CommandRiskLevel.Mutating ? "#D9A85B" : "#65B380";
        var bgHex = isDestructive ? "#2E1A1E" : request.RiskLevel == CommandRiskLevel.Mutating ? "#2E2416" : "#18281F";
        var accentBrush = SolidColorBrush.Parse(accentHex);
        RiskBadge.Background = SolidColorBrush.Parse(bgHex);
        RiskBadge.BorderBrush = accentBrush;
        RiskText.Foreground = accentBrush;

        if (request.RequiresTrustApproval)
        {
            TrustNoteBanner.IsVisible = true;
            TrustAllowButton.IsVisible = true;
        }
        else
        {
            AllowOnceButton.Classes.Remove("secondary");
            AllowOnceButton.Classes.Add("primary");
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            Outcome = PermissionPromptOutcome.Cancelled;
            Close(Outcome);
            e.Handled = true;
        }
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Outcome = PermissionPromptOutcome.Cancelled;
        Close(Outcome);
    }

    private void AllowOnceButton_Click(object? sender, RoutedEventArgs e)
    {
        Outcome = PermissionPromptOutcome.AllowOnce;
        Close(Outcome);
    }

    private void TrustAllowButton_Click(object? sender, RoutedEventArgs e)
    {
        Outcome = PermissionPromptOutcome.TrustAndAllow;
        Close(Outcome);
    }
}
