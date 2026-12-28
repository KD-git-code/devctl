using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DevCtl.UI.Motion;

public static class MotionService
{
    public static bool Enabled { get; set; } = true;
    public static int TransitionDurationMs { get; set; } = 380;
    public static bool EffectiveEnabled => Enabled && SystemParameters.ClientAreaAnimation;

    public static int ClampDuration(int ms) => Math.Clamp(ms, 100, 900);

    public static Task FadeAsync(UIElement element, double from, double to, int? ms = null)
    {
        if (element is null) return Task.CompletedTask;
        int dur = ClampDuration(ms ?? TransitionDurationMs);
        if (!EffectiveEnabled) { element.Opacity = to; return Task.CompletedTask; }
        return AnimateDouble(element, UIElement.OpacityProperty, from, to, dur);
    }

    public static async Task FadeAndSlideYAsync(
        UIElement element,
        double fromOpacity,
        double toOpacity,
        double fromY,
        double toY,
        int? ms = null)
    {
        if (element is null) return;
        int dur = ClampDuration(ms ?? TransitionDurationMs);
        var tt = EnsureTranslate(element);
        if (!EffectiveEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            element.Opacity = toOpacity;
            tt.Y = toY;
            return;
        }
        element.Opacity = fromOpacity;
        tt.Y = fromY;
        await Task.WhenAll(
            AnimateDouble(element, UIElement.OpacityProperty, fromOpacity, toOpacity, dur),
            AnimateDouble(tt, TranslateTransform.YProperty, fromY, toY, dur));
    }

    public static async Task PopInAsync(FrameworkElement element, int? ms = null)
    {
        if (element is null) return;
        int dur = ClampDuration(ms ?? Math.Min(TransitionDurationMs, 420));
        var group = EnsurePopTransform(element);
        var scale = (ScaleTransform)group.Children[0];
        var translate = (TranslateTransform)group.Children[1];

        if (!EffectiveEnabled)
        {
            element.Opacity = 1.0;
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            translate.Y = 0.0;
            return;
        }

        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.Opacity = 0.0;
        scale.ScaleX = 0.94;
        scale.ScaleY = 0.94;
        translate.Y = 10.0;

        await Task.WhenAll(
            AnimateDouble(element, UIElement.OpacityProperty, 0.0, 1.0, dur),
            AnimateDouble(scale, ScaleTransform.ScaleXProperty, 0.94, 1.0, dur),
            AnimateDouble(scale, ScaleTransform.ScaleYProperty, 0.94, 1.0, dur),
            AnimateDouble(translate, TranslateTransform.YProperty, 10.0, 0.0, dur));
    }

    public static void AnimateHeight(FrameworkElement element, double toHeight, int? ms = null)
    {
        if (element is null) return;
        int dur = ClampDuration(ms ?? Math.Min(TransitionDurationMs, 260));
        if (!EffectiveEnabled)
        {
            element.BeginAnimation(FrameworkElement.HeightProperty, null);
            element.Height = toHeight;
            return;
        }
        var current = double.IsNaN(element.Height) ? element.ActualHeight : element.Height;
        if (current <= 0 || Math.Abs(current - toHeight) < 1.0)
        {
            element.Height = toHeight;
            return;
        }
        var anim = new DoubleAnimation
        {
            From = current,
            To = toHeight,
            Duration = TimeSpan.FromMilliseconds(dur),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(FrameworkElement.HeightProperty, anim);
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

    private static TransformGroup EnsurePopTransform(UIElement el)
    {
        if (el.RenderTransform is TransformGroup g && g.Children.Count == 2
            && g.Children[0] is ScaleTransform && g.Children[1] is TranslateTransform)
            return g;

        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(1.0, 1.0));
        group.Children.Add(new TranslateTransform(0.0, 0.0));
        el.RenderTransform = group;
        return group;
    }

    private static Task AnimateDouble(DependencyObject target, DependencyProperty dp, double from, double to, int ms)
    {
        var tcs = new TaskCompletionSource();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(Math.Max(1, ms)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) => tcs.TrySetResult();

        if (target is UIElement uie) uie.BeginAnimation(dp, anim);
        else if (target is Animatable animatable) animatable.BeginAnimation(dp, anim);
        else tcs.TrySetResult();

        return tcs.Task;
    }
}
