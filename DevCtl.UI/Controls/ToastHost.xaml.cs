using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DevCtl.UI.Motion;
using DevCtl.UI.ViewModels;

namespace DevCtl.UI.Controls;

public enum ToastKind { Info, Success, Warning, Danger }

public partial class ToastHost : UserControl
{
    private static readonly DropShadowEffect SharedToastShadow = CreateFrozenShadow();

    private static DropShadowEffect CreateFrozenShadow()
    {
        var fx = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 4, Opacity = 0.38, Color = Colors.Black };
        fx.Freeze();
        return fx;
    }

    public ToastHost()
    {
        InitializeComponent();
    }

    public void Show(string message, ToastKind kind = ToastKind.Info, int durationMs = 3200, string? actionLabel = null, Action? action = null)
    {
        Dispatcher.Invoke(() => _ = ShowAsync(message, kind, durationMs, actionLabel, action));
    }

    private async Task ShowAsync(string message, ToastKind kind, int durationMs, string? actionLabel, Action? action)
    {
        // Stop the evicted toast's DispatcherTimer immediately so detached borders never keep ticking
        while (ToastList.Items.Count >= 4)
        {
            if (ToastList.Items[0] is Border oldest && oldest.Tag is DispatcherTimer oldTimer)
                oldTimer.Stop();
            ToastList.Items.RemoveAt(0);
        }

        var accentKey = kind switch
        {
            ToastKind.Success => "Semantic.Success",
            ToastKind.Warning => "Semantic.Warning",
            ToastKind.Danger => "Semantic.Danger",
            _ => "Accent.Forge"
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };

        var card = new Border
        {
            Background = UiRes.Brush("Surface.Raised"),
            BorderBrush = UiRes.Brush("Border.Strong"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 8),
            MinWidth = 270,
            MaxWidth = 400,
            Opacity = 0,
            RenderTransform = new TranslateTransform(0, 10),
            Effect = SharedToastShadow,
            Tag = timer
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3.5) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var stripe = new Border
        {
            Background = UiRes.Brush(accentKey),
            CornerRadius = new CornerRadius(6, 0, 0, 6)
        };
        Grid.SetColumn(stripe, 0);
        grid.Children.Add(stripe);

        var dismissed = false;

        async Task DismissAsync()
        {
            if (dismissed) return;
            dismissed = true;
            timer.Stop();
            try
            {
                await MotionService.FadeAndSlideYAsync(card, 1, 0, 0, 8, 140);
            }
            catch { }
            ToastList.Items.Remove(card);
        }

        var dock = new DockPanel { Margin = new Thickness(11, 9, 8, 9) };

        var closeBtn = new Button
        {
            Content = "✕",
            Style = Application.Current?.Resources["BtnGhost"] as Style,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2, 6, 2),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "Dismiss notification"
        };
        DockPanel.SetDock(closeBtn, Dock.Right);
        closeBtn.Click += async (_, _) => await DismissAsync();
        dock.Children.Add(closeBtn);

        if (!string.IsNullOrEmpty(actionLabel) && action is not null)
        {
            var btn = new Button
            {
                Content = actionLabel,
                Style = Application.Current?.Resources["BtnSecondary"] as Style,
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(btn, Dock.Right);
            btn.Click += async (_, _) =>
            {
                try { action(); } catch { }
                await DismissAsync();
            };
            dock.Children.Add(btn);
        }

        dock.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = UiRes.Brush("Text.Primary"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });

        Grid.SetColumn(dock, 1);
        grid.Children.Add(dock);
        card.Child = grid;
        ToastList.Items.Add(card);

        await MotionService.FadeAndSlideYAsync(card, 0, 1, 12, 0, 180);
        timer.Tick += async (_, _) =>
        {
            try { await DismissAsync(); } catch { }
        };
        if (!dismissed && ToastList.Items.Contains(card))
            timer.Start();
    }
}
