using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DevCtl.UI.Windows;

public sealed class PaletteItem
{
    public required string Category { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public string Keywords { get; init; } = "";
    public required Action Execute { get; init; }
}

public partial class CommandPaletteWindow : Window
{
    private readonly IReadOnlyList<PaletteItem> _allItems;
    private bool _executed;

    public CommandPaletteWindow(IReadOnlyList<PaletteItem> items)
    {
        _allItems = items;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Filter("");
            TxtQuery.Focus();
        };
    }

    private void Filter(string query)
    {
        var q = (query ?? "").Trim();
        var matches = string.IsNullOrEmpty(q)
            ? _allItems.Take(25).ToList()
            : _allItems.Where(i =>
                    i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    i.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    i.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(30)
                .ToList();

        LstResults.ItemsSource = matches;
        TxtCount.Text = $"{matches.Count} command(s)";
        if (matches.Count > 0) LstResults.SelectedIndex = 0;
    }

    private void TxtQuery_TextChanged(object sender, TextChangedEventArgs e) => Filter(TxtQuery.Text);

    private void RunSelected()
    {
        if (_executed) return;
        if (LstResults.SelectedItem is PaletteItem item)
        {
            _executed = true;
            Close();
            item.Execute();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            RunSelected();
        }
        else if (e.Key == Key.Down && LstResults.Items.Count > 0)
        {
            e.Handled = true;
            LstResults.SelectedIndex = Math.Min(LstResults.Items.Count - 1, LstResults.SelectedIndex + 1);
            LstResults.ScrollIntoView(LstResults.SelectedItem);
        }
        else if (e.Key == Key.Up && LstResults.Items.Count > 0)
        {
            e.Handled = true;
            LstResults.SelectedIndex = Math.Max(0, LstResults.SelectedIndex - 1);
            LstResults.ScrollIntoView(LstResults.SelectedItem);
        }
    }

    private void LstResults_MouseDoubleClick(object sender, MouseButtonEventArgs e) => RunSelected();
    private void LstResults_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (LstResults.SelectedItem is PaletteItem) RunSelected();
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (!_executed)
        {
            try { Close(); } catch { }
        }
    }
}
