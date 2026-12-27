using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DevCtl.UI.Motion;

namespace DevCtl.UI.Controls;

public partial class RingGauge : UserControl
{
    public static readonly DependencyProperty AnimatedPercentProperty =
        DependencyProperty.Register(nameof(AnimatedPercent), typeof(double), typeof(RingGauge),
            new PropertyMetadata(0.0, OnAnimatedPercentChanged));

    public double AnimatedPercent
    {
        get => (double)GetValue(AnimatedPercentProperty);
        set => SetValue(AnimatedPercentProperty, value);
    }

    public RingGauge()
    {
        InitializeComponent();
        UpdateArcGeometry(0);
    }

    public void SetMetric(string title, string valueText, string subtitle, double percent, string? centerText = null, Brush? accentBrush = null)
    {
        TxtTitle.Text = title.ToUpperInvariant();
        TxtValue.Text = valueText;
        TxtSubtitle.Text = subtitle;
        TxtCenter.Text = centerText ?? $"{Math.Round(percent)}%";

        if (accentBrush is not null)
            ArcPath.Stroke = accentBrush;
        else if (Application.Current?.Resources["Theme.Accent"] is Brush def)
            ArcPath.Stroke = def;

        var target = Math.Clamp(percent, 0, 100);
        if (MotionService.EffectiveEnabled)
        {
            var anim = new DoubleAnimation
            {
                From = AnimatedPercent,
                To = target,
                Duration = TimeSpan.FromMilliseconds(640),
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(AnimatedPercentProperty, anim);
        }
        else
        {
            BeginAnimation(AnimatedPercentProperty, null);
            AnimatedPercent = target;
            UpdateArcGeometry(target);
        }
    }

    private static void OnAnimatedPercentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RingGauge g)
            g.UpdateArcGeometry((double)e.NewValue);
    }

    private void UpdateArcGeometry(double pct)
    {
        var clamped = Math.Clamp(pct, 0, 99.9);
        if (clamped <= 0.2)
        {
            ArcPath.Data = Geometry.Empty;
            return;
        }

        const double cx = 33.0;
        const double cy = 33.0;
        const double r = 27.0;

        double angleDeg = clamped / 100.0 * 360.0;
        double startRad = -Math.PI / 2.0;
        double endRad = startRad + angleDeg * Math.PI / 180.0;

        var startPt = new Point(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        var endPt = new Point(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));

        var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
        fig.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(r, r),
            IsLargeArc = angleDeg > 180.0,
            SweepDirection = SweepDirection.Clockwise
        });

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        ArcPath.Data = geo;
    }
}
