using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;
using WpfPath = System.Windows.Shapes.Path;

namespace DevCtl.UI.Views.Meridian;

public partial class IntelligenceView : UserControl
{
    private const string GraphCacheKey = "intelligence.graph.v1";

    private sealed class NodeVisual
    {
        public required GraphNodeModel Model { get; init; }
        public required Border Root { get; init; }
        public required Border GlowRing { get; init; }
        public required Ellipse OsvDot { get; init; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; init; }
        public double Height { get; init; }
    }

    private sealed class EdgeVisual
    {
        public required GraphEdgeModel Model { get; init; }
        public required WpfPath BasePath { get; init; }
        public required WpfPath ArrowPath { get; init; }
        public required WpfPath PulsePath { get; init; }
    }

    public sealed class SearchMatchVm
    {
        public GraphNodeModel Node { get; }
        public string Label => Node.Label;
        public string Subtitle => Node.Subtitle;
        public string TierTag => Node.Kind == GraphNodeKind.Repository ? "REPO"
            : Node.Kind == GraphNodeKind.Runtime ? "HUB"
            : Node.Tier >= 3 ? "T3 · PKG" : "PKG";
        public SearchMatchVm(GraphNodeModel n) => Node = n;
    }

    private readonly WorkstationState _state;
    private DependencyGraphSnapshot? _snapshot;
    private Dictionary<string, (double X, double Y)> _savedPositions = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<OsvAdvisoryItem>> _advisories = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, NodeVisual> _nodeVisuals = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EdgeVisual> _edgeVisuals = new();
    private readonly HashSet<string> _forcedVisibleIds = new(StringComparer.OrdinalIgnoreCase);

    private string _scopeFilter = "ALL";
    private string? _selectedNodeId;
    private bool _isPanning;
    private Point _panStartScreen;
    private double _panStartX;
    private double _panStartY;

    // Active node drag state
    private NodeVisual? _draggingNode;
    private Point _dragStartScreen;
    private double _dragStartNodeX;
    private double _dragStartNodeY;
    private bool _dragMovedBeyondClick;
    private DateTime _lastClickUtc = DateTime.MinValue;
    private string? _lastClickedNodeId;

    private bool _suppressSearchEvents;
    private bool _isCameraAnimating;
    private int _lastBuiltProjectCount = -1;
    private string? _pendingFocusQuery;

    public IntelligenceView(WorkstationState state, string? focusQuery = null)
    {
        _state = state;
        _pendingFocusQuery = focusQuery;
        InitializeComponent();

        // Restore persisted ViewState (0ms tab-switch continuity!)
        var vs = _state.ViewState;
        _scopeFilter = vs.IntelligenceFilter;
        _selectedNodeId = vs.IntelligenceSelectedNodeId;
        foreach (var id in vs.IntelligenceExpandedNodeIds)
            _forcedVisibleIds.Add(id);

        SyncScopeChipsUi();
        if (!string.IsNullOrEmpty(vs.IntelligenceSearch))
        {
            _suppressSearchEvents = true;
            TxtGraphSearch.Text = vs.IntelligenceSearch;
            _suppressSearchEvents = false;
        }

        if (vs.IntelligenceHasViewport)
        {
            WorldScale.ScaleX = WorldScale.ScaleY = vs.IntelligenceZoom;
            WorldPan.X = vs.IntelligencePanX;
            WorldPan.Y = vs.IntelligencePanY;
            UpdateZoomText();
        }

        _state.StateChanged += OnWorkstationStateChanged;

        Loaded += async (_, _) =>
        {
            await LoadGraphAsync(forceRebuild: false);
        };

        Unloaded += (_, _) =>
        {
            _state.StateChanged -= OnWorkstationStateChanged;
            SaveViewportToViewState();
            StopAllEdgeAnimations();
            CompositionTarget.Rendering -= OnCameraAnimationTick;
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                SearchResultsPopup.Visibility = Visibility.Collapsed;
                if (_selectedNodeId is not null)
                    ClearSelection();
            }
        };
    }

    public void FocusSearch() => TxtGraphSearch.Focus();

    private void OnWorkstationStateChanged()
    {
        Dispatcher.InvokeAsync(async () =>
        {
            int curActive = _state.Projects.Count(p => !p.IsArchived);
            if (curActive > 0 && curActive != _lastBuiltProjectCount)
            {
                bool wasEmpty = _lastBuiltProjectCount <= 0;
                if (wasEmpty)
                    _state.ViewState.IntelligenceHasViewport = false;
                await LoadGraphAsync(forceRebuild: true);
            }
        });
    }

    // ==================== GRAPH LOAD & BUILD (2-TIER CACHED) ====================

    private async Task LoadGraphAsync(bool forceRebuild)
    {
        if (forceRebuild)
            _state.Cache.InvalidatePrefix(GraphCacheKey);

        _advisories = _state.Osv.LoadCached(_state.Cache);
        UpdateOsvButtonLabel();

        _savedPositions = await Task.Run(() => _state.Db.LoadNodePositions("default"));

        int activeProjCount = _state.Projects.Count(p => !p.IsArchived);

        if (!forceRebuild && activeProjCount > 0 &&
            _state.Cache.TryGet<DependencyGraphSnapshot>(GraphCacheKey, out var cached, out var stale) &&
            cached is not null && cached.RepoCount == activeProjCount)
        {
            _snapshot = cached;
            _lastBuiltProjectCount = cached.RepoCount;
            RenderGraph();
            TryApplyPendingFocus();
            if (!stale) return;
        }

        TxtGraphStats.Text = "Scanning local manifests & .dist-info/METADATA…";
        var built = await Task.Run(() =>
            _state.GraphBuilder.BuildGraph(_state.Config.DevRoot, _state.Projects, _state.PythonEnvs));
        _snapshot = built;
        _lastBuiltProjectCount = built.RepoCount;
        if (built.RepoCount > 0)
            _state.Cache.Set(GraphCacheKey, built, TimeSpan.FromMinutes(10), persistToDisk: false);
        RenderGraph();
        TryApplyPendingFocus();
    }

    private void TryApplyPendingFocus()
    {
        if (string.IsNullOrWhiteSpace(_pendingFocusQuery) || _snapshot is null || _snapshot.RepoCount == 0)
            return;

        var q = _pendingFocusQuery.Trim();
        var match = _snapshot.Nodes.FirstOrDefault(n => n.Label.Equals(q, StringComparison.OrdinalIgnoreCase))
                    ?? _snapshot.Nodes.FirstOrDefault(n => n.Label.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            _pendingFocusQuery = null;
            Dispatcher.InvokeAsync(() => FocusOrRevealNode(match.Id), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    // ==================== CANVAS RENDERING & TIER FILTERING ====================

    private void RenderGraph()
    {
        if (_snapshot is null) return;

        StopAllEdgeAnimations();
        EdgeBaseLayer.Children.Clear();
        EdgePulseLayer.Children.Clear();
        NodeLayer.Children.Clear();
        _nodeVisuals.Clear();
        _edgeVisuals.Clear();

        var visibleNodes = ResolveVisibleNodes(_snapshot);
        var visibleIds = visibleNodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 1. Spawn interactive machined node visuals
        foreach (var node in visibleNodes)
        {
            var (x, y) = _savedPositions.TryGetValue(node.Id, out var saved)
                ? saved
                : (node.DefaultX, node.DefaultY);
            var nv = CreateNodeVisual(node, x, y);
            _nodeVisuals[node.Id] = nv;
            NodeLayer.Children.Add(nv.Root);
        }

        // 2. Spawn smooth Cubic Bezier edges + animated flowing "depends on" pulse overlays
        foreach (var edge in _snapshot.Edges)
        {
            if (!visibleIds.Contains(edge.SourceId) || !visibleIds.Contains(edge.TargetId))
                continue;
            // Avoid visual clutter between Runtime Hub -> Tier 2 package when direct Repo -> Package edges exist
            if (_scopeFilter == "SHARED" && edge.Kind == GraphEdgeKind.UsesRuntime)
                continue;

            var ev = CreateEdgeVisual(edge);
            _edgeVisuals.Add(ev);
            EdgeBaseLayer.Children.Add(ev.BasePath);
            EdgeBaseLayer.Children.Add(ev.ArrowPath);
            EdgePulseLayer.Children.Add(ev.PulsePath);
            UpdateEdgeGeometry(ev);
        }

        TxtGraphStats.Text = $"{_snapshot.RepoCount} Repos · {visibleNodes.Count} Visible / {_snapshot.TotalDiscoveredPythonPackages} PyPI · {_snapshot.SharedPackageCount} Shared · {_snapshot.BuildMs:F0} ms";

        // Auto-fit nicely on first visit if user hasn't panned/zoomed yet
        if (!_state.ViewState.IntelligenceHasViewport && visibleNodes.Count > 0)
            Dispatcher.InvokeAsync(() => FitViewport(animate: false), System.Windows.Threading.DispatcherPriority.Loaded);

        // Restore selection + floating Probe Widget if persisted
        if (!string.IsNullOrEmpty(_selectedNodeId) && _nodeVisuals.ContainsKey(_selectedNodeId))
            SelectNode(_selectedNodeId, animateCamera: false, animateProbe: false);
        else
            ApplyHighlightState(null);
    }

    private List<GraphNodeModel> ResolveVisibleNodes(DependencyGraphSnapshot snap)
    {
        var all = snap.Nodes;
        var byId = all.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        IEnumerable<GraphNodeModel> selected = _scopeFilter switch
        {
            "SHARED" => all.Where(n =>
                n.IsSharedImpact ||
                (n.Kind == GraphNodeKind.Repository &&
                 snap.Edges.Any(e => e.SourceId == n.Id && byId.TryGetValue(e.TargetId, out var t) && t.IsSharedImpact))),
            "PYTHON" => all.Where(n => n.Ecosystem == GraphEcosystem.Python && n.Tier <= 2),
            "DOTNET" => all.Where(n => n.Ecosystem == GraphEcosystem.DotNet && n.Tier <= 2),
            "WEBNODE" => all.Where(n => n.Ecosystem == GraphEcosystem.WebNode && n.Tier <= 2),
            _ => all.Where(n => n.Tier <= 2)
        };

        var result = new Dictionary<string, GraphNodeModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in selected) result[n.Id] = n;

        // Include any explicitly expanded Tier 3 nodes (or search-revealed nodes)
        foreach (var expandedId in _state.ViewState.IntelligenceExpandedNodeIds)
        {
            if (byId.TryGetValue(expandedId, out var parent))
                result[parent.Id] = parent;
            foreach (var e in snap.Edges.Where(e => e.SourceId.Equals(expandedId, StringComparison.OrdinalIgnoreCase)))
            {
                if (byId.TryGetValue(e.TargetId, out var child))
                    result[child.Id] = child;
            }
        }
        foreach (var forced in _forcedVisibleIds)
        {
            if (byId.TryGetValue(forced, out var fn))
                result[fn.Id] = fn;
        }

        // Cap default ALL Tier-2 packages to top 24 highest-impact packages across ecosystems for a crisp widescreen constellation
        // (all 219+ remain instantly searchable and expandable on demand!)
        if (_scopeFilter == "ALL")
        {
            var pkgLimit = result.Values
                .Where(n => n.Kind == GraphNodeKind.Package && n.Tier == 2 && !_forcedVisibleIds.Contains(n.Id))
                .OrderByDescending(n => n.DependentRepoCount)
                .ThenBy(n => n.Ecosystem)
                .ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase)
                .Skip(24)
                .Select(n => n.Id)
                .ToList();
            foreach (var dropId in pkgLimit)
                result.Remove(dropId);
        }

        return result.Values.ToList();
    }

    // ==================== NODE & EDGE VISUAL FACTORIES ====================

    private NodeVisual CreateNodeVisual(GraphNodeModel node, double x, double y)
    {
        double w = node.Kind switch
        {
            GraphNodeKind.Runtime => 210,
            GraphNodeKind.Repository => 214,
            _ => 202
        };
        double h = node.Kind switch
        {
            GraphNodeKind.Runtime => 64,
            GraphNodeKind.Repository => 58,
            _ => 48
        };

        var ecoBrush = GetEcosystemBrush(node.Ecosystem);
        var ecoSoft = GetEcosystemSoftBrush(node.Ecosystem);
        var ecoBorder = GetEcosystemBorderBrush(node.Ecosystem);

        var glowRing = new Border
        {
            CornerRadius = new CornerRadius(node.Kind == GraphNodeKind.Runtime ? 9 : 6),
            BorderBrush = ecoBrush,
            BorderThickness = new Thickness(1.6),
            Opacity = 0.0,
            IsHitTestVisible = false,
            Margin = new Thickness(-3)
        };

        bool hasCve = _advisories.TryGetValue(node.Id, out var cves) && cves.Count > 0;
        var osvDot = new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = UiRes.Brush("Semantic.Danger"),
            Stroke = new SolidColorBrush(Color.FromRgb(14, 13, 17)),
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -3, -3, 0),
            Visibility = hasCve ? Visibility.Visible : Visibility.Collapsed,
            ToolTip = hasCve ? $"{cves!.Count} OSV security advisory(ies)" : null
        };

        var card = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(node.Kind == GraphNodeKind.Runtime ? 8 : 6),
            Background = node.Kind == GraphNodeKind.Runtime
                ? new SolidColorBrush(Color.FromRgb(25, 24, 31))
                : node.Kind == GraphNodeKind.Repository
                    ? new SolidColorBrush(Color.FromRgb(22, 20, 26))
                    : new SolidColorBrush(Color.FromRgb(19, 18, 23)),
            BorderBrush = node.Kind == GraphNodeKind.Runtime ? ecoBorder : UiRes.Brush("Border.Subtle"),
            BorderThickness = new Thickness(node.Kind == GraphNodeKind.Runtime ? 1.3 : 1.0),
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Effect = new DropShadowEffect
            {
                BlurRadius = node.Kind == GraphNodeKind.Runtime ? 16 : 10,
                ShadowDepth = 3,
                Opacity = 0.42,
                Color = Colors.Black
            }
        };

        var rootGrid = new Grid();
        rootGrid.Children.Add(glowRing);

        // Inner machined structure clipped cleanly to card corners
        var innerClip = new Border
        {
            CornerRadius = card.CornerRadius,
            ClipToBounds = true
        };
        var innerGrid = new Grid();

        if (node.Kind == GraphNodeKind.Runtime)
        {
            innerGrid.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Top,
                Height = 2.5,
                Background = ecoBrush
            });
        }
        else if (node.Kind == GraphNodeKind.Repository)
        {
            innerGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 3.2,
                Background = ecoBrush
            });
        }

        var contentDock = new DockPanel
        {
            Margin = node.Kind == GraphNodeKind.Repository
                ? new Thickness(11, 7, 9, 7)
                : new Thickness(10, 7, 9, 7)
        };

        // Right-side pill: Shared Impact count or Direct Dep count
        if (node.Kind == GraphNodeKind.Package && node.DependentRepoCount >= 2)
        {
            var badge = new Border
            {
                Background = UiRes.Brush("Accent.ForgeSoft"),
                BorderBrush = UiRes.Brush("Accent.ForgeBorder"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = $"Shared by {node.DependentRepoCount} repositories"
            };
            badge.Child = new TextBlock
            {
                Text = $"{node.DependentRepoCount}×",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                Foreground = UiRes.Brush("Accent.Forge")
            };
            DockPanel.SetDock(badge, Dock.Right);
            contentDock.Children.Add(badge);
        }
        else if (node.Kind == GraphNodeKind.Repository && node.ChildDependencyCount > 0)
        {
            var badge = new Border
            {
                Background = ecoSoft,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            badge.Child = new TextBlock
            {
                Text = $"{node.ChildDependencyCount}d",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ecoBrush
            };
            DockPanel.SetDock(badge, Dock.Right);
            contentDock.Children.Add(badge);
        }

        // Left: Status dot + Title + Subtitle
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new Ellipse
        {
            Width = node.Kind == GraphNodeKind.Runtime ? 8 : 6.5,
            Height = node.Kind == GraphNodeKind.Runtime ? 8 : 6.5,
            Fill = ecoBrush,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = node.Label,
            FontFamily = (FontFamily)Application.Current.Resources[node.Kind == GraphNodeKind.Repository ? "Font.UI" : "Font.Mono"],
            FontSize = node.Kind == GraphNodeKind.Runtime ? 13 : node.Kind == GraphNodeKind.Repository ? 12.5 : 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = UiRes.Brush("Text.Primary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = w - 66
        });
        stack.Children.Add(titleRow);
        stack.Children.Add(new TextBlock
        {
            Text = node.Subtitle,
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 9.5,
            Foreground = UiRes.Brush("Text.Muted"),
            Margin = new Thickness(12, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = w - 42
        });

        contentDock.Children.Add(stack);
        innerGrid.Children.Add(contentDock);
        innerClip.Child = innerGrid;
        rootGrid.Children.Add(innerClip);
        rootGrid.Children.Add(osvDot);
        card.Child = rootGrid;

        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);

        var nv = new NodeVisual
        {
            Model = node,
            Root = card,
            GlowRing = glowRing,
            OsvDot = osvDot,
            X = x,
            Y = y,
            Width = w,
            Height = h
        };

        // Hover tactile feedback + Drag / Click / Double-Click handlers
        card.MouseEnter += (_, _) =>
        {
            if (_selectedNodeId != node.Id)
                card.BorderBrush = ecoBrush;
        };
        card.MouseLeave += (_, _) =>
        {
            if (_selectedNodeId != node.Id)
                card.BorderBrush = node.Kind == GraphNodeKind.Runtime ? ecoBorder : UiRes.Brush("Border.Subtle");
        };
        card.MouseLeftButtonDown += (s, e) => OnNodeMouseDown(nv, e);
        card.MouseMove += (s, e) => OnNodeMouseMove(nv, e);
        card.MouseLeftButtonUp += (s, e) => OnNodeMouseUp(nv, e);

        return nv;
    }

    private EdgeVisual CreateEdgeVisual(GraphEdgeModel edge)
    {
        var basePath = new WpfPath
        {
            Stroke = new SolidColorBrush(Color.FromArgb(95, 116, 161, 200)),
            StrokeThickness = 1.25,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        var arrowPath = new WpfPath
        {
            Fill = new SolidColorBrush(Color.FromArgb(120, 116, 161, 200)),
            IsHitTestVisible = false
        };
        var pulsePath = new WpfPath
        {
            Stroke = new SolidColorBrush(Color.FromArgb(165, 89, 175, 167)),
            StrokeThickness = 1.8,
            StrokeDashArray = new DoubleCollection { 4.5, 24.0 },
            StrokeDashCap = PenLineCap.Round,
            Opacity = 0.30,
            IsHitTestVisible = false
        };

        return new EdgeVisual
        {
            Model = edge,
            BasePath = basePath,
            ArrowPath = arrowPath,
            PulsePath = pulsePath
        };
    }

    private void UpdateEdgeGeometry(EdgeVisual ev)
    {
        if (!_nodeVisuals.TryGetValue(ev.Model.SourceId, out var src) ||
            !_nodeVisuals.TryGetValue(ev.Model.TargetId, out var dst))
            return;

        double sxCenter = src.X + src.Width / 2.0;
        double syCenter = src.Y + src.Height / 2.0;
        double dxCenter = dst.X + dst.Width / 2.0;
        double dyCenter = dst.Y + dst.Height / 2.0;

        Point p0, p3, c1, c2;
        double dx = dxCenter - sxCenter;
        double dy = dyCenter - syCenter;

        // Smart anchor selection so dragging nodes anywhere freely always yields clean organic curves
        if (Math.Abs(dx) >= Math.Abs(dy) * 0.55)
        {
            bool goingRight = dx >= 0;
            p0 = new Point(goingRight ? src.X + src.Width : src.X, syCenter);
            p3 = new Point(goingRight ? dst.X : dst.X + dst.Width, dyCenter);
            double pull = Math.Clamp(Math.Abs(p3.X - p0.X) * 0.45, 42, 190);
            c1 = new Point(p0.X + (goingRight ? pull : -pull), p0.Y);
            c2 = new Point(p3.X + (goingRight ? -pull : pull), p3.Y);
        }
        else
        {
            bool goingDown = dy >= 0;
            p0 = new Point(sxCenter, goingDown ? src.Y + src.Height : src.Y);
            p3 = new Point(dxCenter, goingDown ? dst.Y : dst.Y + dst.Height);
            double pull = Math.Clamp(Math.Abs(p3.Y - p0.Y) * 0.45, 36, 150);
            c1 = new Point(p0.X, p0.Y + (goingDown ? pull : -pull));
            c2 = new Point(p3.X, p3.Y + (goingDown ? -pull : pull));
        }

        var fig = new PathFigure { StartPoint = p0, IsClosed = false };
        fig.Segments.Add(new BezierSegment(c1, c2, p3, isStroked: true));
        var geo = new PathGeometry(new[] { fig });
        geo.Freeze();

        ev.BasePath.Data = geo;
        ev.PulsePath.Data = geo;

        // Directional arrowhead tangent to end control point (c2 -> p3) showing "depends on" flow direction!
        var dir = new System.Windows.Vector(p3.X - c2.X, p3.Y - c2.Y);
        if (dir.Length < 0.001) dir = new System.Windows.Vector(p3.X - p0.X, p3.Y - p0.Y);
        if (dir.Length > 0.001)
        {
            dir.Normalize();
            var perp = new System.Windows.Vector(-dir.Y, dir.X);
            const double len = 7.5;
            const double halfW = 3.6;
            var tip = p3;
            var left = tip - dir * len + perp * halfW;
            var right = tip - dir * len - perp * halfW;

            var aFig = new PathFigure { StartPoint = tip, IsClosed = true, IsFilled = true };
            aFig.Segments.Add(new LineSegment(left, false));
            aFig.Segments.Add(new LineSegment(right, false));
            var aGeo = new PathGeometry(new[] { aFig });
            aGeo.Freeze();
            ev.ArrowPath.Data = aGeo;
        }
    }

    private void RefreshEdgesForNode(string nodeId)
    {
        foreach (var ev in _edgeVisuals)
        {
            if (ev.Model.SourceId.Equals(nodeId, StringComparison.OrdinalIgnoreCase) ||
                ev.Model.TargetId.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
            {
                UpdateEdgeGeometry(ev);
            }
        }
    }

    // ==================== ANIMATED FLOWING "DEPENDS ON" PULSES & FOCUS ====================

    private void ApplyHighlightState(string? focusNodeId)
    {
        StopAllEdgeAnimations();

        if (string.IsNullOrEmpty(focusNodeId) || _snapshot is null || !_nodeVisuals.ContainsKey(focusNodeId))
        {
            foreach (var nv in _nodeVisuals.Values)
            {
                nv.Root.Opacity = 1.0;
                nv.GlowRing.Opacity = 0.0;
                nv.Root.BorderBrush = nv.Model.Kind == GraphNodeKind.Runtime
                    ? GetEcosystemBorderBrush(nv.Model.Ecosystem)
                    : UiRes.Brush("Border.Subtle");
            }

            foreach (var ev in _edgeVisuals)
            {
                ev.BasePath.Stroke = new SolidColorBrush(Color.FromArgb(80, 116, 161, 200));
                ev.BasePath.StrokeThickness = 1.15;
                ev.BasePath.Opacity = 0.85;
                ev.ArrowPath.Fill = new SolidColorBrush(Color.FromArgb(115, 116, 161, 200));
                ev.ArrowPath.Opacity = 0.85;
                ev.PulsePath.Stroke = new SolidColorBrush(Color.FromArgb(145, 89, 175, 167));
                ev.PulsePath.StrokeThickness = 1.6;
                ev.PulsePath.Opacity = 0.28;
                StartEdgePulse(ev.PulsePath, durationSec: 3.4);
            }
            return;
        }

        // Compute connected upstream (reverse impact) & downstream ("depends on") sets!
        var impact = DependencyGraphService.ComputeImpact(_snapshot, focusNodeId);
        var upstreamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in impact.ImpactedRepos) upstreamIds.Add(r.Id);
        foreach (var d in impact.DirectDependents) upstreamIds.Add(d.Id);

        var downstreamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in impact.DirectDependencies) downstreamIds.Add(d.Id);
        foreach (var t in impact.TransitiveDependencies) downstreamIds.Add(t.Id);

        foreach (var nv in _nodeVisuals.Values)
        {
            bool isSelf = nv.Model.Id.Equals(focusNodeId, StringComparison.OrdinalIgnoreCase);
            bool isUp = upstreamIds.Contains(nv.Model.Id);
            bool isDown = downstreamIds.Contains(nv.Model.Id);

            nv.Root.Opacity = isSelf || isUp || isDown ? 1.0 : 0.22;
            nv.GlowRing.Opacity = isSelf ? 0.95 : (isUp || isDown ? 0.45 : 0.0);
            if (isSelf)
            {
                nv.GlowRing.BorderBrush = GetEcosystemBrush(nv.Model.Ecosystem);
                nv.Root.BorderBrush = GetEcosystemBrush(nv.Model.Ecosystem);
                Panel.SetZIndex(nv.Root, 10);
            }
            else if (isUp)
            {
                nv.GlowRing.BorderBrush = UiRes.Brush("Accent.Forge");
                nv.Root.BorderBrush = UiRes.Brush("Accent.ForgeBorder");
                Panel.SetZIndex(nv.Root, 5);
            }
            else if (isDown)
            {
                nv.GlowRing.BorderBrush = UiRes.Brush("Accent.Meridian");
                nv.Root.BorderBrush = UiRes.Brush("Accent.MeridianBorder");
                Panel.SetZIndex(nv.Root, 5);
            }
            else
            {
                nv.Root.BorderBrush = UiRes.Brush("Border.Subtle");
                Panel.SetZIndex(nv.Root, 1);
            }
        }

        var forgeStroke = new SolidColorBrush(Color.FromRgb(210, 134, 92));
        var forgePulse = new SolidColorBrush(Color.FromRgb(255, 198, 158));
        var meridianStroke = new SolidColorBrush(Color.FromRgb(89, 175, 167));
        var meridianPulse = new SolidColorBrush(Color.FromRgb(166, 245, 236));
        var dimStroke = new SolidColorBrush(Color.FromArgb(40, 116, 161, 200));

        foreach (var ev in _edgeVisuals)
        {
            bool isDirectDown = ev.Model.SourceId.Equals(focusNodeId, StringComparison.OrdinalIgnoreCase) ||
                                (downstreamIds.Contains(ev.Model.SourceId) && downstreamIds.Contains(ev.Model.TargetId));
            bool isDirectUp = ev.Model.TargetId.Equals(focusNodeId, StringComparison.OrdinalIgnoreCase) ||
                              (upstreamIds.Contains(ev.Model.SourceId) && (upstreamIds.Contains(ev.Model.TargetId) || ev.Model.TargetId.Equals(focusNodeId, StringComparison.OrdinalIgnoreCase)));

            if (isDirectUp)
            {
                ev.BasePath.Stroke = forgeStroke;
                ev.BasePath.StrokeThickness = 2.2;
                ev.BasePath.Opacity = 0.92;
                ev.ArrowPath.Fill = forgeStroke;
                ev.ArrowPath.Opacity = 1.0;
                ev.PulsePath.Stroke = forgePulse;
                ev.PulsePath.StrokeThickness = 2.6;
                ev.PulsePath.Opacity = 0.95;
                StartEdgePulse(ev.PulsePath, durationSec: 1.35);
            }
            else if (isDirectDown)
            {
                ev.BasePath.Stroke = meridianStroke;
                ev.BasePath.StrokeThickness = 2.1;
                ev.BasePath.Opacity = 0.92;
                ev.ArrowPath.Fill = meridianStroke;
                ev.ArrowPath.Opacity = 1.0;
                ev.PulsePath.Stroke = meridianPulse;
                ev.PulsePath.StrokeThickness = 2.5;
                ev.PulsePath.Opacity = 0.95;
                StartEdgePulse(ev.PulsePath, durationSec: 1.5);
            }
            else
            {
                ev.BasePath.Stroke = dimStroke;
                ev.BasePath.StrokeThickness = 1.0;
                ev.BasePath.Opacity = 0.18;
                ev.ArrowPath.Fill = dimStroke;
                ev.ArrowPath.Opacity = 0.16;
                ev.PulsePath.Opacity = 0.0;
            }
        }
    }

    private static void StartEdgePulse(WpfPath pulsePath, double durationSec)
    {
        if (!MotionService.EffectiveEnabled)
        {
            pulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
            return;
        }
        // Dash cycle = 4.5 + 24.0 = 28.5; animating 28.5 -> 0 glides the luminous pulse forward Source -> Target!
        var anim = new DoubleAnimation
        {
            From = 28.5,
            To = 0.0,
            Duration = TimeSpan.FromSeconds(durationSec),
            RepeatBehavior = RepeatBehavior.Forever
        };
        pulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, anim);
    }

    private void StopAllEdgeAnimations()
    {
        foreach (var ev in _edgeVisuals)
            ev.PulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
    }

    // ==================== NODE DRAGGING, CLICK FOCUS & DOUBLE-CLICK EXPAND ====================

    private void OnNodeMouseDown(NodeVisual nv, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SearchResultsPopup.Visibility = Visibility.Collapsed;

        _draggingNode = nv;
        _dragStartScreen = e.GetPosition(CanvasViewport);
        _dragStartNodeX = nv.X;
        _dragStartNodeY = nv.Y;
        _dragMovedBeyondClick = false;
        nv.Root.CaptureMouse();
        Panel.SetZIndex(nv.Root, 15);
    }

    private void OnNodeMouseMove(NodeVisual nv, MouseEventArgs e)
    {
        if (_draggingNode != nv || e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;

        var cur = e.GetPosition(CanvasViewport);
        double dxScreen = cur.X - _dragStartScreen.X;
        double dyScreen = cur.Y - _dragStartScreen.Y;
        if (!_dragMovedBeyondClick && (Math.Abs(dxScreen) > 5 || Math.Abs(dyScreen) > 5))
            _dragMovedBeyondClick = true;

        if (!_dragMovedBeyondClick) return;

        double scale = Math.Max(0.2, WorldScale.ScaleX);
        nv.X = _dragStartNodeX + dxScreen / scale;
        nv.Y = _dragStartNodeY + dyScreen / scale;
        Canvas.SetLeft(nv.Root, nv.X);
        Canvas.SetTop(nv.Root, nv.Y);

        RefreshEdgesForNode(nv.Model.Id);
        if (_selectedNodeId == nv.Model.Id)
            PositionFloatingProbeWidget();
    }

    private void OnNodeMouseUp(NodeVisual nv, MouseButtonEventArgs e)
    {
        if (_draggingNode != nv) return;
        e.Handled = true;
        nv.Root.ReleaseMouseCapture();
        _draggingNode = null;

        if (_dragMovedBeyondClick)
        {
            // Persist user's manual decluttered position in devctl.db!
            _savedPositions[nv.Model.Id] = (nv.X, nv.Y);
            var idCopy = nv.Model.Id;
            var xCopy = nv.X;
            var yCopy = nv.Y;
            _ = Task.Run(() => _state.Db.SaveNodePosition(idCopy, xCopy, yCopy, "default"));
            TxtCanvasHint.Text = $"Saved manual position for '{nv.Model.Label}' · Reset Layout restores defaults";
            return;
        }

        // Detect double-click to expand/collapse Tier 3 transitive dependencies
        var now = DateTime.UtcNow;
        if (_lastClickedNodeId == nv.Model.Id && (now - _lastClickUtc).TotalMilliseconds < 360)
        {
            _lastClickedNodeId = null;
            ToggleExpandNode(nv.Model.Id);
            return;
        }
        _lastClickedNodeId = nv.Model.Id;
        _lastClickUtc = now;

        // Single click: smooth focus animation + floating Probe Widget beside node!
        SelectNode(nv.Model.Id, animateCamera: true, animateProbe: true);
    }

    private void ToggleExpandNode(string nodeId)
    {
        if (_snapshot is null) return;
        if (_state.ViewState.IntelligenceExpandedNodeIds.Contains(nodeId))
        {
            _state.ViewState.IntelligenceExpandedNodeIds.Remove(nodeId);
            RenderGraph();
            SelectNode(nodeId, animateCamera: false, animateProbe: false);
            return;
        }

        // Position newly unfolded Tier 3 child packages cleanly in a fan right next to the parent!
        if (_nodeVisuals.TryGetValue(nodeId, out var parentNv))
        {
            var children = _snapshot.Edges
                .Where(e => e.SourceId.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.TargetId)
                .Where(id => !_nodeVisuals.ContainsKey(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (children.Count == 0)
            {
                _state.NotifyToast($"All dependencies of {parentNv.Model.Label} are already visible.", ToastKind.Info, 1800);
                return;
            }

            double startY = parentNv.Y - (children.Count - 1) * 30.0;
            for (int i = 0; i < children.Count; i++)
            {
                if (!_savedPositions.ContainsKey(children[i]))
                    _savedPositions[children[i]] = (parentNv.X + parentNv.Width + 95, startY + i * 60);
            }
            _state.ViewState.IntelligenceExpandedNodeIds.Add(nodeId);
            RenderGraph();
            SelectNode(nodeId, animateCamera: true, animateProbe: false);
            _state.NotifyToast($"Expanded +{children.Count} dependency node(s) from {parentNv.Model.Label}", ToastKind.Info, 2000);
        }
    }

    // ==================== SEAMLESS CLICK-FOCUS & FLOATING PROBE WIDGET ====================

    private void SelectNode(string nodeId, bool animateCamera, bool animateProbe)
    {
        if (_snapshot is null || !_nodeVisuals.TryGetValue(nodeId, out var nv)) return;

        _selectedNodeId = nodeId;
        _state.ViewState.IntelligenceSelectedNodeId = nodeId;
        ApplyHighlightState(nodeId);
        PopulateFloatingProbeWidget(nv.Model);

        if (animateCamera && CanvasViewport.ActualWidth > 200 && CanvasViewport.ActualHeight > 200)
        {
            // Gently glide camera so selected node lands in left-center sweet spot with generous room for the Probe Widget beside it!
            double targetScale = Math.Clamp(WorldScale.ScaleX < 0.78 ? 0.92 : WorldScale.ScaleX, 0.72, 1.35);
            double desiredScreenX = Math.Max(220, CanvasViewport.ActualWidth * 0.36);
            double desiredScreenY = CanvasViewport.ActualHeight * 0.48;
            double targetPanX = desiredScreenX - (nv.X + nv.Width / 2.0) * targetScale;
            double targetPanY = desiredScreenY - (nv.Y + nv.Height / 2.0) * targetScale;
            AnimateCameraTo(targetScale, targetPanX, targetPanY, durationMs: 360);
        }

        ProbeCard.Visibility = Visibility.Visible;
        ProbeLeaderLine.Visibility = Visibility.Visible;
        ProbeAnchorDot.Visibility = Visibility.Visible;
        PositionFloatingProbeWidget();

        if (animateProbe)
            _ = MotionService.PopInAsync(ProbeCard, 240);
    }

    private void ClearSelection()
    {
        _selectedNodeId = null;
        _state.ViewState.IntelligenceSelectedNodeId = null;
        ProbeCard.Visibility = Visibility.Collapsed;
        ProbeLeaderLine.Visibility = Visibility.Collapsed;
        ProbeAnchorDot.Visibility = Visibility.Collapsed;
        ApplyHighlightState(null);
    }

    private void PopulateFloatingProbeWidget(GraphNodeModel node)
    {
        if (_snapshot is null) return;
        var impact = DependencyGraphService.ComputeImpact(_snapshot, node.Id);

        var ecoBrush = GetEcosystemBrush(node.Ecosystem);
        var ecoSoft = GetEcosystemSoftBrush(node.Ecosystem);
        ProbeTopStripe.Background = ecoBrush;
        ProbeCard.BorderBrush = GetEcosystemBorderBrush(node.Ecosystem);
        ProbeLeaderLine.Stroke = ecoBrush;
        ProbeAnchorDot.Fill = ecoBrush;

        TxtProbeKind.Text = node.Kind switch
        {
            GraphNodeKind.Runtime => "RUNTIME HUB",
            GraphNodeKind.Repository => "REPOSITORY",
            _ => node.Ecosystem switch
            {
                GraphEcosystem.Python => "PYPI · DEV\\.VENV",
                GraphEcosystem.DotNet => "NUGET · .NET 8",
                GraphEcosystem.WebNode => "NPM · WEB",
                _ => "PACKAGE"
            }
        };
        ProbeKindBadge.Background = ecoSoft;
        TxtProbeKind.Foreground = ecoBrush;

        TxtProbeVer.Text = string.IsNullOrWhiteSpace(node.Version) ? "—" : $"v{node.Version}";
        ProbeVerBadge.Visibility = string.IsNullOrWhiteSpace(node.Version) ? Visibility.Collapsed : Visibility.Visible;

        TxtProbeBlast.Text = impact.BlastSeverity == "NONE"
            ? "ISOLATED"
            : $"{impact.BlastSeverity} · {impact.ImpactedRepos.Count} REPO{(impact.ImpactedRepos.Count == 1 ? "" : "S")}";
        (ProbeBlastBadge.Background, TxtProbeBlast.Foreground) = impact.BlastSeverity switch
        {
            "HIGH" => (UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger")),
            "MED" => (UiRes.Brush("Semantic.WarningSoft"), UiRes.Brush("Semantic.Warning")),
            "LOW" => (UiRes.Brush("Accent.ForgeSoft"), UiRes.Brush("Accent.Forge")),
            _ => (UiRes.Brush("Surface.Raised"), UiRes.Brush("Text.Muted"))
        };

        TxtProbeTitle.Text = node.Label;
        TxtProbeSummary.Text = string.IsNullOrWhiteSpace(node.Summary) ? node.Subtitle : node.Summary;
        TxtProbeMeta.Text = !string.IsNullOrWhiteSpace(node.License)
            ? $"License: {node.License}" + (string.IsNullOrWhiteSpace(node.PathOrExe) ? "" : $"  ·  {node.PathOrExe}")
            : node.PathOrExe;
        TxtProbeMeta.Visibility = string.IsNullOrWhiteSpace(TxtProbeMeta.Text) ? Visibility.Collapsed : Visibility.Visible;

        // OSV Security Advisories section
        PanelProbeOsvItems.Children.Clear();
        if (_advisories.TryGetValue(node.Id, out var vulns) && vulns.Count > 0)
        {
            BoxProbeOsv.Visibility = Visibility.Visible;
            TxtProbeOsvHeader.Text = $"OSV SECURITY ADVISORIES ({vulns.Count})";
            foreach (var v in vulns.Take(4))
            {
                var btn = new Button
                {
                    Content = $"⚠ {v.Id} · {v.Severity} — {(v.Summary.Length > 48 ? v.Summary[..48] + "…" : v.Summary)}",
                    Style = Application.Current.Resources["BtnGhost"] as Style,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(3, 2, 3, 2),
                    FontSize = 10,
                    Foreground = UiRes.Brush("Semantic.Danger"),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    ToolTip = $"{v.Summary}\nClick to open {v.Url}"
                };
                btn.Click += (_, _) => AppLauncher.OpenUrl(v.Url);
                PanelProbeOsvItems.Children.Add(btn);
            }
        }
        else
            BoxProbeOsv.Visibility = Visibility.Collapsed;

        // Reverse Impact Chips (clickable -> glide camera straight to impacted repo!)
        PanelProbeImpactChips.Children.Clear();
        TxtProbeImpactHdr.Text = node.Kind == GraphNodeKind.Repository
            ? "DIRECT DEPENDENTS"
            : $"REVERSE IMPACT · {impact.ImpactedRepos.Count} AFFECTED REPOSITORY(IES)";
        var impactTargets = node.Kind == GraphNodeKind.Repository ? impact.DirectDependents : impact.ImpactedRepos;
        TxtProbeNoImpact.Visibility = impactTargets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var target in impactTargets.Take(10))
            PanelProbeImpactChips.Children.Add(CreateNavChip(target, isImpact: true));

        // Downstream Dependencies Chips (clickable -> glide straight to dependency, even Tier 3!)
        PanelProbeDepChips.Children.Clear();
        var depTargets = impact.DirectDependencies.Where(d => d.Kind == GraphNodeKind.Package).ToList();
        TxtProbeDepsHdr.Text = $"DEPENDS ON ({depTargets.Count}) · CLICK TO GLIDE";
        TxtProbeNoDeps.Visibility = depTargets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var dep in depTargets.Take(14))
            PanelProbeDepChips.Children.Add(CreateNavChip(dep, isImpact: false));

        // Dynamic Contextual Action Buttons
        ProbeActionsPanel.Children.Clear();
        int hiddenChildCount = _snapshot.Edges
            .Where(e => e.SourceId.Equals(node.Id, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.TargetId)
            .Count(id => !_nodeVisuals.ContainsKey(id));
        bool isExpanded = _state.ViewState.IntelligenceExpandedNodeIds.Contains(node.Id);

        if (hiddenChildCount > 0 || isExpanded)
        {
            var expBtn = MakeProbeBtn(isExpanded ? "Collapse Deps" : $"Expand (+{hiddenChildCount})", "BtnSecondary");
            expBtn.Click += (_, _) => ToggleExpandNode(node.Id);
            ProbeActionsPanel.Children.Add(expBtn);
        }

        if (node.Kind == GraphNodeKind.Package && node.Ecosystem == GraphEcosystem.Python)
        {
            var pyExe = string.IsNullOrWhiteSpace(node.PathOrExe)
                ? System.IO.Path.Combine(_state.Config.DevRoot, ".venv", "Scripts", "python.exe")
                : node.PathOrExe;

            var upgBtn = MakeProbeBtn("Upgrade (uv)", "BtnMeridian");
            upgBtn.ToolTip = impact.ImpactedRepos.Count >= 2
                ? $"⚠ Shared by {impact.ImpactedRepos.Count} repos: {string.Join(", ", impact.ImpactedRepos.Select(r => r.Label))}"
                : $"Upgrade {node.Label} inside dev\\.venv";
            upgBtn.Click += async (_, _) =>
            {
                var (_, res) = await _state.ExecuteCommandAsync("uv.upgrade", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["package"] = node.Label,
                    ["python"] = pyExe
                });
                if (res.Ok) await LoadGraphAsync(forceRebuild: true);
            };
            ProbeActionsPanel.Children.Add(upgBtn);

            var rmBtn = MakeProbeBtn("Uninstall", "BtnDanger");
            rmBtn.Click += async (_, _) =>
            {
                var (_, res) = await _state.ExecuteCommandAsync("uv.uninstall", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["package"] = node.Label,
                    ["python"] = pyExe
                });
                if (res.Ok)
                {
                    ClearSelection();
                    await LoadGraphAsync(forceRebuild: true);
                }
            };
            ProbeActionsPanel.Children.Add(rmBtn);

            var chkBtn = MakeProbeBtn("uv check", "BtnGhost");
            chkBtn.Click += async (_, _) =>
                await _state.ExecuteCommandAsync("uv.check", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["python"] = pyExe });
            ProbeActionsPanel.Children.Add(chkBtn);
        }
        else if (node.Kind == GraphNodeKind.Repository)
        {
            var proj = _state.FindProject(node.PathOrExe);
            if (proj is not null)
            {
                var openBtn = MakeProbeBtn("Open Vector →", "BtnPrimary");
                openBtn.Click += (_, _) => _state.RequestOpenProject(proj);
                ProbeActionsPanel.Children.Add(openBtn);

                var testBtn = MakeProbeBtn("Run Tests", "BtnSecondary");
                testBtn.Click += async (_, _) => await _state.ExecuteCommandAsync("project.test", targetProject: proj);
                ProbeActionsPanel.Children.Add(testBtn);

                var sweepBtn = MakeProbeBtn("Sweep Cache", "BtnGhost");
                sweepBtn.Click += async (_, _) => await _state.ExecuteCommandAsync("cache.clean-repo", targetProject: proj);
                ProbeActionsPanel.Children.Add(sweepBtn);
            }
        }
        else if (node.Kind == GraphNodeKind.Runtime)
        {
            if (node.Ecosystem == GraphEcosystem.Python)
            {
                var envBtn = MakeProbeBtn("Python Envs →", "BtnMeridian");
                envBtn.Click += (_, _) => _state.RequestNavigate("Doctor", "Envs");
                ProbeActionsPanel.Children.Add(envBtn);

                var chkBtn = MakeProbeBtn("uv pip check", "BtnSecondary");
                chkBtn.Click += async (_, _) => await _state.ExecuteCommandAsync("uv.check");
                ProbeActionsPanel.Children.Add(chkBtn);
            }
            var osvBtn = MakeProbeBtn("Scan OSV", "BtnGhost");
            osvBtn.Click += BtnScanOsv_Click;
            ProbeActionsPanel.Children.Add(osvBtn);
        }
    }

    private Button CreateNavChip(GraphNodeModel target, bool isImpact)
    {
        var btn = new Button
        {
            Content = string.IsNullOrWhiteSpace(target.Version) || target.Kind == GraphNodeKind.Repository
                ? target.Label
                : $"{target.Label} {target.Version}",
            Style = Application.Current.Resources["BtnGhost"] as Style,
            Background = isImpact ? UiRes.Brush("Accent.ForgeSoft") : UiRes.Brush("Accent.MeridianSoft"),
            BorderBrush = isImpact ? UiRes.Brush("Accent.ForgeBorder") : UiRes.Brush("Accent.MeridianBorder"),
            Foreground = isImpact ? UiRes.Brush("Accent.Forge") : UiRes.Brush("Accent.Meridian"),
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 10,
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 5, 5),
            ToolTip = $"Glide camera to {target.Label}"
        };
        btn.Click += (_, _) => FocusOrRevealNode(target.Id);
        return btn;
    }

    private static Button MakeProbeBtn(string text, string styleKey) => new()
    {
        Content = text,
        Style = Application.Current.Resources[styleKey] as Style,
        Padding = new Thickness(9, 4, 9, 4),
        FontSize = 10.5,
        Margin = new Thickness(0, 0, 6, 5)
    };

    private void FocusOrRevealNode(string nodeId)
    {
        if (!_nodeVisuals.ContainsKey(nodeId))
        {
            _forcedVisibleIds.Add(nodeId);
            RenderGraph();
        }
        SelectNode(nodeId, animateCamera: true, animateProbe: true);
    }

    /// <summary>
    /// Floats the Probe Widget right beside the selected node in crisp 100%-scale screen coordinates,
    /// auto-flipping left/right to stay inside viewport bounds and drawing a machined leader line!
    /// </summary>
    private void PositionFloatingProbeWidget()
    {
        if (_selectedNodeId is null || ProbeCard.Visibility != Visibility.Visible ||
            !_nodeVisuals.TryGetValue(_selectedNodeId, out var nv))
            return;

        double vw = CanvasViewport.ActualWidth;
        double vh = CanvasViewport.ActualHeight;
        if (vw < 100 || vh < 100) return;

        double scale = WorldScale.ScaleX;
        double nodeScreenLeft = nv.X * scale + WorldPan.X;
        double nodeScreenTop = nv.Y * scale + WorldPan.Y;
        double nodeScreenRight = (nv.X + nv.Width) * scale + WorldPan.X;
        double nodeScreenMidY = (nv.Y + nv.Height / 2.0) * scale + WorldPan.Y;

        double cardW = ProbeCard.Width;
        double cardH = ProbeCard.ActualHeight > 60 ? ProbeCard.ActualHeight : 350;
        const double gap = 28;
        const double topSafe = 66;
        const double bottomSafe = 54;

        // Place beside right pin by default; flip neatly to left side if right side is tight!
        bool placeRight = (nodeScreenRight + gap + cardW + 14) <= vw || (nodeScreenLeft - gap - cardW - 14) < 0;
        double cardX = placeRight
            ? Math.Clamp(nodeScreenRight + gap, 14, Math.Max(14, vw - cardW - 14))
            : Math.Clamp(nodeScreenLeft - gap - cardW, 14, Math.Max(14, vw - cardW - 14));
        double cardY = Math.Clamp(nodeScreenMidY - cardH * 0.42, topSafe, Math.Max(topSafe, vh - cardH - bottomSafe));

        Canvas.SetLeft(ProbeCard, cardX);
        Canvas.SetTop(ProbeCard, cardY);

        // Draw machined optical leader line from node pin -> Probe card edge
        double pinX = placeRight ? nodeScreenRight : nodeScreenLeft;
        double pinY = nodeScreenMidY;
        double attachX = placeRight ? cardX : cardX + cardW;
        double attachY = Math.Clamp(pinY, cardY + 20, cardY + cardH - 20);
        double midX = (pinX + attachX) / 2.0;

        Canvas.SetLeft(ProbeAnchorDot, pinX - 4);
        Canvas.SetTop(ProbeAnchorDot, pinY - 4);

        var fig = new PathFigure { StartPoint = new Point(pinX, pinY), IsClosed = false };
        fig.Segments.Add(new LineSegment(new Point(midX, pinY), true));
        fig.Segments.Add(new LineSegment(new Point(midX, attachY), true));
        fig.Segments.Add(new LineSegment(new Point(attachX, attachY), true));
        var geo = new PathGeometry(new[] { fig });
        geo.Freeze();
        ProbeLeaderLine.Data = geo;
    }

    // ==================== CAMERA PAN, ZOOM & SMOOTH GLIDE ====================

    private void AnimateCameraTo(double targetScale, double targetPanX, double targetPanY, int durationMs = 340)
    {
        if (!MotionService.EffectiveEnabled)
        {
            WorldScale.ScaleX = WorldScale.ScaleY = targetScale;
            WorldPan.X = targetPanX;
            WorldPan.Y = targetPanY;
            UpdateZoomText();
            PositionFloatingProbeWidget();
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(MotionService.ClampDuration(durationMs));

        var sx = new DoubleAnimation(WorldScale.ScaleX, targetScale, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        var sy = new DoubleAnimation(WorldScale.ScaleY, targetScale, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        var tx = new DoubleAnimation(WorldPan.X, targetPanX, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        var ty = new DoubleAnimation(WorldPan.Y, targetPanY, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };

        _isCameraAnimating = true;
        CompositionTarget.Rendering -= OnCameraAnimationTick;
        CompositionTarget.Rendering += OnCameraAnimationTick;

        tx.Completed += (_, _) =>
        {
            _isCameraAnimating = false;
            CompositionTarget.Rendering -= OnCameraAnimationTick;
            WorldScale.ScaleX = WorldScale.ScaleY = targetScale;
            WorldPan.X = targetPanX;
            WorldPan.Y = targetPanY;
            UpdateZoomText();
            SaveViewportToViewState();
            PositionFloatingProbeWidget();
        };

        WorldScale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
        WorldScale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
        WorldPan.BeginAnimation(TranslateTransform.XProperty, tx);
        WorldPan.BeginAnimation(TranslateTransform.YProperty, ty);
    }

    private void OnCameraAnimationTick(object? sender, EventArgs e)
    {
        if (!_isCameraAnimating) return;
        UpdateZoomText();
        PositionFloatingProbeWidget();
    }

    private void CanvasViewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var cursor = e.GetPosition(CanvasViewport);
        double factor = e.Delta > 0 ? 1.12 : (1.0 / 1.12);
        ZoomAroundPoint(WorldScale.ScaleX * factor, cursor);
    }

    private void ZoomAroundPoint(double newScale, Point pivotScreen)
    {
        newScale = Math.Clamp(newScale, 0.32, 2.20);
        double oldScale = WorldScale.ScaleX;
        if (Math.Abs(newScale - oldScale) < 0.001) return;

        double worldX = (pivotScreen.X - WorldPan.X) / oldScale;
        double worldY = (pivotScreen.Y - WorldPan.Y) / oldScale;

        WorldScale.ScaleX = WorldScale.ScaleY = newScale;
        WorldPan.X = pivotScreen.X - worldX * newScale;
        WorldPan.Y = pivotScreen.Y - worldY * newScale;
        UpdateZoomText();
        SaveViewportToViewState();
        PositionFloatingProbeWidget();
    }

    private void CanvasViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideOverlayChrome(dep)) return;
        SearchResultsPopup.Visibility = Visibility.Collapsed;

        _isPanning = true;
        _panStartScreen = e.GetPosition(CanvasViewport);
        _panStartX = WorldPan.X;
        _panStartY = WorldPan.Y;
        CanvasViewport.CaptureMouse();
        CanvasViewport.Cursor = Cursors.ScrollAll;
    }

    private void CanvasViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || e.LeftButton != MouseButtonState.Pressed) return;
        var cur = e.GetPosition(CanvasViewport);
        WorldPan.X = _panStartX + (cur.X - _panStartScreen.X);
        WorldPan.Y = _panStartY + (cur.Y - _panStartScreen.Y);
        PositionFloatingProbeWidget();
    }

    private void CanvasViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        CanvasViewport.ReleaseMouseCapture();
        CanvasViewport.Cursor = Cursors.Arrow;
        SaveViewportToViewState();

        var cur = e.GetPosition(CanvasViewport);
        if (Math.Abs(cur.X - _panStartScreen.X) < 4 && Math.Abs(cur.Y - _panStartScreen.Y) < 4 && _selectedNodeId is not null)
            ClearSelection();
    }

    private void CanvasViewport_SizeChanged(object sender, SizeChangedEventArgs e)
        => PositionFloatingProbeWidget();

    private void FitViewport(bool animate)
    {
        if (_nodeVisuals.Count == 0 || CanvasViewport.ActualWidth < 120 || CanvasViewport.ActualHeight < 120) return;

        double minX = _nodeVisuals.Values.Min(n => n.X);
        double minY = _nodeVisuals.Values.Min(n => n.Y);
        double maxX = _nodeVisuals.Values.Max(n => n.X + n.Width);
        double maxY = _nodeVisuals.Values.Max(n => n.Y + n.Height);

        double contentW = Math.Max(200, maxX - minX);
        double contentH = Math.Max(200, maxY - minY);

        double availW = CanvasViewport.ActualWidth - 70;
        double availH = CanvasViewport.ActualHeight - 135;
        double targetScale = Math.Clamp(Math.Min(availW / contentW, availH / contentH), 0.42, 1.05);

        double targetPanX = 35 + (availW - contentW * targetScale) / 2.0 - minX * targetScale;
        double targetPanY = 74 + (availH - contentH * targetScale) / 2.0 - minY * targetScale;

        if (animate)
            AnimateCameraTo(targetScale, targetPanX, targetPanY, 340);
        else
        {
            WorldScale.ScaleX = WorldScale.ScaleY = targetScale;
            WorldPan.X = targetPanX;
            WorldPan.Y = targetPanY;
            UpdateZoomText();
            SaveViewportToViewState();
            PositionFloatingProbeWidget();
        }
    }

    private void SaveViewportToViewState()
    {
        var vs = _state.ViewState;
        vs.IntelligenceZoom = WorldScale.ScaleX;
        vs.IntelligencePanX = WorldPan.X;
        vs.IntelligencePanY = WorldPan.Y;
        vs.IntelligenceHasViewport = true;
    }

    private void UpdateZoomText() => TxtZoomPct.Text = $"{(int)Math.Round(WorldScale.ScaleX * 100)}%";

    private static bool IsInsideOverlayChrome(DependencyObject d)
    {
        while (d is not null)
        {
            if (d is Border b && b.Name is "ProbeCard" or "SearchResultsPopup") return true;
            if (d is Button or TextBox) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    // ==================== TOOLBAR, SEARCH & OSV ADVISORY HANDLERS ====================

    private void ScopeChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _scopeFilter = tag;
        _state.ViewState.IntelligenceFilter = tag;
        SyncScopeChipsUi();
        RenderGraph();
        FitViewport(animate: true);
    }

    private void SyncScopeChipsUi()
    {
        foreach (var b in PanelScopeChips.Children.OfType<Button>())
            b.Style = Application.Current.Resources[string.Equals(b.Tag as string, _scopeFilter, StringComparison.OrdinalIgnoreCase) ? "ChipButtonActive" : "ChipButton"] as Style;
    }

    private void TxtGraphSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSearchEvents || _snapshot is null) return;
        var q = (TxtGraphSearch.Text ?? "").Trim();
        _state.ViewState.IntelligenceSearch = q;

        if (q.Length < 2)
        {
            SearchResultsPopup.Visibility = Visibility.Collapsed;
            return;
        }

        var matches = _snapshot.Nodes
            .Where(n => n.Label.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        n.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Tier)
            .ThenByDescending(n => n.DependentRepoCount)
            .Take(12)
            .Select(n => new SearchMatchVm(n))
            .ToList();

        if (matches.Count == 0)
        {
            SearchResultsPopup.Visibility = Visibility.Collapsed;
            return;
        }

        LstSearchMatches.ItemsSource = matches;
        SearchResultsPopup.Visibility = Visibility.Visible;
    }

    private void TxtGraphSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && LstSearchMatches.Items.Count > 0 && LstSearchMatches.Items[0] is SearchMatchVm first)
        {
            SearchResultsPopup.Visibility = Visibility.Collapsed;
            FocusOrRevealNode(first.Node.Id);
        }
    }

    private void LstSearchMatches_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstSearchMatches.SelectedItem is not SearchMatchVm vm) return;
        SearchResultsPopup.Visibility = Visibility.Collapsed;
        LstSearchMatches.SelectedItem = null;
        FocusOrRevealNode(vm.Node.Id);
    }

    private async void BtnScanOsv_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        BtnScanOsv.IsEnabled = false;
        BtnScanOsv.Content = "Scanning OSV…";
        try
        {
            var pkgNodes = _snapshot.Nodes.Where(n => n.Kind == GraphNodeKind.Package).ToList();
            var (ok, advisories, summary) = await _state.Osv.ScanPackagesAsync(pkgNodes, _state.Cache);
            _advisories = advisories;
            UpdateOsvButtonLabel();
            RefreshOsvIndicatorsOnNodes();
            if (_selectedNodeId is not null && _nodeVisuals.TryGetValue(_selectedNodeId, out var nv))
                PopulateFloatingProbeWidget(nv.Model);
            _state.NotifyToast(summary, ok ? (advisories.Count > 0 ? ToastKind.Warning : ToastKind.Success) : ToastKind.Danger, 3600);
        }
        finally
        {
            BtnScanOsv.IsEnabled = true;
            UpdateOsvButtonLabel();
        }
    }

    private void UpdateOsvButtonLabel()
    {
        int cvePkgs = _advisories.Count(kv => kv.Value.Count > 0);
        BtnScanOsv.Content = cvePkgs > 0 ? $"OSV · {cvePkgs} Alert(s)" : "Scan Advisories (OSV)";
    }

    private void RefreshOsvIndicatorsOnNodes()
    {
        foreach (var nv in _nodeVisuals.Values)
        {
            bool hasCve = _advisories.TryGetValue(nv.Model.Id, out var list) && list.Count > 0;
            nv.OsvDot.Visibility = hasCve ? Visibility.Visible : Visibility.Collapsed;
            nv.OsvDot.ToolTip = hasCve ? $"{list!.Count} OSV security advisory(ies)" : null;
        }
    }

    private void BtnCloseProbe_Click(object sender, RoutedEventArgs e) => ClearSelection();
    private void BtnZoomIn_Click(object sender, RoutedEventArgs e)
        => ZoomAroundPoint(WorldScale.ScaleX * 1.18, new Point(CanvasViewport.ActualWidth / 2, CanvasViewport.ActualHeight / 2));
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e)
        => ZoomAroundPoint(WorldScale.ScaleX / 1.18, new Point(CanvasViewport.ActualWidth / 2, CanvasViewport.ActualHeight / 2));
    private void BtnFitView_Click(object sender, RoutedEventArgs e) => FitViewport(animate: true);

    private async void BtnResetLayout_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(() => _state.Db.ClearNodePositions("default"));
        _savedPositions.Clear();
        _state.ViewState.IntelligenceExpandedNodeIds.Clear();
        _forcedVisibleIds.Clear();
        RenderGraph();
        FitViewport(animate: true);
        _state.NotifyToast("Cleared saved node positions and restored clean layered auto-layout.", ToastKind.Info, 2200);
    }

    private async void BtnRebuildGraph_Click(object sender, RoutedEventArgs e)
    {
        await LoadGraphAsync(forceRebuild: true);
        _state.NotifyToast("Dependency graph rebuilt from local manifests & .dist-info/METADATA.", ToastKind.Success, 2200);
    }

    // ==================== ECOSYSTEM PALETTE HELPERS ====================

    private static Brush GetEcosystemBrush(GraphEcosystem eco) => eco switch
    {
        GraphEcosystem.Python => UiRes.Brush("Accent.Meridian"),
        GraphEcosystem.DotNet => UiRes.Brush("Accent.Vector"),
        GraphEcosystem.WebNode => UiRes.Brush("Accent.Forge"),
        _ => UiRes.Brush("Text.Secondary")
    };

    private static Brush GetEcosystemSoftBrush(GraphEcosystem eco) => eco switch
    {
        GraphEcosystem.Python => UiRes.Brush("Accent.MeridianSoft"),
        GraphEcosystem.DotNet => UiRes.Brush("Accent.VectorSoft"),
        GraphEcosystem.WebNode => UiRes.Brush("Accent.ForgeSoft"),
        _ => UiRes.Brush("Surface.Raised")
    };

    private static Brush GetEcosystemBorderBrush(GraphEcosystem eco) => eco switch
    {
        GraphEcosystem.Python => UiRes.Brush("Accent.MeridianBorder"),
        GraphEcosystem.DotNet => UiRes.Brush("Accent.VectorBorder"),
        GraphEcosystem.WebNode => UiRes.Brush("Accent.ForgeBorder"),
        _ => UiRes.Brush("Border.Strong")
    };
}
