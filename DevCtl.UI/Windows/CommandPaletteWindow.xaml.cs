using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevCtl.Core.Commands;
using DevCtl.Core.Models;
using DevCtl.Core.Security;
using DevCtl.Infrastructure;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Windows;

public sealed class PaletteRowVm
{
    public required string Category { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public string? CommandId { get; init; }
    public DevCommandDescriptor? Descriptor { get; init; }
    public string? ExtractedParam { get; init; }
    public Action? DirectExecute { get; init; }
    public string Shortcut { get; init; } = "";
    public CommandRiskLevel? Risk { get; init; }
    public int UseCount { get; init; }

    public Visibility ShortcutVis => string.IsNullOrEmpty(Shortcut) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RiskVis => Risk.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ParamHintVis => !string.IsNullOrWhiteSpace(ExtractedParam) && Descriptor?.Parameters.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ParamHint => Descriptor?.Parameters.Count > 0 && !string.IsNullOrWhiteSpace(ExtractedParam)
        ? $"→ {Descriptor.Parameters[0].Name}={ExtractedParam}" : "";
    public Visibility MruVis => UseCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string MruLabel => $"{UseCount}×";

    public string RiskLabel => Risk switch
    {
        CommandRiskLevel.Destructive => "DESTRUCTIVE",
        CommandRiskLevel.Mutating => "WRITE",
        CommandRiskLevel.ReadOnly => "READ",
        _ => ""
    };
    public Brush RiskBg => Risk switch
    {
        CommandRiskLevel.Destructive => UiRes.Brush("Semantic.DangerSoft"),
        CommandRiskLevel.Mutating => UiRes.Brush("Semantic.WarningSoft"),
        _ => UiRes.Brush("Surface.Sunken")
    };
    public Brush RiskFg => Risk switch
    {
        CommandRiskLevel.Destructive => UiRes.Brush("Semantic.Danger"),
        CommandRiskLevel.Mutating => UiRes.Brush("Semantic.Warning"),
        _ => UiRes.Brush("Text.Muted")
    };
}

public partial class CommandPaletteWindow : Window
{
    private readonly WorkstationState _state;
    private readonly Dictionary<string, CommandUsageStat> _usageStats;
    private bool _executed;
    private bool _isDragging;
    private DevCommandDescriptor? _pendingParamCmd;

    public CommandPaletteWindow(WorkstationState state)
    {
        _state = state;
        _usageStats = state.Db.GetCommandUsageStats();
        InitializeComponent();
        PaletteCard.Opacity = 0;

        // Contextual header pill, stripe & ambient tint
        if (_state.ActiveProject is not null)
        {
            TxtContext.Text = $"CONTEXT · VECTOR // {_state.ActiveProject.Name.ToUpperInvariant()}";
            TxtContext.Foreground = UiRes.Brush("Accent.Vector");
            ContextPill.Background = UiRes.Brush("Accent.VectorSoft");
            ContextPill.BorderBrush = UiRes.Brush("Accent.VectorBorder");
            PaletteStripe.Background = UiRes.Brush("Accent.VectorStripe");
            PaletteWash.Background = UiRes.Brush("Surface.VectorAmbientWash");
        }
        else if (_state.ActiveRoute is "Doctor" or "Audit")
        {
            TxtContext.Text = $"CONTEXT · MERIDIAN // {_state.ActiveRoute.ToUpperInvariant()}";
            TxtContext.Foreground = UiRes.Brush("Accent.Meridian");
            ContextPill.Background = UiRes.Brush("Accent.MeridianSoft");
            ContextPill.BorderBrush = UiRes.Brush("Accent.MeridianBorder");
            PaletteStripe.Background = UiRes.Brush("Accent.MeridianStripe");
            PaletteWash.Background = UiRes.Brush("Surface.MeridianAmbientWash");
        }
        else
        {
            TxtContext.Text = $"CONTEXT · FORGE // {_state.ActiveRoute.ToUpperInvariant()}";
        }

        Loaded += async (_, _) =>
        {
            Filter("", animateResize: false);
            await MotionService.PopInAsync(PaletteCard);
            TxtQuery.Focus();
        };
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _isDragging = true;
            try { DragMove(); } finally { _isDragging = false; }
        }
    }

    private void UpdateSmoothHeight(int rowCount, bool paramOpen)
    {
        var visibleRows = Math.Clamp(rowCount, 1, 7);
        double target = 165 + (visibleRows * 52) + (paramOpen ? 128 : 0);
        target = Math.Clamp(target, 250, 560);
        MotionService.AnimateHeight(this, target);
    }

    private void Filter(string query, bool animateResize = true)
    {
        var q = (query ?? "").Trim();
        var rows = new List<PaletteRowVm>();

        // 1. Universal Command Registry matches (context-boosted + MRU + trailing-token extraction)
        var cmdMatches = _state.Commands.Search(q, _state.ActiveProject, _state.ActiveRoute, _usageStats, maxResults: 22);
        foreach (var m in cmdMatches)
        {
            var d = m.Descriptor;
            rows.Add(new PaletteRowVm
            {
                Category = m.IsContextBoosted && d.RequiresProjectContext ? "Active Repo" : d.Category,
                Title = d.DisplayName,
                Subtitle = $"{d.Id} · {d.Description}",
                CommandId = d.Id,
                Descriptor = d,
                ExtractedParam = m.ExtractedFirstParam,
                Shortcut = d.DefaultShortcut ?? "",
                Risk = d.Risk,
                UseCount = m.UseCount
            });
        }

        // 2. Quick Vector project jumps
        var projMatches = _state.Projects
            .Where(p => string.IsNullOrEmpty(q)
                        || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || p.StackLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || p.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(string.IsNullOrEmpty(q) ? 5 : 10);

        foreach (var p in projMatches)
        {
            var proj = p;
            rows.Add(new PaletteRowVm
            {
                Category = proj.IsArchived ? "Archived" : "Vector",
                Title = $"Open Vector: {proj.Name}",
                Subtitle = $"{proj.StackLabel} · {(proj.Git.IsGitRepo ? proj.Git.Branch : "no git")} · {proj.TrustState}",
                DirectExecute = () => _state.RequestOpenProject(proj)
            });
        }

        // 3. Antigravity conversations (when searching or top 4)
        var convMatches = _state.Conversations
            .Where(c => string.IsNullOrEmpty(q)
                        || c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || c.NormalizedWorkspacePath.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(string.IsNullOrEmpty(q) ? 3 : 8);

        foreach (var c in convMatches)
        {
            var conv = c;
            rows.Add(new PaletteRowVm
            {
                Category = "AG Chat",
                Title = conv.Title,
                Subtitle = $"{(string.IsNullOrEmpty(conv.NormalizedWorkspacePath) ? "global" : Path.GetFileName(conv.NormalizedWorkspacePath))} · {conv.StepCount} steps",
                DirectExecute = () =>
                {
                    var res = AppLauncher.OpenConversation(conv.NormalizedWorkspacePath, conv.ConversationId);
                    _state.NotifyToast(res.Message, res.Ok ? ToastKind.Success : ToastKind.Warning);
                }
            });
        }

        LstResults.ItemsSource = rows;
        TxtCount.Text = $"{rows.Count} result(s)";
        if (rows.Count > 0) LstResults.SelectedIndex = 0;
        if (animateResize) UpdateSmoothHeight(rows.Count, _pendingParamCmd is not null);
        else Height = Math.Clamp(165 + Math.Clamp(rows.Count, 1, 7) * 52, 250, 520);
    }

    private void TxtQuery_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_pendingParamCmd is null)
            Filter(TxtQuery.Text);
    }

    private void RunSelected()
    {
        if (_executed) return;
        if (LstResults.SelectedItem is not PaletteRowVm row) return;

        if (row.DirectExecute is not null)
        {
            _executed = true;
            Close();
            row.DirectExecute();
            return;
        }

        if (row.Descriptor is null) return;

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (row.Descriptor.Parameters.Count > 0)
        {
            var firstSpec = row.Descriptor.Parameters[0];
            if (!string.IsNullOrWhiteSpace(row.ExtractedParam))
            {
                // Auto-match prefix of allowed value if unique (e.g. `gsw ac` -> `academic`)
                var val = row.ExtractedParam;
                if (firstSpec.AllowedValues is { Count: > 0 })
                {
                    var prefixMatch = firstSpec.AllowedValues.FirstOrDefault(a => a.StartsWith(val, StringComparison.OrdinalIgnoreCase));
                    if (prefixMatch is not null) val = prefixMatch;
                }
                parameters[firstSpec.Name] = val;
            }
            else if (firstSpec.Required)
            {
                ShowInlineParamPrompt(row.Descriptor, firstSpec);
                return;
            }
        }

        ExecuteDescriptor(row.Descriptor, parameters);
    }

    private void ShowInlineParamPrompt(DevCommandDescriptor desc, CommandParamSpec spec)
    {
        _pendingParamCmd = desc;
        TxtParamTitle.Text = $"{desc.DisplayName} — {spec.Label}";
        TxtParamHint.Text = spec.Placeholder;
        TxtParamInput.Text = spec.DefaultValue ?? "";
        TxtParamInput.Tag = spec.Placeholder;
        PanelAllowedChips.Children.Clear();

        if (spec.AllowedValues is { Count: > 0 })
        {
            foreach (var option in spec.AllowedValues)
            {
                var opt = option;
                var btn = new Button
                {
                    Content = opt,
                    Style = Application.Current.Resources["BtnSecondary"] as Style,
                    Padding = new Thickness(10, 4, 10, 4),
                    Margin = new Thickness(0, 0, 6, 4)
                };
                btn.Click += (_, _) =>
                {
                    ExecuteDescriptor(desc, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [spec.Name] = opt
                    });
                };
                PanelAllowedChips.Children.Add(btn);
            }
        }
        else if (spec.Name.Equals("project", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var p in _state.Projects.Where(x => !x.IsArchived).Take(8))
            {
                var projName = p.Name;
                var btn = new Button
                {
                    Content = projName,
                    Style = Application.Current.Resources["BtnGhost"] as Style,
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 0, 6, 4),
                    FontSize = 11
                };
                btn.Click += (_, _) =>
                {
                    ExecuteDescriptor(desc, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [spec.Name] = projName
                    });
                };
                PanelAllowedChips.Children.Add(btn);
            }
        }

        ParamPromptPanel.Visibility = Visibility.Visible;
        UpdateSmoothHeight(LstResults.Items.Count, paramOpen: true);
        TxtParamInput.Focus();
        TxtParamInput.SelectAll();
    }

    private void SubmitInlineParam()
    {
        if (_pendingParamCmd is null || _pendingParamCmd.Parameters.Count == 0) return;
        var spec = _pendingParamCmd.Parameters[0];
        var val = (TxtParamInput.Text ?? "").Trim();
        if (spec.Required && string.IsNullOrWhiteSpace(val)) return;
        ExecuteDescriptor(_pendingParamCmd, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [spec.Name] = val
        });
    }

    private void ExecuteDescriptor(DevCommandDescriptor desc, Dictionary<string, string> parameters)
    {
        _executed = true;
        Close();
        _ = _state.ExecuteCommandAsync(desc.Id, parameters);
    }

    private void BtnParamCancel_Click(object sender, RoutedEventArgs e)
    {
        _pendingParamCmd = null;
        ParamPromptPanel.Visibility = Visibility.Collapsed;
        UpdateSmoothHeight(LstResults.Items.Count, paramOpen: false);
        TxtQuery.Focus();
    }

    private void BtnParamSubmit_Click(object sender, RoutedEventArgs e) => SubmitInlineParam();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_pendingParamCmd is not null)
            {
                _pendingParamCmd = null;
                ParamPromptPanel.Visibility = Visibility.Collapsed;
                UpdateSmoothHeight(LstResults.Items.Count, paramOpen: false);
                TxtQuery.Focus();
                return;
            }
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (_pendingParamCmd is not null) SubmitInlineParam();
            else RunSelected();
        }
        else if (_pendingParamCmd is null && e.Key == Key.Down && LstResults.Items.Count > 0)
        {
            e.Handled = true;
            LstResults.SelectedIndex = Math.Min(LstResults.Items.Count - 1, LstResults.SelectedIndex + 1);
            LstResults.ScrollIntoView(LstResults.SelectedItem);
        }
        else if (_pendingParamCmd is null && e.Key == Key.Up && LstResults.Items.Count > 0)
        {
            e.Handled = true;
            LstResults.SelectedIndex = Math.Max(0, LstResults.SelectedIndex - 1);
            LstResults.ScrollIntoView(LstResults.SelectedItem);
        }
    }

    private void LstResults_MouseDoubleClick(object sender, MouseButtonEventArgs e) => RunSelected();

    private void LstResults_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingParamCmd is null && LstResults.SelectedItem is PaletteRowVm)
            RunSelected();
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (!_executed && !_isDragging)
        {
            try { Close(); } catch { }
        }
    }
}
