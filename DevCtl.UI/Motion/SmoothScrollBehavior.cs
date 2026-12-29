using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DevCtl.UI.Motion;

/// <summary>
/// Attached smooth vertical mouse-wheel scrolling behavior for WPF <see cref="ScrollViewer"/>.
/// Uses exponential frame-delta easing on <see cref="CompositionTarget.Rendering"/> and
/// immediately unhooks when settled or unloaded (0% idle CPU).
/// </summary>
public static class SmoothScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScrollBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached(
            "State",
            typeof(ScrollState),
            typeof(SmoothScrollBehavior),
            new PropertyMetadata(null));

    // Crisp, low-friction glide (~114 px per standard 120-delta notch)
    private const double WheelStepFactor = 0.95;
    private const double SmoothingRate = 16.0;
    private const double SettleThresholdPx = 0.35;

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;

        if ((bool)e.NewValue)
        {
            sv.PreviewMouseWheel += OnPreviewMouseWheel;
            sv.ScrollChanged += OnScrollChanged;
            sv.Unloaded += OnUnloaded;
        }
        else
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.ScrollChanged -= OnScrollChanged;
            sv.Unloaded -= OnUnloaded;
            StopAnimation(sv);
        }
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv)
            StopAnimation(sv);
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        if (!MotionService.EffectiveEnabled || Keyboard.Modifiers == ModifierKeys.Control)
            return;

        double maxOffset = sv.ScrollableHeight;
        if (maxOffset <= 0.1)
            return;

        var state = GetOrCreateState(sv);

        double baseOffset = state.IsAnimating ? state.TargetOffset : sv.VerticalOffset;
        double delta = -e.Delta * WheelStepFactor;

        // Nested ScrollViewer handoff: when already at top/bottom edge and scrolling further out,
        // let the wheel event bubble to an enclosing ScrollViewer.
        bool scrollingUp = delta < 0;
        bool scrollingDown = delta > 0;
        if (!state.IsAnimating &&
            ((scrollingUp && sv.VerticalOffset <= 0.1) ||
             (scrollingDown && sv.VerticalOffset >= maxOffset - 0.1)))
        {
            return;
        }

        double nextTarget = Math.Clamp(baseOffset + delta, 0.0, maxOffset);
        if (Math.Abs(nextTarget - sv.VerticalOffset) < SettleThresholdPx && !state.IsAnimating)
        {
            e.Handled = true;
            return;
        }

        state.TargetOffset = nextTarget;
        if (!state.IsAnimating)
        {
            state.CurrentOffset = sv.VerticalOffset;
            state.LastAppliedOffset = sv.VerticalOffset;
            state.LastTimestamp = Stopwatch.GetTimestamp();
            state.IsAnimating = true;
            CompositionTarget.Rendering += state.RenderingHandler;
        }

        e.Handled = true;
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        if (sv.GetValue(StateProperty) is not ScrollState state) return;
        if (!state.IsAnimating) return;

        // WPF raises ScrollChanged asynchronously on the layout pass AFTER ScrollToVerticalOffset().
        // Only cancel smooth glide if the new VerticalOffset diverges meaningfully from our own
        // programmatic offset (e.g., user grabbed the scrollbar thumb or programmatic ScrollToEnd).
        if (Math.Abs(e.VerticalChange) > 0.1 &&
            Math.Abs(e.VerticalOffset - state.LastAppliedOffset) > 6.0 &&
            Math.Abs(e.VerticalOffset - state.CurrentOffset) > 6.0)
        {
            StopAnimation(sv);
        }
    }

    private static void OnRenderingTick(ScrollViewer sv, ScrollState state)
    {
        if (!state.IsAnimating)
            return;

        if (!MotionService.EffectiveEnabled || !sv.IsLoaded)
        {
            double finalTarget = Math.Clamp(state.TargetOffset, 0.0, sv.ScrollableHeight);
            StopAnimation(sv);
            sv.ScrollToVerticalOffset(finalTarget);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = (now - state.LastTimestamp) / (double)Stopwatch.Frequency;
        state.LastTimestamp = now;
        dt = Math.Clamp(dt, 0.001, 0.05);

        double maxOffset = sv.ScrollableHeight;
        double target = Math.Clamp(state.TargetOffset, 0.0, maxOffset);
        state.TargetOffset = target;

        double diff = target - state.CurrentOffset;
        if (Math.Abs(diff) < SettleThresholdPx)
        {
            state.CurrentOffset = target;
            state.LastAppliedOffset = target;
            sv.ScrollToVerticalOffset(target);
            StopAnimation(sv);
            return;
        }

        double alpha = 1.0 - Math.Exp(-SmoothingRate * dt);
        state.CurrentOffset += diff * alpha;
        state.LastAppliedOffset = state.CurrentOffset;
        sv.ScrollToVerticalOffset(state.CurrentOffset);
    }

    private static void StopAnimation(ScrollViewer sv)
    {
        if (sv.GetValue(StateProperty) is not ScrollState state) return;
        if (!state.IsAnimating) return;

        state.IsAnimating = false;
        CompositionTarget.Rendering -= state.RenderingHandler;
    }

    private static ScrollState GetOrCreateState(ScrollViewer sv)
    {
        if (sv.GetValue(StateProperty) is ScrollState existing)
            return existing;

        var state = new ScrollState();
        state.RenderingHandler = (_, _) => OnRenderingTick(sv, state);
        sv.SetValue(StateProperty, state);
        return state;
    }

    private sealed class ScrollState
    {
        public bool IsAnimating;
        public double CurrentOffset;
        public double LastAppliedOffset;
        public double TargetOffset;
        public long LastTimestamp;
        public EventHandler RenderingHandler = null!;
    }
}
