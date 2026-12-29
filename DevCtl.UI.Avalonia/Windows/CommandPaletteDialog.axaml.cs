using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DevCtl.Core.Commands;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Windows;

public partial class CommandPaletteDialog : Window
{
    private sealed record PaletteItem(
        CommandSearchMatch Match,
        string DisplayName,
        string Description,
        string Category,
        string Shortcut,
        string ParamPreview);

    private readonly AvaloniaWorkstationHost? _host;
    private List<PaletteItem> _items = new();

    public CommandPaletteDialog()
    {
        InitializeComponent();
    }

    public CommandPaletteDialog(AvaloniaWorkstationHost host) : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        var projLabel = host.ActiveProject is not null ? $"Project: {host.ActiveProject.Name}" : "No active project";
        ContextText.Text = $"Route: {host.ActiveRoute}  ·  {projLabel}";

        SearchBox.AddHandler(KeyDownEvent, SearchBox_PreviewKeyDown, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            RefreshResults("");
            SearchBox.Focus();
        };
    }

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        RefreshResults(SearchBox.Text ?? "");
    }

    private void RefreshResults(string query)
    {
        if (_host is null) return;
        Dictionary<string, Core.Models.CommandUsageStat>? usage = null;
        try { usage = _host.Db.GetCommandUsageStats(); } catch { }

        var matches = _host.Commands.Search(
            query,
            _host.ActiveProject,
            _host.ActiveRoute,
            usage,
            maxResults: 30);

        _items = matches.Select(m => new PaletteItem(
            Match: m,
            DisplayName: m.Descriptor.DisplayName,
            Description: m.Descriptor.Description,
            Category: m.Descriptor.Category,
            Shortcut: m.Descriptor.DefaultShortcut ?? "",
            ParamPreview: !string.IsNullOrWhiteSpace(m.ExtractedFirstParam)
                ? $"→ {m.ExtractedFirstParam}"
                : "")).ToList();

        ResultsList.ItemsSource = _items;
        if (_items.Count > 0)
            ResultsList.SelectedIndex = 0;

        CountText.Text = $"{_items.Count} command{(_items.Count == 1 ? "" : "s")}";
    }

    private void SearchBox_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close(false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Down)
        {
            if (_items.Count > 0)
            {
                var next = Math.Min(_items.Count - 1, ResultsList.SelectedIndex + 1);
                ResultsList.SelectedIndex = next;
                ResultsList.ScrollIntoView(_items[next]);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up)
        {
            if (_items.Count > 0)
            {
                var prev = Math.Max(0, ResultsList.SelectedIndex - 1);
                ResultsList.SelectedIndex = prev;
                ResultsList.ScrollIntoView(_items[prev]);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            _ = ExecuteSelectedAsync();
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            Close(false);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            _ = ExecuteSelectedAsync();
            e.Handled = true;
        }
    }

    private void ResultsList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        _ = ExecuteSelectedAsync();
    }

    private async Task ExecuteSelectedAsync()
    {
        if (_host is null) return;
        if (ResultsList.SelectedItem is not PaletteItem selected)
            return;

        var desc = selected.Match.Descriptor;
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (desc.Parameters.Count > 0 && !string.IsNullOrWhiteSpace(selected.Match.ExtractedFirstParam))
        {
            parameters[desc.Parameters[0].Name] = selected.Match.ExtractedFirstParam!;
        }

        Close(true);
        try
        {
            await _host.ExecuteCommandAsync(desc.Id, parameters, _host.ActiveProject).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _host.NotifyToast(DevCtl.Core.Security.SecretRedactor.Redact(ex.Message), "danger");
        }
    }
}
