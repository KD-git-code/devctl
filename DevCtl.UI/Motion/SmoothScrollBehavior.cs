using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DevCtl.UI.Motion;

public static class SmoothScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(SmoothScrollBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached("State", typeof(ScrollState), typeof(SmoothScrollBehavior));

    private sealed class ScrollState
    {
        public double TargetOffset;
        public bool IsAnimating;
        public EventHandler? RenderHandler;
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;
        if ((bool)e.NewValue)
        {
            sv.PreviewMouseWheel += OnPreviewMouseWheel;
            sv.Unloaded += OnUnloaded;
        }
        else
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.Unloaded -= OnUnloaded;
            StopAnimation(sv);
        }
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv) StopAnimation(sv);
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.ScrollableHeight <= 0) return;
        // Never apply pixel-based smooth scroll to item-based virtualized ScrollViewers (causes rounding lock!)
        if (sv.CanContentScroll) return;
        if (!MotionService.EffectiveEnabled) return;

        if (e.OriginalSource is DependencyObject src)
        {
            var cur = src;
            while (cur is not null && cur != sv)
            {
                if (cur is ScrollViewer inner && inner.ScrollableHeight > 0) return;
                cur = VisualTreeHelper.GetParent(cur);
            }
        }

        e.Handled = true;
        var state = sv.GetValue(StateProperty) as ScrollState;
        if (state is null)
        {
            state = new ScrollState { TargetOffset = sv.VerticalOffset };
            sv.SetValue(StateProperty, state);
        }

        if (!state.IsAnimating) state.TargetOffset = sv.VerticalOffset;
        state.TargetOffset = Math.Clamp(state.TargetOffset - e.Delta * 0.68, 0, sv.ScrollableHeight);

        if (!state.IsAnimating)
        {
            state.IsAnimating = true;
            state.RenderHandler = (_, _) =>
            {
                var cur = sv.VerticalOffset;
                var diff = state.TargetOffset - cur;
                if (Math.Abs(diff) < 0.6)
                {
                    sv.ScrollToVerticalOffset(state.TargetOffset);
                    StopAnimation(sv);
                    return;
                }
                sv.ScrollToVerticalOffset(cur + diff * 0.22);
            };
            CompositionTarget.Rendering += state.RenderHandler;
        }
    }

    private static void StopAnimation(ScrollViewer sv)
    {
        if (sv.GetValue(StateProperty) is ScrollState { IsAnimating: true } st)
        {
            st.IsAnimating = false;
            if (st.RenderHandler is not null)
            {
                CompositionTarget.Rendering -= st.RenderHandler;
                st.RenderHandler = null;
            }
        }
    }
}
