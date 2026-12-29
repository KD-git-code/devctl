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

        // Clear residual RenderTransform after landing so text stays 100% razor-sharp ClearType!
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1.0;
        element.RenderTransform = Transform.Identity;
    }

    public static Task AnimateHeightAsync(FrameworkElement element, double fromHeight, double toHeight, int? ms = null)
    {
        if (element is null) return Task.CompletedTask;
        int dur = ClampDuration(ms ?? Math.Min(TransitionDurationMs, 260));
        if (!EffectiveEnabled)
        {
            element.BeginAnimation(FrameworkElement.HeightProperty, null);
            element.Height = toHeight;
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource();
        element.Height = fromHeight;
        var anim = new DoubleAnimation
        {
            From = fromHeight,
            To = toHeight,
            Duration = TimeSpan.FromMilliseconds(dur),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) =>
        {
            element.Height = toHeight;
            tcs.TrySetResult();
        };
        element.BeginAnimation(FrameworkElement.HeightProperty, anim);
        return tcs.Task;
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
        var tcs = new TaskCompletionSource();
        element.Width = from;
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(Math.Max(1, ms)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) =>
        {
            element.Width = to;
            tcs.TrySetResult();
        };
        element.BeginAnimation(FrameworkElement.WidthProperty, anim);
        return tcs.Task;
    }

    /// <summary>
    /// Smooth directional carousel transition between two full-viewport Observatory decks.
    /// direction: +1 slides incoming from right -> center (outgoing center -> left); -1 reverses.
    /// </summary>
    public static async Task CarouselSlideAsync(
        FrameworkElement? outgoing,
        FrameworkElement incoming,
        int direction,
        int? ms = null)
    {
        if (incoming is null) return;
        int dur = ClampDuration(ms ?? Math.Max(TransitionDurationMs, 340));
        double dir = direction >= 0 ? 1.0 : -1.0;

        var inGroup = EnsurePopTransform(incoming);
        var inScale = (ScaleTransform)inGroup.Children[0];
        var inTrans = (TranslateTransform)inGroup.Children[1];

        if (!EffectiveEnabled)
        {
            if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
                outgoing.Visibility = Visibility.Collapsed;
            incoming.Visibility = Visibility.Visible;
            incoming.Opacity = 1.0;
            inScale.ScaleX = 1.0;
            inScale.ScaleY = 1.0;
            inTrans.X = 0.0;
            inTrans.Y = 0.0;
            return;
        }

        incoming.RenderTransformOrigin = new Point(0.5, 0.5);
        incoming.Opacity = 0.0;
        inScale.ScaleX = 0.985;
        inScale.ScaleY = 0.985;
        inTrans.X = 56.0 * dir;
        inTrans.Y = 0.0;
        incoming.Visibility = Visibility.Visible;

        var tasks = new List<Task>
        {
            AnimateDouble(incoming, UIElement.OpacityProperty, 0.0, 1.0, dur),
            AnimateDouble(inTrans, TranslateTransform.XProperty, 56.0 * dir, 0.0, dur),
            AnimateDouble(inScale, ScaleTransform.ScaleXProperty, 0.985, 1.0, dur),
            AnimateDouble(inScale, ScaleTransform.ScaleYProperty, 0.985, 1.0, dur)
        };

        if (outgoing is not null && !ReferenceEquals(outgoing, incoming) && outgoing.Visibility == Visibility.Visible)
        {
            var outGroup = EnsurePopTransform(outgoing);
            var outScale = (ScaleTransform)outGroup.Children[0];
            var outTrans = (TranslateTransform)outGroup.Children[1];
            outgoing.RenderTransformOrigin = new Point(0.5, 0.5);

            int outDur = Math.Max(140, (int)(dur * 0.72));
            tasks.Add(AnimateDouble(outgoing, UIElement.OpacityProperty, outgoing.Opacity, 0.0, outDur));
            tasks.Add(AnimateDouble(outTrans, TranslateTransform.XProperty, 0.0, -42.0 * dir, outDur));
            tasks.Add(AnimateDouble(outScale, ScaleTransform.ScaleXProperty, 1.0, 0.985, outDur));
            tasks.Add(AnimateDouble(outScale, ScaleTransform.ScaleYProperty, 1.0, 0.985, outDur));
        }

        await Task.WhenAll(tasks);

        if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
        {
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1.0;
            var outGroup = EnsurePopTransform(outgoing);
            ((ScaleTransform)outGroup.Children[0]).ScaleX = 1.0;
            ((ScaleTransform)outGroup.Children[0]).ScaleY = 1.0;
            ((TranslateTransform)outGroup.Children[1]).X = 0.0;
        }
    }

    public static void RotateTo(RotateTransform rotate, double toAngle, int? ms = null)
    {
        if (rotate is null) return;
        int dur = ClampDuration(ms ?? Math.Max(TransitionDurationMs, 340));
        if (!EffectiveEnabled)
        {
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = toAngle;
            return;
        }
        var anim = new DoubleAnimation
        {
            To = toAngle,
            Duration = TimeSpan.FromMilliseconds(dur),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        rotate.BeginAnimation(RotateTransform.AngleProperty, anim);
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
