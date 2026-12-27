using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DevCtl.UI.Motion;

namespace DevCtl.UI.Controls;

public enum ToastKind { Info, Success, Warning, Danger }

public partial class ToastHost : UserControl
{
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
        while (ToastList.Items.Count >= 4)
            ToastList.Items.RemoveAt(0);

        var accentKey = kind switch
        {
            ToastKind.Success => "Theme.Success",
            ToastKind.Warning => "Theme.Warning",
            ToastKind.Danger => "Theme.Danger",
            _ => "Theme.Accent"
        };

        var card = new Border
        {
            Background = Res("Theme.SurfaceElevated", Brushes.DimGray),
            BorderBrush = Res("Theme.Border", Brushes.Gray),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 8),
            MinWidth = 260,
            MaxWidth = 380,
            Opacity = 0,
            RenderTransform = new TranslateTransform(0, 12),
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 4, Opacity = 0.34, Color = Colors.Black }
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var stripe = new Border
        {
            Background = Res(accentKey, Brushes.Teal),
            CornerRadius = new CornerRadius(10, 0, 0, 10)
        };
        Grid.SetColumn(stripe, 0);
        grid.Children.Add(stripe);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };
        var dismissed = false;

        async Task DismissAsync()
        {
            if (dismissed) return;
            dismissed = true;
            timer.Stop();
            await MotionService.FadeAndSlideYAsync(card, 1, 0, 0, 8, 140);
            ToastList.Items.Remove(card);
        }

        var dock = new DockPanel { Margin = new Thickness(12, 10, 12, 10) };
        if (!string.IsNullOrEmpty(actionLabel) && action is not null)
        {
            var btn = new Button
            {
                Content = actionLabel,
                Style = Application.Current?.Resources["BtnSecondary"] as Style,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                Margin = new Thickness(10, 0, 0, 0)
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
            Foreground = Res("Theme.TextPrimary", Brushes.White),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        });

        Grid.SetColumn(dock, 1);
        grid.Children.Add(dock);
        card.Child = grid;
        ToastList.Items.Add(card);

        await MotionService.FadeAndSlideYAsync(card, 0, 1, 12, 0, 180);
        timer.Tick += async (_, _) => await DismissAsync();
        timer.Start();
    }

    private static Brush Res(string key, Brush fallback)
        => Application.Current?.Resources[key] as Brush ?? fallback;
}
