using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Git;
using DevCtl.Infrastructure.Persistence;
using DevCtl.UI.Motion;

namespace DevCtl.UI.Windows;

public partial class NewProjectWindow : Window
{
    private readonly string _devRoot;
    private readonly DevCtlDb? _db;
    private readonly GswProfileStore _profileStore = new();
    public string? CreatedPath { get; private set; }
    public string? CreatedName { get; private set; }

    public NewProjectWindow(string devRoot, DevCtlDb? db = null)
    {
        _devRoot = devRoot;
        _db = db;
        InitializeComponent();
        DialogCard.Opacity = 0;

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

        Loaded += async (_, _) =>
        {
            UpdatePreview();
            await MotionService.PopInAsync(DialogCard);
            TxtName.Focus();
        };
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private string SelectedStack => (CmbStack.SelectedItem as ComboBoxItem)?.Tag as string ?? "python-ml";
    private string SelectedScope => (CmbScope.SelectedItem as ComboBoxItem)?.Tag as string ?? "personal";

    private void UpdatePreview()
    {
        if (TxtPreviewPath is null) return;
        var name = string.IsNullOrWhiteSpace(TxtName.Text) ? "<project-name>" : TxtName.Text.Trim();
        TxtPreviewPath.Text = ProjectScaffolder.ResolveTargetDirectory(_devRoot, name, SelectedStack, SelectedScope);
    }

    private void AnyInput_Changed(object sender, RoutedEventArgs e)
    {
        if (TxtError is null || TxtPreviewPath is null) return;
        TxtError.Text = "";
        UpdatePreview();
    }

    private async void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        var name = TxtName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            TxtError.Text = "Please enter a project name.";
            TxtName.Focus();
            return;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            TxtError.Text = "Project name contains invalid path characters.";
            return;
        }

        BtnCreate.IsEnabled = false;
        BtnCreate.Content = "Scaffolding…";
        try
        {
            var scaffolder = new ProjectScaffolder();
            var (ok, path, msg) = await scaffolder.CreateProjectAsync(_devRoot, name, SelectedStack, SelectedScope, auditDb: _db);
            if (!ok)
            {
                TxtError.Text = msg;
                BtnCreate.IsEnabled = true;
                BtnCreate.Content = "Create Project";
                return;
            }
            CreatedPath = path;
            CreatedName = name;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            TxtError.Text = ex.Message;
            BtnCreate.IsEnabled = true;
            BtnCreate.Content = "Create Project";
        }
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
        else if (e.Key == Key.Enter && BtnCreate.IsEnabled)
        {
            BtnCreate_Click(sender, e);
        }
    }
}
