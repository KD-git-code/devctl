using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.UI.Motion;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Windows;

public partial class CloneRepoWindow : Window
{
    private readonly string _devRoot;
    private readonly GswProfileStore _profileStore = new();
    private bool _userEditedFolderName;
    private bool _userEditedScope;
    private bool _suppressAutoEvents;

    public string CloneUrl { get; private set; } = "";
    public string SelectedScopeValue { get; private set; } = "personal";
    public string SelectedStackValue { get; private set; } = "dotnet";
    public string FolderName { get; private set; } = "";
    public string? Branch { get; private set; }
    public string ResolvedTargetPath { get; private set; } = "";

    public CloneRepoWindow(string devRoot, string? defaultScope = null)
    {
        _devRoot = devRoot;
        InitializeComponent();
        DialogCard.Opacity = 0;

        // Dynamically load all configured gsw accounts (personal, academic, plus any user-added profiles)
        CmbScope.Items.Clear();
        foreach (var prof in _profileStore.LoadAll())
        {
            CmbScope.Items.Add(new ComboBoxItem
            {
                Content = prof.DisplaySummary,
                Tag = prof.Id,
                IsSelected = prof.Id.Equals("personal", StringComparison.OrdinalIgnoreCase)
            });
        }
        if (CmbScope.SelectedIndex < 0 && CmbScope.Items.Count > 0)
            CmbScope.SelectedIndex = 0;

        if (!string.IsNullOrWhiteSpace(defaultScope))
        {
            SelectScope(defaultScope);
            _userEditedScope = true;
        }

        Loaded += async (_, _) =>
        {
            UpdatePreviewAndValidation();
            await MotionService.PopInAsync(DialogCard);
            TxtUrl.Focus();
        };
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private string CurrentScope => (CmbScope.SelectedItem as ComboBoxItem)?.Tag as string ?? "personal";
    private string CurrentStack => (CmbStack.SelectedItem as ComboBoxItem)?.Tag as string ?? "dotnet";

    private void SelectScope(string scope)
    {
        _suppressAutoEvents = true;
        try
        {
            foreach (var item in CmbScope.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, scope, StringComparison.OrdinalIgnoreCase))
                {
                    CmbScope.SelectedItem = item;
                    break;
                }
            }
        }
        finally
        {
            _suppressAutoEvents = false;
        }
    }

    private void TxtUrl_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAutoEvents || TxtPreviewPath is null) return;
        var url = (TxtUrl.Text ?? "").Trim();

        if (!_userEditedFolderName)
        {
            var extracted = GitActionService.ExtractRepoNameFromUrl(url);
            _suppressAutoEvents = true;
            try { TxtFolderName.Text = extracted ?? ""; }
            finally { _suppressAutoEvents = false; }
        }

        if (!_userEditedScope && !string.IsNullOrEmpty(url))
        {
            var inferred = GitActionService.InferScopeFromUrl(url);
            SelectScope(inferred);
        }

        UpdatePreviewAndValidation();
    }

    private void TxtFolderName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAutoEvents || TxtPreviewPath is null) return;
        _userEditedFolderName = !string.IsNullOrWhiteSpace(TxtFolderName.Text);
        UpdatePreviewAndValidation();
    }

    private void CmbScope_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtPreviewPath is null) return;
        if (!_suppressAutoEvents)
            _userEditedScope = true;
        UpdatePreviewAndValidation();
    }

    private void AnyInput_Changed(object sender, RoutedEventArgs e)
    {
        if (TxtPreviewPath is null) return;
        UpdatePreviewAndValidation();
    }

    private void UpdatePreviewAndValidation()
    {
        var isAcademic = CurrentScope.Equals("academic", StringComparison.OrdinalIgnoreCase);
        CmbStack.IsEnabled = !isAcademic;
        CmbStack.Opacity = isAcademic ? 0.50 : 1.0;

        var url = (TxtUrl.Text ?? "").Trim();
        var (urlValid, urlErr, transport) = GitActionService.ValidateCloneUrl(url);

        var folder = string.IsNullOrWhiteSpace(TxtFolderName.Text)
            ? (GitActionService.ExtractRepoNameFromUrl(url) ?? "<repo-name>")
            : TxtFolderName.Text.Trim();

        var resolved = ProjectScaffolder.ResolveTargetDirectory(_devRoot, folder, CurrentStack, CurrentScope);
        TxtPreviewPath.Text = resolved;

        var matchedProf = _profileStore.FindByIdOrAlias(CurrentScope);
        var gcmAcc = matchedProf?.GhAccount ?? (isAcademic ? GswService.AcademicGhAccount : GswService.PersonalGhAccount);
        TxtSecurityHint.Text = $"Auth hint: {gcmAcc} (GCM pinned on GitHub HTTPS) · file:// & ext:: blocked · Cloned repo starts UNTRUSTED.";

        if (string.IsNullOrEmpty(url))
        {
            BadgeUrlState.Visibility = Visibility.Collapsed;
            TxtError.Text = "";
            BtnClone.IsEnabled = false;
            return;
        }

        if (!urlValid)
        {
            BadgeUrlState.Visibility = Visibility.Visible;
            BadgeUrlState.Background = UiRes.Brush("Semantic.DangerSoft");
            TxtUrlState.Foreground = UiRes.Brush("Semantic.Danger");
            TxtUrlState.Text = "BLOCKED";
            TxtError.Text = urlErr ?? "Invalid clone URL.";
            BtnClone.IsEnabled = false;
            return;
        }

        BadgeUrlState.Visibility = Visibility.Visible;
        BadgeUrlState.Background = UiRes.Brush("Semantic.SuccessSoft");
        TxtUrlState.Foreground = UiRes.Brush("Semantic.Success");
        TxtUrlState.Text = $"{transport} ✓";

        if (!PathGuard.IsValidProjectName(folder))
        {
            TxtError.Text = $"Invalid folder name '{folder}'. Avoid path separators or traversal segments.";
            BtnClone.IsEnabled = false;
            return;
        }

        var branch = (TxtBranch.Text ?? "").Trim();
        if (!string.IsNullOrEmpty(branch) && !GitActionService.IsValidBranchName(branch))
        {
            TxtError.Text = $"Invalid branch name '{branch}'.";
            BtnClone.IsEnabled = false;
            return;
        }

        if (!PathGuard.IsWithinRoot(_devRoot, resolved))
        {
            TxtError.Text = "Blocked: target destination escapes canonical dev root.";
            BtnClone.IsEnabled = false;
            return;
        }

        if (Directory.Exists(resolved) && Directory.EnumerateFileSystemEntries(resolved).Any())
        {
            TxtError.Text = $"Directory already exists and is not empty: {resolved}";
            BtnClone.IsEnabled = false;
            return;
        }

        TxtError.Text = "";
        BtnClone.IsEnabled = true;
    }

    private void BtnClone_Click(object sender, RoutedEventArgs e)
    {
        UpdatePreviewAndValidation();
        if (!BtnClone.IsEnabled) return;

        var url = TxtUrl.Text.Trim();
        var folder = string.IsNullOrWhiteSpace(TxtFolderName.Text)
            ? GitActionService.ExtractRepoNameFromUrl(url) ?? ""
            : TxtFolderName.Text.Trim();

        CloneUrl = url;
        SelectedScopeValue = CurrentScope;
        SelectedStackValue = CurrentStack;
        FolderName = folder;
        Branch = string.IsNullOrWhiteSpace(TxtBranch.Text) ? null : TxtBranch.Text.Trim();
        ResolvedTargetPath = ProjectScaffolder.ResolveTargetDirectory(_devRoot, folder, SelectedStackValue, SelectedScopeValue);

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter && BtnClone.IsEnabled)
        {
            BtnClone_Click(sender, e);
        }
    }
}
