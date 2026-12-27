using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DevCtl.UI.Motion;

public static class MotionService
{
    public static bool Enabled { get; set; } = true;
    public static bool EffectiveEnabled => Enabled && SystemParameters.ClientAreaAnimation;

    public static Task FadeAsync(UIElement element, double from, double to, int ms = 240)
    {
        if (element is null) return Task.CompletedTask;
        if (!EffectiveEnabled) { element.Opacity = to; return Task.CompletedTask; }
        return AnimateDouble(element, UIElement.OpacityProperty, from, to, ms);
    }

    public static async Task FadeAndSlideYAsync(UIElement element, double fromOpacity, double toOpacity, double fromY, double toY, int ms = 320)
    {
        if (element is null) return;
        var tt = EnsureTranslate(element);
        if (!EffectiveEnabled)
        {
            element.Opacity = toOpacity;
            tt.Y = toY;
            return;
        }
        await Task.WhenAll(
            AnimateDouble(element, UIElement.OpacityProperty, fromOpacity, toOpacity, ms),
            AnimateDouble(tt, TranslateTransform.YProperty, fromY, toY, ms));
    }

    public static Task AnimateWidthAsync(FrameworkElement element, double from, double to, int ms = 260)
    {
        if (element is null) return Task.CompletedTask;
        if (!EffectiveEnabled)
        {
            element.BeginAnimation(FrameworkElement.WidthProperty, null);
            element.Width = to;
            return Task.CompletedTask;
        }
        return AnimateDouble(element, FrameworkElement.WidthProperty, from, to, ms);
    }

    private static TranslateTransform EnsureTranslate(UIElement el)
    {
        if (el.RenderTransform is TranslateTransform existing) return existing;
        var tt = new TranslateTransform();
        el.RenderTransform = tt;
        return tt;
    }

    private static Task AnimateDouble(DependencyObject target, DependencyProperty dp, double from, double to, int ms)
    {
        var tcs = new TaskCompletionSource();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(Math.Max(1, ms)),
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) => tcs.TrySetResult();

        if (target is UIElement uie) uie.BeginAnimation(dp, anim);
        else if (target is Animatable animatable) animatable.BeginAnimation(dp, anim);
        else tcs.TrySetResult();

        return tcs.Task;
    }
}
