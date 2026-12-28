using System.Windows;
using System.Windows.Media;
using DevCtl.Core.Models;

namespace DevCtl.UI.Controls;

/// <summary>
/// Lightweight native WPF DrawingContext element rendering one row's vertical Git DAG lanes,
/// Bezier branch forks/merges, and HEAD/merge commit markers inside a virtualized ListBox.
/// </summary>
public sealed class GitCommitLaneCell : FrameworkElement
{
    private const double LaneSpacing = 14.0;
    private const double LeftMargin = 10.0;

    // Restrained Forge / Vector / Meridian lane palette (never neon)
    private static readonly Pen[] LanePens =
    {
        MakePen("#D2865C", 1.8), // Brushed Copper
        MakePen("#74A1C8", 1.8), // Steel-Blue
        MakePen("#59AFA7", 1.8), // Mineral Teal
        MakePen("#E3AE54", 1.8), // Warm Gold
        MakePen("#62AC7A", 1.8), // Sage Green
        MakePen("#B084C1", 1.8)  // Muted Lavender
    };

    private static readonly Brush[] NodeFills =
    {
        MakeBrush("#D2865C"),
        MakeBrush("#74A1C8"),
        MakeBrush("#59AFA7"),
        MakeBrush("#E3AE54"),
        MakeBrush("#62AC7A"),
        MakeBrush("#B084C1")
    };

    private static readonly Brush HeadHaloBrush = MakeBrush("#40D2865C");
    private static readonly Brush CoreCutoutBrush = MakeBrush("#17161A");
    private static readonly Pen NodeStrokePen = MakePen("#131214", 1.6);

    public static readonly DependencyProperty CommitNodeProperty = DependencyProperty.Register(
        nameof(CommitNode),
        typeof(GitCommitNode),
        typeof(GitCommitLaneCell),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public GitCommitNode? CommitNode
    {
        get => (GitCommitNode?)GetValue(CommitNodeProperty);
        set => SetValue(CommitNodeProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var lanes = Math.Clamp(CommitNode?.MaxActiveLanes ?? 1, 1, 7);
        double w = LeftMargin + (lanes * LaneSpacing) + 6;
        return new Size(Math.Max(34, w), double.IsInfinity(availableSize.Height) ? 46 : availableSize.Height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var node = CommitNode;
        if (node is null) return;

        double h = ActualHeight > 0 ? ActualHeight : 46;
        double midY = h / 2.0;

        // 1. Incoming vertical rails (top -> center)
        if (node.IncomingLanes is not null)
        {
            foreach (var l in node.IncomingLanes)
            {
                if (l >= 7) continue;
                double x = LaneX(l);
                var pen = LanePens[l % LanePens.Length];
                dc.DrawLine(pen, new Point(x, 0), new Point(x, l == node.LaneIndex ? midY : h));
            }
        }

        // 2. Outgoing links (center -> bottom) with smooth Bezier curves for forks/merges
        if (node.OutgoingLinks is not null)
        {
            foreach (var link in node.OutgoingLinks)
            {
                if (link.FromLane >= 7 || link.ToLane >= 7) continue;
                double x1 = LaneX(link.FromLane);
                double x2 = LaneX(link.ToLane);
                var pen = LanePens[link.ColorIndex % LanePens.Length];

                if (link.FromLane == link.ToLane)
                {
                    dc.DrawLine(pen, new Point(x1, midY), new Point(x2, h));
                }
                else
                {
                    var fig = new PathFigure { StartPoint = new Point(x1, midY), IsClosed = false };
                    fig.Segments.Add(new BezierSegment(
                        new Point(x1, midY + (h - midY) * 0.65),
                        new Point(x2, midY + (h - midY) * 0.35),
                        new Point(x2, h),
                        isStroked: true));
                    var geo = new PathGeometry(new[] { fig });
                    dc.DrawGeometry(null, pen, geo);
                }
            }
        }

        // 3. Commit node marker
        double cx = LaneX(Math.Min(node.LaneIndex, 6));
        var center = new Point(cx, midY);
        var fill = NodeFills[node.ColorIndex % NodeFills.Length];

        if (node.IsHead)
        {
            dc.DrawEllipse(HeadHaloBrush, null, center, 8.5, 8.5);
            dc.DrawEllipse(fill, NodeStrokePen, center, 5.2, 5.2);
            dc.DrawEllipse(CoreCutoutBrush, null, center, 2.0, 2.0);
        }
        else if (node.IsMerge)
        {
            dc.DrawEllipse(CoreCutoutBrush, LanePens[node.ColorIndex % LanePens.Length], center, 4.8, 4.8);
            dc.DrawEllipse(fill, null, center, 2.1, 2.1);
        }
        else
        {
            dc.DrawEllipse(fill, NodeStrokePen, center, 4.2, 4.2);
        }
    }

    private static double LaneX(int lane) => LeftMargin + (lane * LaneSpacing);

    private static Brush MakeBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static Pen MakePen(string hex, double thickness)
    {
        var p = new Pen(MakeBrush(hex), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        p.Freeze();
        return p;
    }
}
