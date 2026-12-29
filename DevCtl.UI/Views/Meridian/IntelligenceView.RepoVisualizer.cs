using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.Infrastructure.Meridian;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;
using WpfPath = System.Windows.Shapes.Path;

namespace DevCtl.UI.Views.Meridian;

/// <summary>
/// Phase 2 (v0.9.7): Radial Constellation Repository Visualizer &amp; Deeper Heuristics Sub-Canvas.
/// Double-clicking any repository node zooms seamlessly into an interactive radial file tree
/// with expandable/collapsible folder wedges, VS Code-style file-type badges, Git status dots,
/// and toggleable intra-repo import/config/test-target dependency arcs.
/// </summary>
public partial class IntelligenceView
{
    private static readonly SolidColorBrush RepoTreeEdgeStroke = Freeze(Color.FromArgb(68, 132, 146, 174));
    private static readonly SolidColorBrush RepoTreeEdgeActive = Freeze(Color.FromArgb(165, 162, 180, 210));
    private static readonly SolidColorBrush RepoOrbitRingStroke = Freeze(Color.FromArgb(46, 118, 134, 164));
    private static readonly SolidColorBrush RepoConfigEdgeStroke = Freeze(Color.FromRgb(217, 168, 91));
    private static readonly SolidColorBrush RepoConfigPulseStroke = Freeze(Color.FromRgb(252, 224, 162));
    private static readonly SolidColorBrush RepoFolderBg = Freeze(Color.FromRgb(25, 24, 33));
    private static readonly SolidColorBrush RepoFileBg = Freeze(Color.FromRgb(19, 18, 24));
    private static readonly SolidColorBrush RepoFileTestBg = Freeze(Color.FromRgb(0x21, 0x18, 0x17));
    private static readonly SolidColorBrush RepoFileConfigBg = Freeze(Color.FromRgb(0x1E, 0x1B, 0x14));
    private static readonly SolidColorBrush RepoFileNotebookBg = Freeze(Color.FromRgb(0x16, 0x20, 0x22));
    private static readonly SolidColorBrush RepoFileMarkdownBg = Freeze(Color.FromRgb(0x1A, 0x1B, 0x22));
    private static readonly SolidColorBrush RepoRootBg = Freeze(Color.FromRgb(28, 25, 34));
    private static readonly SolidColorBrush ForgeCopperBrush = Freeze(Color.FromRgb(0xD2, 0x86, 0x5C));
    private static readonly SolidColorBrush AmberBrassBrush = Freeze(Color.FromRgb(0xD9, 0xA8, 0x5B));
    private static readonly SolidColorBrush MeridianTealBrush = Freeze(Color.FromRgb(0x59, 0xAF, 0xA7));
    private static readonly SolidColorBrush SlateAlloyBrush = Freeze(Color.FromRgb(0x7E, 0x93, 0xB8));
    private static readonly SolidColorBrush DogEarCutBrush = Freeze(Color.FromRgb(0x12, 0x11, 0x17));
    private static readonly SolidColorBrush GitModBrush = Freeze(Color.FromRgb(230, 176, 86));
    private static readonly SolidColorBrush GitAddBrush = Freeze(Color.FromRgb(102, 194, 138));
    private static readonly SolidColorBrush GitDelBrush = Freeze(Color.FromRgb(222, 106, 106));

    private static readonly DoubleCollection TestDashArray = FreezeDashes(4, 2.5);
    private static readonly DoubleCollection ApertureDashArray = FreezeDashes(3, 2.5);

    private static readonly Geometry CornerReticleTopLeftGeo = FreezeGeo("M0,10 L0,0 L10,0");
    private static readonly Geometry CornerReticleBottomRightGeo = FreezeGeo("M10,0 L10,10 L0,10");
    private static readonly Geometry FolderClosedGeo = FreezeGeo("M0,2 C0,0.9 0.9,0 2,0 L5.5,0 L7.2,2 L12,2 C13.1,2 14,2.9 14,4 L14,10 C14,11.1 13.1,12 12,12 L2,12 C0.9,12 0,11.1 0,10 Z");
    private static readonly Geometry FolderOpenGeo = FreezeGeo("M0,2 C0,0.9 0.9,0 2,0 L5.2,0 L6.8,2 L12,2 C12.9,2 13.6,2.6 13.8,3.4 L2.6,3.4 L0.4,10.5 L0,10 Z M2.9,4.6 L14.4,4.6 L12.5,11.2 C12.3,11.7 11.8,12 11.2,12 L1.4,12 C0.7,12 0.2,11.3 0.4,10.6 Z");
    private static readonly Geometry DogEarCutGeo = FreezeGeo("M0,0 L9,0 L9,9 Z");
    private static readonly Geometry DogEarFoldGeo = FreezeGeo("M0,0 L0,9 L9,9 Z");

    private static DoubleCollection FreezeDashes(params double[] values)
    {
        var dc = new DoubleCollection(values);
        dc.Freeze();
        return dc;
    }

    private static Geometry FreezeGeo(string pathData)
    {
        var geo = Geometry.Parse(pathData);
        geo.Freeze();
        return geo;
    }

    private static string GetFolderSemanticHex(string folderName)
    {
        var lower = (folderName ?? "").Trim().ToLowerInvariant();
        if (lower is "src" or "app" or "lib" or "core")
            return "#59AFA7"; // Meridian Teal
        if (lower is "test" or "tests" or "__tests__" || lower.EndsWith(".tests", StringComparison.Ordinal))
            return "#D2865C"; // Forge Copper
        if (lower is "docs" or ".github" or "assets" or "resources")
            return "#74A1C8"; // Vector Blue
        if (lower is "scripts" or "installer" or "tools" or "config" or "infra")
            return "#D9A85B"; // Amber Brass
        return "#7E93B8"; // Slate Alloy
    }

    private sealed class RepoNodeVisual
    {
        public required RepoTreeNode Model { get; init; }
        public required Border Root { get; init; }
        public required Border HighlightBorder { get; init; }
        public required Border GlowRing { get; init; }
        public Shape? DashedBorder { get; init; }
        public required Brush AccentBrush { get; init; }
        public required Brush RestBorderBrush { get; init; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; init; }
        public double Height { get; init; }
    }

    private sealed class RepoEdgeVisual
    {
        public required string SourceId { get; init; }
        public required string TargetId { get; init; }
        public required RepoEdgeKind Kind { get; init; }
        public required string Label { get; init; }
        public required WpfPath BasePath { get; init; }
        public WpfPath? ArrowPath { get; init; }
        public WpfPath? PulsePath { get; init; }
    }

    private bool _isRepoMode;
    private bool _isTransitioningRepoMode;
    private ProjectInfo? _activeRepoProject;
    private RepoVisualizerSnapshot? _repoSnapshot;
    private HashSet<string> _repoExpandedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (double X, double Y)> _repoManualPositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RepoNodeVisual> _repoNodeVisuals = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RepoEdgeVisual> _repoEdgeVisuals = new();

    private string _repoCategoryFilter = "ALL";
    private bool _repoHeuristicsEnabled;
    private string? _repoSelectedNodeId;
    private string? _repoHoveredNodeId;

    private RepoNodeVisual? _repoDraggingNode;
    private Point _repoDragStartScreen;
    private double _repoDragStartX;
    private double _repoDragStartY;
    private bool _repoDragMoved;

    // Saved Ecosystem viewport & selection restored verbatim on exit
    private double _savedEcoZoom = 0.88;
    private double _savedEcoPanX = 28;
    private double _savedEcoPanY = 74;
    private string? _savedEcoSelectedId;

    // ==================== SUB-CANVAS ENTRY & EXIT TRANSITIONS ====================

    private async Task EnterRepoVisualizerAsync(ProjectInfo project, NodeVisual? sourceVisual)
    {
        if (_isTransitioningRepoMode || _isRepoMode) return;
        _isTransitioningRepoMode = true;
        try
        {
            // Snapshot exact Ecosystem viewport before diving in
            _savedEcoZoom = WorldScale.ScaleX;
            _savedEcoPanX = WorldPan.X;
            _savedEcoPanY = WorldPan.Y;
            _savedEcoSelectedId = _selectedNodeId;

            ClearSelection();
            OsvWidgetCard.Visibility = Visibility.Collapsed;
            SearchResultsPopup.Visibility = Visibility.Collapsed;

            // Tactile zoom-in glide toward clicked repo node + fade out
            if (sourceVisual is not null && MotionService.EffectiveEnabled && CanvasViewport.ActualWidth > 200)
            {
                double zoomScale = Math.Clamp(WorldScale.ScaleX * 1.45, 1.05, 1.95);
                double targetPanX = CanvasViewport.ActualWidth * 0.5 - (sourceVisual.X + sourceVisual.Width / 2.0) * zoomScale;
                double targetPanY = CanvasViewport.ActualHeight * 0.5 - (sourceVisual.Y + sourceVisual.Height / 2.0) * zoomScale;
                AnimateCameraTo(zoomScale, targetPanX, targetPanY, 220);
            }
            await MotionService.FadeAsync(GraphWorld, 1.0, 0.0, 160);

            _isRepoMode = true;
            _activeRepoProject = project;
            _repoCategoryFilter = "ALL";
            _repoSelectedNodeId = null;
            _repoHoveredNodeId = null;
            _repoManualPositions.Clear();

            SwitchChromeToRepoMode(project.Name);
            TxtGraphStats.Text = $"Scanning {project.Name} constellation…";

            var cluster = _state.ResolveCluster(project.EffectivePrimaryClusterId);
            var snap = await Task.Run(() =>
                _state.RepoVisualizer.BuildSnapshotAsync(project, cluster.Name, cluster.ColorHex));
            if (!_isRepoMode) return;

            _repoSnapshot = snap;
            _repoExpandedFolders = RepoVisualizerService.ComputeDefaultExpandedFolders(snap, maxInitialNodes: 36);
            UpdateHeuristicsButtonVisual();
            SyncRepoFilterChipsUi();
            RenderRepoConstellation();
            FitRepoViewport(animate: false);

            await MotionService.FadeAsync(GraphWorld, 0.0, 1.0, 220);
        }
        finally
        {
            _isTransitioningRepoMode = false;
        }
    }

    private async Task ExitRepoVisualizerAsync()
    {
        if (_isTransitioningRepoMode || !_isRepoMode) return;
        _isTransitioningRepoMode = true;
        try
        {
            ClearRepoSelection();
            SearchResultsPopup.Visibility = Visibility.Collapsed;
            await MotionService.FadeAsync(GraphWorld, 1.0, 0.0, 140);

            StopAllRepoEdgeAnimations();
            _isRepoMode = false;
            _activeRepoProject = null;
            _repoSnapshot = null;
            _repoNodeVisuals.Clear();
            _repoEdgeVisuals.Clear();
            _repoManualPositions.Clear();

            SwitchChromeToEcosystemMode();
            RenderGraph();

            // Restore exact Ecosystem camera & selection in 0ms
            WorldScale.ScaleX = WorldScale.ScaleY = _savedEcoZoom;
            WorldPan.X = _savedEcoPanX;
            WorldPan.Y = _savedEcoPanY;
            UpdateZoomText();
            if (!string.IsNullOrEmpty(_savedEcoSelectedId) && _nodeVisuals.ContainsKey(_savedEcoSelectedId))
                SelectNode(_savedEcoSelectedId, animateCamera: false, animateProbe: false);

            await MotionService.FadeAsync(GraphWorld, 0.0, 1.0, 200);
        }
        finally
        {
            _isTransitioningRepoMode = false;
        }
    }

    private void SwitchChromeToRepoMode(string repoName)
    {
        BtnBackToEcosystem.Visibility = Visibility.Visible;
        TxtModeBadge.Text = $"INTELLIGENCE › {repoName.ToUpperInvariant()}";
        PanelScopeChips.Visibility = Visibility.Collapsed;
        PanelRepoFilterChips.Visibility = Visibility.Visible;
        PanelEcoRightControls.Visibility = Visibility.Collapsed;
        PanelRepoRightControls.Visibility = Visibility.Visible;
        PanelEcoLegend.Visibility = Visibility.Collapsed;
        PanelRepoLegend.Visibility = Visibility.Visible;
        ClusterMorphCard.Visibility = Visibility.Collapsed;

        _suppressSearchEvents = true;
        TxtGraphSearch.Text = "";
        TxtGraphSearch.Tag = "Find file, folder, or .py/.cs…";
        _suppressSearchEvents = false;

        TxtCanvasHint.Text = "Click folder to expand/collapse · Toggle Deeper Heuristics · Drag nodes · Esc to return";
    }

    private void SwitchChromeToEcosystemMode()
    {
        BtnBackToEcosystem.Visibility = Visibility.Collapsed;
        TxtModeBadge.Text = "INTELLIGENCE";
        PanelScopeChips.Visibility = Visibility.Visible;
        PanelRepoFilterChips.Visibility = Visibility.Collapsed;
        PanelEcoRightControls.Visibility = Visibility.Visible;
        PanelRepoRightControls.Visibility = Visibility.Collapsed;
        PanelEcoLegend.Visibility = Visibility.Visible;
        PanelRepoLegend.Visibility = Visibility.Collapsed;
        ClusterMorphCard.Visibility = Visibility.Visible;

        _suppressSearchEvents = true;
        TxtGraphSearch.Text = _state.ViewState.IntelligenceSearch;
        TxtGraphSearch.Tag = "Find repo or 219+ pkgs…";
        _suppressSearchEvents = false;

        TxtCanvasHint.Text = "Drag nodes · Hover/click for pulse · Double-click a repo to explore files";
    }

    // ==================== RADIAL CONSTELLATION RENDERING ====================

    private void RenderRepoConstellation()
    {
        if (_repoSnapshot is null) return;

        StopAllEdgeAnimations();
        StopAllRepoEdgeAnimations();
        BandBackdropLayer.Children.Clear();
        EdgeBaseLayer.Children.Clear();
        EdgePulseLayer.Children.Clear();
        NodeLayer.Children.Clear();
        _repoNodeVisuals.Clear();
        _repoEdgeVisuals.Clear();
        _repoHoveredNodeId = null;

        var layout = RepoVisualizerService.ComputeRadialLayout(_repoSnapshot, _repoExpandedFolders, _repoCategoryFilter);
        var byId = _repoSnapshot.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        // 0. Concentric machined orbital guide rings centered at (0, 0)
        RenderConstellationOrbitRings(layout, byId);

        // 1. Spawn crisp vector Radial Constellation nodes (RepoRoot hub, toggleable Folders, VS Code-badged Files)
        foreach (var (nodeId, pt) in layout)
        {
            if (!byId.TryGetValue(nodeId, out var node)) continue;
            var (w, h) = GetRepoNodeSize(node);
            double x = _repoManualPositions.TryGetValue(nodeId, out var manual) ? manual.X : pt.X - w / 2.0;
            double y = _repoManualPositions.TryGetValue(nodeId, out var manualY) ? manualY.Y : pt.Y - h / 2.0;

            var nv = CreateRepoNodeVisual(node, x, y, w, h);
            _repoNodeVisuals[nodeId] = nv;
            NodeLayer.Children.Add(nv.Root);
        }

        // 2. Structural radial tree edges (Parent Folder -> Child)
        foreach (var nv in _repoNodeVisuals.Values)
        {
            if (string.IsNullOrEmpty(nv.Model.ParentId) || !_repoNodeVisuals.ContainsKey(nv.Model.ParentId))
                continue;

            var treeEv = CreateRepoTreeEdgeVisual(nv.Model.ParentId, nv.Model.Id);
            _repoEdgeVisuals.Add(treeEv);
            EdgeBaseLayer.Children.Add(treeEv.BasePath);
            UpdateRepoEdgeGeometry(treeEv);
        }

        // 3. Deeper Heuristics overlay edges (Imports, Config bindings, Test Targets!)
        int activeHeuristicCount = 0;
        if (_repoHeuristicsEnabled)
        {
            var renderedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var he in _repoSnapshot.HeuristicEdges)
            {
                // If an endpoint file sits inside a collapsed folder, cleanly roll up to its nearest visible ancestor folder!
                var srcVis = ResolveNearestVisibleNodeId(he.SourceId, byId);
                var dstVis = ResolveNearestVisibleNodeId(he.TargetId, byId);
                if (srcVis is null || dstVis is null || srcVis.Equals(dstVis, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!renderedKeys.Add($"{srcVis}|{he.Kind}|{dstVis}"))
                    continue;

                var ev = CreateRepoHeuristicEdgeVisual(he with { SourceId = srcVis, TargetId = dstVis });
                _repoEdgeVisuals.Add(ev);
                EdgeBaseLayer.Children.Add(ev.BasePath);
                if (ev.ArrowPath is not null) EdgeBaseLayer.Children.Add(ev.ArrowPath);
                if (ev.PulsePath is not null) EdgePulseLayer.Children.Add(ev.PulsePath);
                UpdateRepoEdgeGeometry(ev);
                activeHeuristicCount++;
            }
        }

        var truncSuffix = _repoSnapshot.Truncated ? "+" : "";
        var heurNote = _repoHeuristicsEnabled
            ? $" · {activeHeuristicCount}/{_repoSnapshot.HeuristicEdges.Count} Links"
            : $" · {_repoSnapshot.HeuristicEdges.Count} Heuristics";
        TxtGraphStats.Text = $"{_repoSnapshot.TotalFiles}{truncSuffix} Files · {_repoSnapshot.TotalFolders} Dirs · {CodeMetricsService.FormatLoc(_repoSnapshot.TotalLoc)} LOC{heurNote} · {_repoSnapshot.ScanMs:F0} ms";

        if (!string.IsNullOrEmpty(_repoSelectedNodeId) && _repoNodeVisuals.ContainsKey(_repoSelectedNodeId))
            SelectRepoNode(_repoSelectedNodeId, animateCamera: false, animateProbe: false);
        else
            ApplyRepoHighlightState(null);
    }

    private string? ResolveNearestVisibleNodeId(string nodeId, Dictionary<string, RepoTreeNode> byId)
    {
        var cur = nodeId;
        int guard = 0;
        while (!string.IsNullOrEmpty(cur) && guard++ < 24)
        {
            if (_repoNodeVisuals.ContainsKey(cur)) return cur;
            if (!byId.TryGetValue(cur, out var node)) break;
            cur = node.ParentId;
        }
        return null;
    }

    private void RenderConstellationOrbitRings(Dictionary<string, RepoLayoutPoint> layout, Dictionary<string, RepoTreeNode> byId)
    {
        var depthRadiiLists = new Dictionary<int, List<double>>();
        foreach (var (id, pt) in layout)
        {
            if (!byId.TryGetValue(id, out var n) || n.Depth <= 0 || pt.Radius <= 10) continue;
            if (!depthRadiiLists.TryGetValue(n.Depth, out var list))
            {
                list = new List<double>();
                depthRadiiLists[n.Depth] = list;
            }
            list.Add(pt.Radius);
        }

        foreach (var (depth, list) in depthRadiiLists.OrderBy(kv => kv.Key))
        {
            list.Sort();
            double radius = list[list.Count / 2]; // Median radius keeps guide ring cleanly centered through the band!
            var ring = new Ellipse
            {
                Width = radius * 2.0,
                Height = radius * 2.0,
                Stroke = RepoOrbitRingStroke,
                StrokeThickness = 1.0,
                StrokeDashArray = new DoubleCollection { 4, 6 },
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, -radius);
            Canvas.SetTop(ring, -radius);
            BandBackdropLayer.Children.Add(ring);

            var lbl = new TextBlock
            {
                Text = $"RING 0{depth}",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 8.5,
                Foreground = GetFrozenHexBrush("#6A748A", 140),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(lbl, -18);
            Canvas.SetTop(lbl, -radius - 13);
            BandBackdropLayer.Children.Add(lbl);
        }
    }

    private static (double W, double H) GetRepoNodeSize(RepoTreeNode node)
        => RepoVisualizerService.GetNodeFootprint(node.Kind);

    private RepoNodeVisual CreateRepoNodeVisual(RepoTreeNode node, double x, double y, double w, double h)
    {
        if (node.Kind == RepoNodeKind.RepoRoot)
            return CreateRepoRootVisual(node, x, y, w, h);
        if (node.Kind == RepoNodeKind.Folder)
            return CreateRepoFolderVisual(node, x, y, w, h);
        return CreateRepoFileVisual(node, x, y, w, h);
    }

    private RepoNodeVisual CreateRepoRootVisual(RepoTreeNode node, double x, double y, double w, double h)
    {
        var accent = GetFrozenHexBrush(_repoSnapshot?.ClusterColorHex, 255, "#59AFA7");
        var reticleBrush = GetFrozenHexBrush(_repoSnapshot?.ClusterColorHex, 155, "#59AFA7");

        var glowRing = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderBrush = accent,
            BorderThickness = new Thickness(1.6),
            Opacity = 0.0,
            IsHitTestVisible = false,
            Margin = new Thickness(-3)
        };

        var card = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(12),
            Background = RepoRootBg,
            BorderBrush = accent,
            BorderThickness = new Thickness(1.6),
            Cursor = Cursors.Hand
        };

        var rootGrid = new Grid();
        rootGrid.Children.Add(glowRing);

        var innerClip = new Border { CornerRadius = new CornerRadius(10.5), ClipToBounds = true };
        var innerGrid = new Grid();

        // Gradient top accent bar (Accent.MeridianForgeStripe)
        innerGrid.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            Height = 3.0,
            Background = UiRes.Brush("Accent.MeridianForgeStripe"),
            IsHitTestVisible = false
        });

        // Corner L-reticles (top-left + bottom-right)
        innerGrid.Children.Add(new WpfPath
        {
            Data = CornerReticleTopLeftGeo,
            Stroke = reticleBrush,
            StrokeThickness = 1.25,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(5, 6, 0, 0),
            IsHitTestVisible = false
        });
        innerGrid.Children.Add(new WpfPath
        {
            Data = CornerReticleBottomRightGeo,
            Stroke = reticleBrush,
            StrokeThickness = 1.25,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 5, 5),
            IsHitTestVisible = false
        });

        var dock = new DockPanel { Margin = new Thickness(11, 8, 11, 6) };

        // Left machined Aperture Emblem (28x28)
        var aperture = new Grid
        {
            Width = 28,
            Height = 28,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        aperture.Children.Add(new Ellipse
        {
            Width = 26,
            Height = 26,
            Stroke = accent,
            StrokeThickness = 1.1,
            Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        aperture.Children.Add(new Ellipse
        {
            Width = 16,
            Height = 16,
            Stroke = accent,
            StrokeThickness = 1.0,
            StrokeDashArray = ApertureDashArray,
            Opacity = 0.72,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        // 4 cardinal crosshair ticks
        aperture.Children.Add(new Border { Width = 1.2, Height = 4.2, Background = accent, Opacity = 0.9, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top });
        aperture.Children.Add(new Border { Width = 1.2, Height = 4.2, Background = accent, Opacity = 0.9, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom });
        aperture.Children.Add(new Border { Width = 4.2, Height = 1.2, Background = accent, Opacity = 0.9, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center });
        aperture.Children.Add(new Border { Width = 4.2, Height = 1.2, Background = accent, Opacity = 0.9, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        // Center dot
        aperture.Children.Add(new Ellipse
        {
            Width = 5.5,
            Height = 5.5,
            Fill = accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(aperture, Dock.Left);
        dock.Children.Add(aperture);

        // Center text stack
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = "REPO ROOT",
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 8,
            FontWeight = FontWeights.Bold,
            Foreground = accent
        });
        stack.Children.Add(new TextBlock
        {
            Text = node.Name,
            FontFamily = (FontFamily)Application.Current.Resources["Font.UI"],
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = UiRes.Brush("Text.Primary"),
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"{_repoSnapshot?.TotalFiles ?? 0} files · {CodeMetricsService.FormatLoc(_repoSnapshot?.TotalLoc ?? 0)} LOC",
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 8.8,
            Foreground = UiRes.Brush("Text.Muted"),
            Margin = new Thickness(0, 1.5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        dock.Children.Add(stack);
        innerGrid.Children.Add(dock);
        innerClip.Child = innerGrid;
        rootGrid.Children.Add(innerClip);

        card.Child = rootGrid;
        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);

        var nv = new RepoNodeVisual
        {
            Model = node,
            Root = card,
            HighlightBorder = card,
            GlowRing = glowRing,
            AccentBrush = accent,
            RestBorderBrush = accent,
            X = x,
            Y = y,
            Width = w,
            Height = h
        };
        WireRepoNodeEvents(nv);
        return nv;
    }

    private RepoNodeVisual CreateRepoFolderVisual(RepoTreeNode node, double x, double y, double w, double h)
    {
        var semHex = GetFolderSemanticHex(node.Name);
        var accent = GetFrozenHexBrush(semHex, 255, "#7E93B8");
        var soft = GetFrozenHexBrush(semHex, 36, "#7E93B8");
        var tabBg = GetFrozenHexBrush(semHex, 46, "#7E93B8");
        var tabBorder = GetFrozenHexBrush(semHex, 138, "#7E93B8");

        bool isExpandedFolder = _repoExpandedFolders.Contains(node.Id);
        var restBorder = isExpandedFolder
            ? GetFrozenHexBrush(semHex, 145, "#7E93B8")
            : GetFrozenHexBrush(semHex, 78, "#7E93B8");

        // Transparent outer wrapper holding 2-row Grid (Row 0 = 8px tab, Row 1 = folder body)
        var wrapper = new Border
        {
            Width = w,
            Height = h,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };

        var outerGrid = new Grid();
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top-left protruding Folder Tab (overlaps body top by 1px cleanly)
        var tab = new Border
        {
            Width = 56,
            Height = 9,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, -1),
            CornerRadius = new CornerRadius(4, 4, 0, 0),
            Background = tabBg,
            BorderBrush = tabBorder,
            BorderThickness = new Thickness(1.05, 1.05, 1.05, 0),
            IsHitTestVisible = false
        };
        Grid.SetRow(tab, 0);
        Panel.SetZIndex(tab, 2);
        outerGrid.Children.Add(tab);

        // GlowRing wraps the folder body cleanly inside Row 1
        var glowRing = new Border
        {
            CornerRadius = new CornerRadius(2, 8, 8, 8),
            BorderBrush = accent,
            BorderThickness = new Thickness(1.6),
            Opacity = 0.0,
            IsHitTestVisible = false,
            Margin = new Thickness(-3)
        };
        Grid.SetRow(glowRing, 1);
        outerGrid.Children.Add(glowRing);

        // Main folder body
        var bodyBorder = new Border
        {
            CornerRadius = new CornerRadius(0, 6, 6, 6),
            Background = RepoFolderBg,
            BorderBrush = restBorder,
            BorderThickness = new Thickness(1.05)
        };
        Grid.SetRow(bodyBorder, 1);

        var innerClip = new Border { CornerRadius = new CornerRadius(0, 5, 5, 5), ClipToBounds = true };
        var innerGrid = new Grid();
        innerGrid.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 3.0,
            Background = accent,
            IsHitTestVisible = false
        });

        var dock = new DockPanel { Margin = new Thickness(9, 4, 8, 4) };

        // Left: Crisp vector Folder Icon Path + chevron
        var iconStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        iconStack.Children.Add(new WpfPath
        {
            Data = isExpandedFolder ? FolderOpenGeo : FolderClosedGeo,
            Fill = accent,
            Width = 14,
            Height = 12,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            IsHitTestVisible = false
        });
        iconStack.Children.Add(new TextBlock
        {
            Text = isExpandedFolder ? "▾" : "▸",
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(iconStack, Dock.Left);
        dock.Children.Add(iconStack);

        // Right: Descendant file count pill
        if (node.TotalDescendantFiles > 0)
        {
            var cntPill = new Border
            {
                Background = isExpandedFolder ? UiRes.Brush("Surface.Raised") : soft,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4.5, 1, 4.5, 1),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            cntPill.Child = new TextBlock
            {
                Text = isExpandedFolder ? $"{node.TotalDescendantFiles}" : $"+{node.TotalDescendantFiles}",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 8.5,
                FontWeight = FontWeights.Bold,
                Foreground = isExpandedFolder ? UiRes.Brush("Text.Muted") : accent
            };
            DockPanel.SetDock(cntPill, Dock.Right);
            dock.Children.Add(cntPill);
        }

        // Center: Folder name + metadata subline
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = node.Name,
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 10.8,
            FontWeight = FontWeights.SemiBold,
            Foreground = UiRes.Brush("Text.Primary"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = isExpandedFolder ? $"{node.DirectChildCount} items · open" : $"{node.DirectChildCount} items · collapsed",
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 8.6,
            Foreground = UiRes.Brush("Text.Muted"),
            Margin = new Thickness(0, 1.5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        dock.Children.Add(stack);

        innerGrid.Children.Add(dock);
        innerClip.Child = innerGrid;
        bodyBorder.Child = innerClip;
        outerGrid.Children.Add(bodyBorder);

        wrapper.Child = outerGrid;
        Canvas.SetLeft(wrapper, x);
        Canvas.SetTop(wrapper, y);

        var nv = new RepoNodeVisual
        {
            Model = node,
            Root = wrapper,
            HighlightBorder = bodyBorder,
            GlowRing = glowRing,
            AccentBrush = accent,
            RestBorderBrush = restBorder,
            X = x,
            Y = y,
            Width = w,
            Height = h
        };
        WireRepoNodeEvents(nv);
        return nv;
    }

    private RepoNodeVisual CreateRepoFileVisual(RepoTreeNode node, double x, double y, double w, double h)
    {
        var ext = (node.Extension ?? "").Trim().ToLowerInvariant();
        bool isTest = node.IsTestFile;
        bool isConfig = !isTest && node.IsConfigFile;
        bool isNotebook = !isTest && !isConfig && ext == ".ipynb";
        bool isMarkdown = !isTest && !isConfig && ext == ".md";
        bool isSource = !isTest && !isConfig && !isNotebook && !isMarkdown;

        Brush accent;
        Brush bg;
        Brush restBorder;
        if (isTest)
        {
            accent = ForgeCopperBrush;
            bg = RepoFileTestBg;
            restBorder = GetFrozenHexBrush("#D2865C", 130);
        }
        else if (isConfig)
        {
            accent = AmberBrassBrush;
            bg = RepoFileConfigBg;
            restBorder = GetFrozenHexBrush("#D9A85B", 115);
        }
        else if (isNotebook)
        {
            accent = MeridianTealBrush;
            bg = RepoFileNotebookBg;
            restBorder = GetFrozenHexBrush("#59AFA7", 115);
        }
        else if (isMarkdown)
        {
            accent = SlateAlloyBrush;
            bg = RepoFileMarkdownBg;
            restBorder = GetFrozenHexBrush("#7E93B8", 105);
        }
        else
        {
            accent = GetFrozenHexBrush(node.ColorHex, 255, "#8E9BB8");
            bg = RepoFileBg;
            restBorder = UiRes.Brush("Border.Subtle");
        }

        var langAccent = GetFrozenHexBrush(node.ColorHex, 255, "#8E9BB8");
        var langSoft = GetFrozenHexBrush(node.ColorHex, 38, "#8E9BB8");

        var glowRing = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderBrush = accent,
            BorderThickness = new Thickness(1.6),
            Opacity = 0.0,
            IsHitTestVisible = false,
            Margin = new Thickness(-3)
        };

        // Test files use a dashed Rectangle overlay instead of a solid BorderStroke
        var card = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(isSource ? 5 : 5, isSource ? 2 : 5, 5, 5),
            Background = bg,
            BorderBrush = isTest ? Brushes.Transparent : restBorder,
            BorderThickness = new Thickness(isTest ? 0 : 1.05),
            Cursor = Cursors.Hand
        };

        var rootGrid = new Grid();
        rootGrid.Children.Add(glowRing);

        var innerClip = new Border
        {
            CornerRadius = new CornerRadius(isSource ? 4 : 4, isSource ? 1 : 4, 4, 4),
            ClipToBounds = true
        };
        var innerGrid = new Grid();

        Shape? dashedBorder = null;
        if (isTest)
        {
            dashedBorder = new Rectangle
            {
                RadiusX = 5,
                RadiusY = 5,
                Stroke = restBorder,
                StrokeThickness = 1.15,
                StrokeDashArray = TestDashArray,
                IsHitTestVisible = false
            };
            innerGrid.Children.Add(dashedBorder);
        }
        else if (isConfig)
        {
            // Double-hairline Amber-Brass left bracket
            var bracket = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 6,
                IsHitTestVisible = false
            };
            bracket.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 1.5, Background = AmberBrassBrush });
            bracket.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3.5, 0, 0, 0), Width = 1.5, Background = AmberBrassBrush, Opacity = 0.65 });
            bracket.Children.Add(new Border { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Width = 5, Height = 1.5, Background = AmberBrassBrush });
            bracket.Children.Add(new Border { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left, Width = 5, Height = 1.5, Background = AmberBrassBrush });
            innerGrid.Children.Add(bracket);
        }
        else if (isMarkdown)
        {
            // Double vertical book-spine lines
            var spine = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 5,
                IsHitTestVisible = false
            };
            spine.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 1.5, Background = SlateAlloyBrush });
            spine.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3.5, 0, 0, 0), Width = 1.5, Background = SlateAlloyBrush, Opacity = 0.55 });
            innerGrid.Children.Add(spine);
        }
        else if (isSource)
        {
            // Vibrant language-colored left vertical bar
            innerGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 3.0,
                Background = langAccent,
                IsHitTestVisible = false
            });
        }

        // Source Code top-right folded document corner dog-ear
        if (isSource)
        {
            var dogEar = new Grid
            {
                Width = 9,
                Height = 9,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            };
            dogEar.Children.Add(new WpfPath { Data = DogEarCutGeo, Fill = DogEarCutBrush });
            dogEar.Children.Add(new WpfPath { Data = DogEarFoldGeo, Fill = GetFrozenHexBrush(node.ColorHex, 115, "#8E9BB8") });
            innerGrid.Children.Add(dogEar);
        }

        double leftPad = (isConfig || isMarkdown) ? 10 : (isSource ? 9 : 8);
        var dock = new DockPanel { Margin = new Thickness(leftPad, 5, isSource ? 10 : 8, 5) };

        // Left category marker
        if (isTest)
        {
            var diamond = new Grid
            {
                Width = 17,
                Height = 17,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            diamond.Children.Add(new Rectangle
            {
                Width = 12,
                Height = 12,
                Fill = GetFrozenHexBrush("#D2865C", 34),
                Stroke = ForgeCopperBrush,
                StrokeThickness = 1.0,
                RadiusX = 1.5,
                RadiusY = 1.5,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(45)
            });
            diamond.Children.Add(new TextBlock
            {
                Text = "✓",
                FontSize = 8.5,
                FontWeight = FontWeights.Bold,
                Foreground = ForgeCopperBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -0.5, 0, 0)
            });
            DockPanel.SetDock(diamond, Dock.Left);
            dock.Children.Add(diamond);
        }
        else if (isConfig)
        {
            var cfgLeft = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            cfgLeft.Children.Add(new TextBlock
            {
                Text = "⚙",
                FontSize = 10.5,
                Foreground = AmberBrassBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            });
            var extBadge = new Border
            {
                Background = GetFrozenHexBrush("#D9A85B", 30),
                BorderBrush = GetFrozenHexBrush("#D9A85B", 110),
                BorderThickness = new Thickness(0.8),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(3.5, 1, 3.5, 1),
                VerticalAlignment = VerticalAlignment.Center
            };
            extBadge.Child = new TextBlock
            {
                Text = node.BadgeText,
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 8,
                FontWeight = FontWeights.Bold,
                Foreground = AmberBrassBrush
            };
            cfgLeft.Children.Add(extBadge);
            DockPanel.SetDock(cfgLeft, Dock.Left);
            dock.Children.Add(cfgLeft);
        }
        else if (isNotebook)
        {
            // 3 stacked vertical cell-bars representing Jupyter notebook cells
            var cells = new StackPanel
            {
                Orientation = Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            };
            for (int i = 0; i < 3; i++)
            {
                cells.Children.Add(new Border
                {
                    Width = 3.5,
                    Height = 7.5,
                    CornerRadius = new CornerRadius(1),
                    Background = MeridianTealBrush,
                    Opacity = i == 1 ? 0.55 : 0.95,
                    Margin = new Thickness(0, i == 0 ? 0 : 2, 0, 0)
                });
            }
            DockPanel.SetDock(cells, Dock.Left);
            dock.Children.Add(cells);
        }
        else if (isSource)
        {
            var badge = new Border
            {
                Background = langSoft,
                BorderBrush = GetFrozenHexBrush(node.ColorHex, 115, "#8E9BB8"),
                BorderThickness = new Thickness(0.8),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Child = new TextBlock
            {
                Text = node.BadgeText,
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 8.2,
                FontWeight = FontWeights.Bold,
                Foreground = langAccent
            };
            DockPanel.SetDock(badge, Dock.Left);
            dock.Children.Add(badge);
        }

        // Right micro-pill
        if (isTest)
        {
            var rightStack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };
            var tstPill = new Border
            {
                Background = UiRes.Brush("Accent.ForgeSoft"),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(3.5, 0.5, 3.5, 0.5),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            tstPill.Child = new TextBlock
            {
                Text = "TST",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 7.5,
                FontWeight = FontWeights.Bold,
                Foreground = ForgeCopperBrush
            };
            rightStack.Children.Add(tstPill);
            rightStack.Children.Add(new TextBlock
            {
                Text = node.BadgeText,
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 7.2,
                FontWeight = FontWeights.SemiBold,
                Foreground = langAccent,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 1.5, 1, 0)
            });
            DockPanel.SetDock(rightStack, Dock.Right);
            dock.Children.Add(rightStack);
        }
        else if (isConfig || isNotebook || isMarkdown)
        {
            string pillText = isConfig ? "CFG" : (isNotebook ? "NB" : "MD");
            var pillBg = isConfig ? GetFrozenHexBrush("#D9A85B", 34)
                : isNotebook ? GetFrozenHexBrush("#59AFA7", 36)
                : GetFrozenHexBrush("#7E93B8", 34);
            var tagPill = new Border
            {
                Background = pillBg,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 0.5, 4, 0.5),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            tagPill.Child = new TextBlock
            {
                Text = pillText,
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 8,
                FontWeight = FontWeights.Bold,
                Foreground = accent
            };
            DockPanel.SetDock(tagPill, Dock.Right);
            dock.Children.Add(tagPill);
        }

        // Center: filename + LOC/size subtitle
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = node.Name,
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 10.6,
            FontWeight = FontWeights.Medium,
            Foreground = UiRes.Brush("Text.Primary"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = node.LineCount > 0 ? $"{node.LineCount} LOC · {FormatBytes(node.SizeBytes)}" : FormatBytes(node.SizeBytes),
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 8.6,
            Foreground = UiRes.Brush("Text.Muted"),
            Margin = new Thickness(0, 1.5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        dock.Children.Add(stack);

        innerGrid.Children.Add(dock);
        innerClip.Child = innerGrid;
        rootGrid.Children.Add(innerClip);

        // Git status indicator dot (offset slightly left of dog-ear on source files)
        if (node.GitState != RepoFileGitState.Clean)
        {
            var dotFill = node.GitState switch
            {
                RepoFileGitState.Added or RepoFileGitState.Untracked => GitAddBrush,
                RepoFileGitState.Deleted => GitDelBrush,
                _ => GitModBrush
            };
            rootGrid.Children.Add(new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = dotFill,
                Stroke = DotStrokeDark,
                StrokeThickness = 1.4,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -3, isSource ? 9 : -3, 0),
                ToolTip = $"Git status: {node.GitState}"
            });
        }

        card.Child = rootGrid;
        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);

        var nv = new RepoNodeVisual
        {
            Model = node,
            Root = card,
            HighlightBorder = card,
            GlowRing = glowRing,
            DashedBorder = dashedBorder,
            AccentBrush = accent,
            RestBorderBrush = restBorder,
            X = x,
            Y = y,
            Width = w,
            Height = h
        };
        WireRepoNodeEvents(nv);
        return nv;
    }

    private void WireRepoNodeEvents(RepoNodeVisual nv)
    {
        var node = nv.Model;
        nv.Root.MouseEnter += (_, _) =>
        {
            if (_repoSelectedNodeId != node.Id)
            {
                if (nv.DashedBorder is not null) nv.DashedBorder.Stroke = nv.AccentBrush;
                else nv.HighlightBorder.BorderBrush = nv.AccentBrush;
            }
            if (_repoSelectedNodeId is null && _repoDraggingNode is null)
            {
                _repoHoveredNodeId = node.Id;
                ApplyRepoHoverPulses(node.Id);
            }
        };
        nv.Root.MouseLeave += (_, _) =>
        {
            if (_repoSelectedNodeId != node.Id)
            {
                if (nv.DashedBorder is not null) nv.DashedBorder.Stroke = nv.RestBorderBrush;
                else nv.HighlightBorder.BorderBrush = nv.RestBorderBrush;
            }
            if (_repoSelectedNodeId is null && _repoHoveredNodeId == node.Id)
            {
                _repoHoveredNodeId = null;
                ClearRepoHoverPulses();
            }
        };
        nv.Root.MouseLeftButtonDown += (_, e) => OnRepoNodeMouseDown(nv, e);
        nv.Root.MouseMove += (_, e) => OnRepoNodeMouseMove(nv, e);
        nv.Root.MouseLeftButtonUp += (_, e) => OnRepoNodeMouseUp(nv, e);
    }

    private RepoEdgeVisual CreateRepoTreeEdgeVisual(string sourceId, string targetId)
    {
        var path = new WpfPath
        {
            Stroke = RepoTreeEdgeStroke,
            StrokeThickness = 1.05,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        return new RepoEdgeVisual
        {
            SourceId = sourceId,
            TargetId = targetId,
            Kind = RepoEdgeKind.Contains,
            Label = "contains",
            BasePath = path
        };
    }

    private RepoEdgeVisual CreateRepoHeuristicEdgeVisual(RepoHeuristicEdge he)
    {
        var (stroke, pulse, dashed) = he.Kind switch
        {
            RepoEdgeKind.TestTarget => (ForgeEdgeStroke, ForgePulseStroke, false),
            RepoEdgeKind.ConfigReference => (RepoConfigEdgeStroke, RepoConfigPulseStroke, true),
            _ => (MeridianEdgeStroke, MeridianPulseStroke, false)
        };

        var basePath = new WpfPath
        {
            Stroke = stroke,
            StrokeThickness = 1.35,
            Opacity = 0.52,
            StrokeDashArray = dashed ? new DoubleCollection { 4, 3 } : null,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        var arrowPath = new WpfPath
        {
            Fill = stroke,
            Opacity = 0.65,
            IsHitTestVisible = false
        };
        var pulsePath = new WpfPath
        {
            Stroke = pulse,
            StrokeThickness = 2.2,
            StrokeDashArray = new DoubleCollection { 4.5, 24.0 },
            StrokeDashCap = PenLineCap.Round,
            Opacity = 0.0,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        return new RepoEdgeVisual
        {
            SourceId = he.SourceId,
            TargetId = he.TargetId,
            Kind = he.Kind,
            Label = he.Label,
            BasePath = basePath,
            ArrowPath = arrowPath,
            PulsePath = pulsePath
        };
    }

    private void UpdateRepoEdgeGeometry(RepoEdgeVisual ev)
    {
        if (!_repoNodeVisuals.TryGetValue(ev.SourceId, out var src) ||
            !_repoNodeVisuals.TryGetValue(ev.TargetId, out var dst))
            return;

        double sx = src.X + src.Width / 2.0;
        double sy = src.Y + src.Height / 2.0;
        double dx = dst.X + dst.Width / 2.0;
        double dy = dst.Y + dst.Height / 2.0;

        var vec = new System.Windows.Vector(dx - sx, dy - sy);
        if (vec.Length < 1.0) return;

        Point p0 = IntersectRectBoundary(sx, sy, src.Width / 2.0, src.Height / 2.0, vec);
        Point p3 = IntersectRectBoundary(dx, dy, dst.Width / 2.0, dst.Height / 2.0, -vec);

        PathGeometry geo;
        Point ctrlEnd;
        if (ev.Kind == RepoEdgeKind.Contains)
        {
            // Gentle radial spline curving subtly from inner ring toward outer ring
            var mid = new Point((p0.X + p3.X) * 0.5, (p0.Y + p3.Y) * 0.5);
            var radialPull = new Point(mid.X * 0.94, mid.Y * 0.94);
            var fig = new PathFigure { StartPoint = p0, IsClosed = false };
            fig.Segments.Add(new QuadraticBezierSegment(radialPull, p3, isStroked: true));
            geo = new PathGeometry(new[] { fig });
            ctrlEnd = radialPull;
        }
        else
        {
            // Curved orbital arc bowing toward the constellation center (0,0) so heuristic links never cut straight through nodes
            var mid = new Point((p0.X + p3.X) * 0.5, (p0.Y + p3.Y) * 0.5);
            var perp = new System.Windows.Vector(-(p3.Y - p0.Y), p3.X - p0.X);
            if (perp.Length > 0.001) perp.Normalize();
            double bow = Math.Clamp(vec.Length * 0.22, 26, 130);
            var ctrl = new Point(mid.X * 0.78 + perp.X * (bow * 0.35), mid.Y * 0.78 + perp.Y * (bow * 0.35));

            var fig = new PathFigure { StartPoint = p0, IsClosed = false };
            fig.Segments.Add(new QuadraticBezierSegment(ctrl, p3, isStroked: true));
            geo = new PathGeometry(new[] { fig });
            ctrlEnd = ctrl;
        }

        geo.Freeze();
        ev.BasePath.Data = geo;
        if (ev.PulsePath is not null) ev.PulsePath.Data = geo;

        if (ev.ArrowPath is not null)
        {
            var dir = new System.Windows.Vector(p3.X - ctrlEnd.X, p3.Y - ctrlEnd.Y);
            if (dir.Length < 0.001) dir = new System.Windows.Vector(p3.X - p0.X, p3.Y - p0.Y);
            if (dir.Length > 0.001)
            {
                dir.Normalize();
                var perp = new System.Windows.Vector(-dir.Y, dir.X);
                const double len = 7.0;
                const double halfW = 3.4;
                var aFig = new PathFigure { StartPoint = p3, IsClosed = true, IsFilled = true };
                aFig.Segments.Add(new LineSegment(p3 - dir * len + perp * halfW, false));
                aFig.Segments.Add(new LineSegment(p3 - dir * len - perp * halfW, false));
                var aGeo = new PathGeometry(new[] { aFig });
                aGeo.Freeze();
                ev.ArrowPath.Data = aGeo;
            }
        }
    }

    private static Point IntersectRectBoundary(double cx, double cy, double halfW, double halfH, System.Windows.Vector dir)
    {
        double ax = Math.Abs(dir.X);
        double ay = Math.Abs(dir.Y);
        if (ax < 0.0001 && ay < 0.0001) return new Point(cx, cy);
        double scale = Math.Min(
            ax > 0.0001 ? halfW / ax : double.PositiveInfinity,
            ay > 0.0001 ? halfH / ay : double.PositiveInfinity);
        return new Point(cx + dir.X * scale, cy + dir.Y * scale);
    }

    private void RefreshRepoEdgesForNode(string nodeId)
    {
        foreach (var ev in _repoEdgeVisuals)
        {
            if (ev.SourceId.Equals(nodeId, StringComparison.OrdinalIgnoreCase) ||
                ev.TargetId.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
            {
                UpdateRepoEdgeGeometry(ev);
            }
        }
    }

    // ==================== REPO NODE DRAG, FOLDER TOGGLE & FOCUS PULSES ====================

    private void OnRepoNodeMouseDown(RepoNodeVisual nv, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SearchResultsPopup.Visibility = Visibility.Collapsed;

        _repoDraggingNode = nv;
        _repoDragStartScreen = e.GetPosition(CanvasViewport);
        _repoDragStartX = nv.X;
        _repoDragStartY = nv.Y;
        _repoDragMoved = false;
        nv.Root.CaptureMouse();
        Panel.SetZIndex(nv.Root, 15);
    }

    private void OnRepoNodeMouseMove(RepoNodeVisual nv, MouseEventArgs e)
    {
        if (_repoDraggingNode != nv || e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;

        var cur = e.GetPosition(CanvasViewport);
        double dxScreen = cur.X - _repoDragStartScreen.X;
        double dyScreen = cur.Y - _repoDragStartScreen.Y;
        if (!_repoDragMoved && (Math.Abs(dxScreen) > 5 || Math.Abs(dyScreen) > 5))
            _repoDragMoved = true;
        if (!_repoDragMoved) return;

        double scale = Math.Max(0.2, WorldScale.ScaleX);
        nv.X = _repoDragStartX + dxScreen / scale;
        nv.Y = _repoDragStartY + dyScreen / scale;
        Canvas.SetLeft(nv.Root, nv.X);
        Canvas.SetTop(nv.Root, nv.Y);
        RefreshRepoEdgesForNode(nv.Model.Id);
        if (_repoSelectedNodeId == nv.Model.Id)
            PositionRepoFloatingProbeWidget();
    }

    private void OnRepoNodeMouseUp(RepoNodeVisual nv, MouseButtonEventArgs e)
    {
        if (_repoDraggingNode != nv) return;
        e.Handled = true;
        nv.Root.ReleaseMouseCapture();
        _repoDraggingNode = null;

        if (_repoDragMoved)
        {
            _repoManualPositions[nv.Model.Id] = (nv.X, nv.Y);
            TxtCanvasHint.Text = $"Moved '{nv.Model.Name}' · Click Reset Layout to snap back to radial rings";
            return;
        }

        if (nv.Model.Kind == RepoNodeKind.Folder)
        {
            ToggleRepoFolder(nv.Model.Id);
            return;
        }

        SelectRepoNode(nv.Model.Id, animateCamera: true, animateProbe: true);
    }

    private void ToggleRepoFolder(string folderId)
    {
        bool opening = !_repoExpandedFolders.Contains(folderId);
        if (opening) _repoExpandedFolders.Add(folderId);
        else _repoExpandedFolders.Remove(folderId);

        _repoSelectedNodeId = folderId;
        RenderRepoConstellation();
        if (_repoNodeVisuals.ContainsKey(folderId))
            SelectRepoNode(folderId, animateCamera: true, animateProbe: true);
    }

    private void ApplyRepoHoverPulses(string hoveredId)
    {
        foreach (var ev in _repoEdgeVisuals)
        {
            bool adj = ev.SourceId.Equals(hoveredId, StringComparison.OrdinalIgnoreCase) ||
                       ev.TargetId.Equals(hoveredId, StringComparison.OrdinalIgnoreCase);

            if (ev.Kind == RepoEdgeKind.Contains)
            {
                ev.BasePath.Stroke = adj ? RepoTreeEdgeActive : RepoTreeEdgeStroke;
                ev.BasePath.StrokeThickness = adj ? 1.65 : 1.05;
                continue;
            }

            if (adj && ev.PulsePath is not null)
            {
                ev.BasePath.Opacity = 0.95;
                ev.BasePath.StrokeThickness = 2.1;
                if (ev.ArrowPath is not null) ev.ArrowPath.Opacity = 1.0;
                ev.PulsePath.Opacity = 0.92;
                ev.PulsePath.Visibility = Visibility.Visible;
                StartEdgePulse(ev.PulsePath, 1.5);
            }
            else if (ev.PulsePath is not null)
            {
                ev.BasePath.Opacity = 0.25;
                ev.BasePath.StrokeThickness = 1.2;
                if (ev.ArrowPath is not null) ev.ArrowPath.Opacity = 0.25;
                ev.PulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
                ev.PulsePath.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ClearRepoHoverPulses()
    {
        foreach (var ev in _repoEdgeVisuals)
        {
            if (ev.Kind == RepoEdgeKind.Contains)
            {
                ev.BasePath.Stroke = RepoTreeEdgeStroke;
                ev.BasePath.StrokeThickness = 1.05;
                continue;
            }
            ev.BasePath.Opacity = 0.52;
            ev.BasePath.StrokeThickness = 1.35;
            if (ev.ArrowPath is not null) ev.ArrowPath.Opacity = 0.65;
            if (ev.PulsePath is not null)
            {
                ev.PulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
                ev.PulsePath.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplyRepoHighlightState(string? focusId)
    {
        StopAllRepoEdgeAnimations();
        if (string.IsNullOrEmpty(focusId) || !_repoNodeVisuals.ContainsKey(focusId))
        {
            foreach (var nv in _repoNodeVisuals.Values)
            {
                nv.Root.Opacity = 1.0;
                nv.GlowRing.Opacity = 0.0;
                if (nv.DashedBorder is not null) nv.DashedBorder.Stroke = nv.RestBorderBrush;
                else nv.HighlightBorder.BorderBrush = nv.RestBorderBrush;
                Panel.SetZIndex(nv.Root, 1);
            }
            ClearRepoHoverPulses();
            return;
        }

        var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { focusId };
        foreach (var ev in _repoEdgeVisuals)
        {
            if (ev.SourceId.Equals(focusId, StringComparison.OrdinalIgnoreCase)) connected.Add(ev.TargetId);
            if (ev.TargetId.Equals(focusId, StringComparison.OrdinalIgnoreCase)) connected.Add(ev.SourceId);
        }

        foreach (var nv in _repoNodeVisuals.Values)
        {
            bool isSelf = nv.Model.Id.Equals(focusId, StringComparison.OrdinalIgnoreCase);
            bool isConn = connected.Contains(nv.Model.Id);
            nv.Root.Opacity = isSelf || isConn ? 1.0 : 0.25;
            nv.GlowRing.Opacity = isSelf ? 0.95 : (isConn ? 0.42 : 0.0);
            var targetBrush = isSelf ? nv.AccentBrush : (isConn ? nv.AccentBrush : UiRes.Brush("Border.Subtle"));
            if (nv.DashedBorder is not null) nv.DashedBorder.Stroke = targetBrush;
            else nv.HighlightBorder.BorderBrush = targetBrush;
            Panel.SetZIndex(nv.Root, isSelf ? 10 : (isConn ? 5 : 1));
        }

        foreach (var ev in _repoEdgeVisuals)
        {
            bool adj = ev.SourceId.Equals(focusId, StringComparison.OrdinalIgnoreCase) ||
                       ev.TargetId.Equals(focusId, StringComparison.OrdinalIgnoreCase);

            if (ev.Kind == RepoEdgeKind.Contains)
            {
                ev.BasePath.Stroke = adj ? RepoTreeEdgeActive : RepoTreeEdgeStroke;
                ev.BasePath.StrokeThickness = adj ? 1.7 : 0.9;
                ev.BasePath.Opacity = adj ? 0.95 : 0.22;
                continue;
            }

            if (adj && ev.PulsePath is not null)
            {
                ev.BasePath.Opacity = 0.95;
                ev.BasePath.StrokeThickness = 2.2;
                if (ev.ArrowPath is not null) ev.ArrowPath.Opacity = 1.0;
                ev.PulsePath.Opacity = 0.95;
                ev.PulsePath.Visibility = Visibility.Visible;
                StartEdgePulse(ev.PulsePath, 1.35);
            }
            else if (ev.PulsePath is not null)
            {
                ev.BasePath.Opacity = 0.14;
                ev.BasePath.StrokeThickness = 1.0;
                if (ev.ArrowPath is not null) ev.ArrowPath.Opacity = 0.14;
                ev.PulsePath.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void StopAllRepoEdgeAnimations()
    {
        foreach (var ev in _repoEdgeVisuals)
        {
            if (ev.PulsePath is not null)
            {
                ev.PulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
                ev.PulsePath.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ==================== REPO FLOATING PROBE WIDGET ====================

    private void SelectRepoNode(string nodeId, bool animateCamera, bool animateProbe)
    {
        if (_repoSnapshot is null || !_repoNodeVisuals.TryGetValue(nodeId, out var nv)) return;

        _repoSelectedNodeId = nodeId;
        ApplyRepoHighlightState(nodeId);
        PopulateRepoProbeWidget(nv);

        if (animateCamera && CanvasViewport.ActualWidth > 200 && CanvasViewport.ActualHeight > 200)
        {
            double targetScale = Math.Clamp(WorldScale.ScaleX < 0.72 ? 0.88 : WorldScale.ScaleX, 0.55, 1.45);
            double desiredScreenX = Math.Max(220, CanvasViewport.ActualWidth * 0.36);
            double desiredScreenY = CanvasViewport.ActualHeight * 0.48;
            double targetPanX = desiredScreenX - (nv.X + nv.Width / 2.0) * targetScale;
            double targetPanY = desiredScreenY - (nv.Y + nv.Height / 2.0) * targetScale;
            AnimateCameraTo(targetScale, targetPanX, targetPanY, 280);
        }

        ProbeCard.Visibility = Visibility.Visible;
        ProbeLeaderLine.Visibility = Visibility.Visible;
        ProbeAnchorDot.Visibility = Visibility.Visible;
        PositionRepoFloatingProbeWidget();

        if (animateProbe)
            _ = MotionService.PopInAsync(ProbeCard, 200);
    }

    private void ClearRepoSelection()
    {
        _repoSelectedNodeId = null;
        ProbeCard.Visibility = Visibility.Collapsed;
        ProbeLeaderLine.Visibility = Visibility.Collapsed;
        ProbeAnchorDot.Visibility = Visibility.Collapsed;
        ApplyRepoHighlightState(null);
    }

    private void PopulateRepoProbeWidget(RepoNodeVisual nv)
    {
        if (_repoSnapshot is null) return;
        var node = nv.Model;
        var byId = _repoSnapshot.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        ProbeTopStripe.Background = nv.AccentBrush;
        ProbeCard.BorderBrush = nv.AccentBrush;
        ProbeLeaderLine.Stroke = nv.AccentBrush;
        ProbeAnchorDot.Fill = nv.AccentBrush;

        // Hide ecosystem-only sections
        BoxProbeOutdated.Visibility = Visibility.Collapsed;
        BoxProbeClusters.Visibility = Visibility.Collapsed;
        BoxProbeOsv.Visibility = Visibility.Collapsed;

        TxtProbeKind.Text = node.Kind switch
        {
            RepoNodeKind.RepoRoot => "REPOSITORY ROOT",
            RepoNodeKind.Folder => "FOLDER NODE",
            _ => node.IsTestFile ? $"TEST · {node.Language.ToUpperInvariant()}"
                : node.IsConfigFile ? $"CONFIG · {node.BadgeText}"
                : node.Language.ToUpperInvariant()
        };
        ProbeKindBadge.Background = GetFrozenHexBrush(node.ColorHex, 38, "#59AFA7");
        TxtProbeKind.Foreground = nv.AccentBrush;

        TxtProbeVer.Text = node.Kind switch
        {
            RepoNodeKind.RepoRoot => $"{_repoSnapshot.TotalFiles} files · {CodeMetricsService.FormatLoc(_repoSnapshot.TotalLoc)} LOC",
            RepoNodeKind.Folder => $"{node.TotalDescendantFiles} files",
            _ => $"{node.LineCount} LOC · {FormatBytes(node.SizeBytes)}"
        };
        ProbeVerBadge.Visibility = Visibility.Visible;

        // Git status badge
        if (node.GitState != RepoFileGitState.Clean)
        {
            TxtProbeBlast.Text = node.GitState.ToString().ToUpperInvariant();
            (ProbeBlastBadge.Background, TxtProbeBlast.Foreground) = node.GitState switch
            {
                RepoFileGitState.Added or RepoFileGitState.Untracked => (UiRes.Brush("Semantic.SuccessSoft"), UiRes.Brush("Semantic.Success")),
                RepoFileGitState.Deleted => (UiRes.Brush("Semantic.DangerSoft"), UiRes.Brush("Semantic.Danger")),
                _ => (UiRes.Brush("Semantic.WarningSoft"), UiRes.Brush("Semantic.Warning"))
            };
        }
        else
        {
            int linkCnt = _repoSnapshot.HeuristicEdges.Count(e =>
                e.SourceId.Equals(node.Id, StringComparison.OrdinalIgnoreCase) ||
                e.TargetId.Equals(node.Id, StringComparison.OrdinalIgnoreCase));
            TxtProbeBlast.Text = linkCnt > 0 ? $"{linkCnt} LINK{(linkCnt == 1 ? "" : "S")}" : "CLEAN";
            ProbeBlastBadge.Background = UiRes.Brush("Surface.Raised");
            TxtProbeBlast.Foreground = UiRes.Brush("Text.Muted");
        }

        TxtProbeTitle.Text = node.Name;
        TxtProbeSummary.Text = string.IsNullOrWhiteSpace(node.RelativePath)
            ? _repoSnapshot.RepoRoot
            : node.RelativePath;
        TxtProbeMeta.Text = !string.IsNullOrWhiteSpace(node.ScopeTag)
            ? $"Scope / Namespace: {node.ScopeTag}"
            : node.Kind == RepoNodeKind.Folder
                ? $"{node.DirectChildCount} direct children · {node.TotalDescendantFiles} total files"
                : $"Extension: {(string.IsNullOrEmpty(node.Extension) ? "(none)" : node.Extension)}";
        TxtProbeMeta.Visibility = Visibility.Visible;

        // Inbound heuristic references (who imports or tests this file!)
        var inbound = _repoSnapshot.HeuristicEdges
            .Where(e => e.TargetId.Equals(node.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var outbound = _repoSnapshot.HeuristicEdges
            .Where(e => e.SourceId.Equals(node.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        PanelProbeImpactChips.Children.Clear();
        TxtProbeImpactHdr.Text = $"IMPORTED / TESTED BY ({inbound.Count})";
        TxtProbeNoImpact.Text = _repoHeuristicsEnabled
            ? "No inbound internal imports or test targets."
            : "Enable '✦ Deeper Heuristics' to visualize intra-repo links.";
        TxtProbeNoImpact.Visibility = inbound.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var e in inbound.Take(10))
        {
            if (byId.TryGetValue(e.SourceId, out var srcNode))
                PanelProbeImpactChips.Children.Add(CreateRepoNavChip(srcNode, e.Kind == RepoEdgeKind.TestTarget ? "TEST" : e.Label, isInbound: true));
        }

        PanelProbeDepChips.Children.Clear();
        TxtProbeDepsHdr.Text = $"IMPORTS / CONFIG REFERENCES ({outbound.Count})";
        TxtProbeNoDeps.Text = "No outbound internal imports or config references.";
        TxtProbeNoDeps.Visibility = outbound.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var e in outbound.Take(12))
        {
            if (byId.TryGetValue(e.TargetId, out var dstNode))
                PanelProbeDepChips.Children.Add(CreateRepoNavChip(dstNode, e.Label, isInbound: false));
        }

        // Contextual Quick Actions
        ProbeActionsPanel.Children.Clear();
        if (node.Kind == RepoNodeKind.File)
        {
            var codeBtn = MakeProbeBtn("Open in VS Code", "BtnPrimary");
            codeBtn.Click += (_, _) =>
            {
                var (ok, msg) = AppLauncher.OpenFile(node.FullPath, _repoSnapshot.RepoRoot);
                _state.NotifyToast(msg, ok ? ToastKind.Success : ToastKind.Warning, 2200);
            };
            ProbeActionsPanel.Children.Add(codeBtn);

            var revealBtn = MakeProbeBtn("Reveal in Folder", "BtnSecondary");
            revealBtn.Click += (_, _) =>
            {
                var (ok, msg) = AppLauncher.RevealInExplorer(node.FullPath, _repoSnapshot.RepoRoot);
                _state.NotifyToast(msg, ok ? ToastKind.Success : ToastKind.Warning, 2000);
            };
            ProbeActionsPanel.Children.Add(revealBtn);

            if (node.GitState != RepoFileGitState.Clean && _activeRepoProject is not null)
            {
                var diffBtn = MakeProbeBtn("View Git Diff →", "BtnMeridian");
                diffBtn.Click += (_, _) => _state.RequestOpenProject(_activeRepoProject, "Git");
                ProbeActionsPanel.Children.Add(diffBtn);
            }

            if (!_repoHeuristicsEnabled && (inbound.Count > 0 || outbound.Count > 0))
            {
                var heurBtn = MakeProbeBtn($"✦ Show {inbound.Count + outbound.Count} Links", "BtnGhost");
                heurBtn.Click += (_, _) =>
                {
                    _repoHeuristicsEnabled = true;
                    UpdateHeuristicsButtonVisual();
                    RenderRepoConstellation();
                    SelectRepoNode(node.Id, animateCamera: false, animateProbe: false);
                };
                ProbeActionsPanel.Children.Add(heurBtn);
            }
        }
        else if (node.Kind == RepoNodeKind.Folder)
        {
            bool isExp = _repoExpandedFolders.Contains(node.Id);
            var togBtn = MakeProbeBtn(isExp ? "Collapse Folder" : $"Expand (+{node.DirectChildCount})", "BtnPrimary");
            togBtn.Click += (_, _) => ToggleRepoFolder(node.Id);
            ProbeActionsPanel.Children.Add(togBtn);

            var revBtn = MakeProbeBtn("Reveal in Folder", "BtnSecondary");
            revBtn.Click += (_, _) => AppLauncher.RevealInExplorer(node.FullPath, _repoSnapshot.RepoRoot);
            ProbeActionsPanel.Children.Add(revBtn);
        }
        else if (node.Kind == RepoNodeKind.RepoRoot && _activeRepoProject is not null)
        {
            var proj = _activeRepoProject;
            var vecBtn = MakeProbeBtn("Open Vector →", "BtnPrimary");
            vecBtn.Click += (_, _) => _state.RequestOpenProject(proj);
            ProbeActionsPanel.Children.Add(vecBtn);

            var backBtn = MakeProbeBtn("← Ecosystem", "BtnSecondary");
            backBtn.Click += (_, _) => _ = ExitRepoVisualizerAsync();
            ProbeActionsPanel.Children.Add(backBtn);
        }
    }

    private Button CreateRepoNavChip(RepoTreeNode target, string tip, bool isInbound)
    {
        var btn = new Button
        {
            Content = target.Name,
            Style = Application.Current.Resources["BtnGhost"] as Style,
            Background = isInbound ? UiRes.Brush("Accent.ForgeSoft") : UiRes.Brush("Accent.MeridianSoft"),
            BorderBrush = isInbound ? UiRes.Brush("Accent.ForgeBorder") : UiRes.Brush("Accent.MeridianBorder"),
            Foreground = isInbound ? UiRes.Brush("Accent.Forge") : UiRes.Brush("Accent.Meridian"),
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 10,
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 5, 5),
            ToolTip = $"{tip} · {target.RelativePath}"
        };
        btn.Click += (_, _) => FocusOrRevealRepoNode(target.Id);
        return btn;
    }

    private void PositionRepoFloatingProbeWidget()
    {
        if (_repoSelectedNodeId is null || ProbeCard.Visibility != Visibility.Visible ||
            !_repoNodeVisuals.TryGetValue(_repoSelectedNodeId, out var nv))
            return;

        double vw = CanvasViewport.ActualWidth;
        double vh = CanvasViewport.ActualHeight;
        if (vw < 100 || vh < 100) return;

        double scale = WorldScale.ScaleX;
        double nodeLeft = nv.X * scale + WorldPan.X;
        double nodeRight = (nv.X + nv.Width) * scale + WorldPan.X;
        double nodeMidY = (nv.Y + nv.Height / 2.0) * scale + WorldPan.Y;

        double cardW = ProbeCard.Width;
        double cardH = ProbeCard.ActualHeight > 60 ? ProbeCard.ActualHeight : 340;
        const double gap = 26;
        const double topSafe = 66;
        const double bottomSafe = 54;

        bool placeRight = (nodeRight + gap + cardW + 14) <= vw || (nodeLeft - gap - cardW - 14) < 0;
        double cardX = placeRight
            ? Math.Clamp(nodeRight + gap, 14, Math.Max(14, vw - cardW - 14))
            : Math.Clamp(nodeLeft - gap - cardW, 14, Math.Max(14, vw - cardW - 14));
        double cardY = Math.Clamp(nodeMidY - cardH * 0.42, topSafe, Math.Max(topSafe, vh - cardH - bottomSafe));

        Canvas.SetLeft(ProbeCard, Math.Round(cardX));
        Canvas.SetTop(ProbeCard, Math.Round(cardY));

        double pinX = Math.Round(placeRight ? nodeRight : nodeLeft);
        double pinY = Math.Round(nodeMidY);
        double attachX = Math.Round(placeRight ? cardX : cardX + cardW);
        double attachY = Math.Round(Math.Clamp(pinY, cardY + 20, cardY + cardH - 20));
        double midX = Math.Round((pinX + attachX) / 2.0);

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

    private void FocusOrRevealRepoNode(string nodeId)
    {
        if (_repoSnapshot is null) return;
        var byId = _repoSnapshot.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        // Auto-expand ancestor folders if target sits inside a collapsed subtree
        if (!_repoNodeVisuals.ContainsKey(nodeId) && byId.TryGetValue(nodeId, out var target))
        {
            var cur = target.ParentId;
            int guard = 0;
            while (!string.IsNullOrEmpty(cur) && guard++ < 24)
            {
                _repoExpandedFolders.Add(cur);
                if (!byId.TryGetValue(cur, out var parent)) break;
                cur = parent.ParentId;
            }
            RenderRepoConstellation();
        }

        if (_repoNodeVisuals.ContainsKey(nodeId))
            SelectRepoNode(nodeId, animateCamera: true, animateProbe: true);
    }

    private void FitRepoViewport(bool animate)
    {
        if (_repoNodeVisuals.Count == 0 || CanvasViewport.ActualWidth < 120 || CanvasViewport.ActualHeight < 120) return;

        double minX = _repoNodeVisuals.Values.Min(n => n.X) - 24;
        double minY = _repoNodeVisuals.Values.Min(n => n.Y) - 28;
        double maxX = _repoNodeVisuals.Values.Max(n => n.X + n.Width) + 24;
        double maxY = _repoNodeVisuals.Values.Max(n => n.Y + n.Height) + 24;

        double contentW = Math.Max(220, maxX - minX);
        double contentH = Math.Max(220, maxY - minY);
        double availW = CanvasViewport.ActualWidth - 60;
        double availH = CanvasViewport.ActualHeight - 135;
        double targetScale = Math.Clamp(Math.Min(availW / contentW, availH / contentH), 0.35, 1.05);

        double targetPanX = 30 + (availW - contentW * targetScale) / 2.0 - minX * targetScale;
        double targetPanY = 74 + (availH - contentH * targetScale) / 2.0 - minY * targetScale;

        if (animate) AnimateCameraTo(targetScale, targetPanX, targetPanY, 300);
        else
        {
            WorldScale.ScaleX = WorldScale.ScaleY = targetScale;
            WorldPan.X = targetPanX;
            WorldPan.Y = targetPanY;
            UpdateZoomText();
            PositionRepoFloatingProbeWidget();
        }
    }

    // ==================== REPO HUD HANDLERS ====================

    private void BtnBackToEcosystem_Click(object sender, RoutedEventArgs e)
        => _ = ExitRepoVisualizerAsync();

    private void BtnToggleHeuristics_Click(object sender, RoutedEventArgs e)
    {
        _repoHeuristicsEnabled = !_repoHeuristicsEnabled;
        UpdateHeuristicsButtonVisual();
        RenderRepoConstellation();
        if (_repoSnapshot is not null)
        {
            _state.NotifyToast(
                _repoHeuristicsEnabled
                    ? $"Deeper Heuristics ON · {_repoSnapshot.HeuristicEdges.Count} intra-repo import/config/test links detected"
                    : "Deeper Heuristics OFF · showing clean radial file constellation",
                ToastKind.Info, 2200);
        }
    }

    private void UpdateHeuristicsButtonVisual()
    {
        int cnt = _repoSnapshot?.HeuristicEdges.Count ?? 0;
        BtnToggleHeuristics.Content = cnt > 0 ? $"✦ Heuristics ({cnt})" : "✦ Heuristics";
        BtnToggleHeuristics.Style = Application.Current.Resources[_repoHeuristicsEnabled ? "BtnMeridian" : "BtnGhost"] as Style;
    }

    private void BtnRepoExpandAll_Click(object sender, RoutedEventArgs e)
    {
        if (_repoSnapshot is null) return;
        // Expand up to 28 folders safely (keeps huge repos locked at 60 FPS)
        int added = 0;
        foreach (var f in _repoSnapshot.Nodes.Where(n => n.Kind == RepoNodeKind.Folder).OrderBy(n => n.Depth).ThenBy(n => n.TotalDescendantFiles))
        {
            if (_repoExpandedFolders.Count >= 28) break;
            if (_repoExpandedFolders.Add(f.Id)) added++;
        }
        RenderRepoConstellation();
        FitRepoViewport(animate: true);
        _state.NotifyToast(added > 0 ? $"Expanded +{added} folder(s)." : "All key folders already expanded.", ToastKind.Info, 1800);
    }

    private void BtnRepoCollapseAll_Click(object sender, RoutedEventArgs e)
    {
        _repoExpandedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "repo-root" };
        ClearRepoSelection();
        RenderRepoConstellation();
        FitRepoViewport(animate: true);
    }

    private void RepoFilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _repoCategoryFilter = tag;
        SyncRepoFilterChipsUi();
        if (tag != "ALL" && _repoSnapshot is not null)
        {
            // Expand folders containing matches so filtered items appear immediately!
            foreach (var f in _repoSnapshot.Nodes.Where(n => n.Kind == RepoNodeKind.Folder))
                _repoExpandedFolders.Add(f.Id);
        }
        else if (_repoSnapshot is not null)
        {
            _repoExpandedFolders = RepoVisualizerService.ComputeDefaultExpandedFolders(_repoSnapshot, maxInitialNodes: 36);
        }
        RenderRepoConstellation();
        FitRepoViewport(animate: true);
    }

    private void SyncRepoFilterChipsUi()
    {
        foreach (var b in PanelRepoFilterChips.Children.OfType<Button>())
            b.Style = Application.Current.Resources[string.Equals(b.Tag as string, _repoCategoryFilter, StringComparison.OrdinalIgnoreCase) ? "ChipButtonActive" : "ChipButton"] as Style;
    }

    private void HandleRepoSearchTextChanged()
    {
        if (_repoSnapshot is null) return;
        var q = (TxtGraphSearch.Text ?? "").Trim();
        if (q.Length < 2)
        {
            SearchResultsPopup.Visibility = Visibility.Collapsed;
            return;
        }

        var matches = _repoSnapshot.Nodes
            .Where(n => n.Kind != RepoNodeKind.RepoRoot &&
                        (n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         n.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         n.ScopeTag.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(n => n.Kind == RepoNodeKind.Folder ? 0 : 1)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .Take(14)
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

    private void ResetRepoLayout()
    {
        _repoManualPositions.Clear();
        if (_repoSnapshot is not null)
            _repoExpandedFolders = RepoVisualizerService.ComputeDefaultExpandedFolders(_repoSnapshot, maxInitialNodes: 36);
        RenderRepoConstellation();
        FitRepoViewport(animate: true);
        _state.NotifyToast("Restored crisp Radial Constellation layout.", ToastKind.Info, 1800);
    }

    private async Task RebuildRepoVisualizerAsync()
    {
        if (_activeRepoProject is null) return;
        var cluster = _state.ResolveCluster(_activeRepoProject.EffectivePrimaryClusterId);
        _repoSnapshot = await Task.Run(() =>
            _state.RepoVisualizer.BuildSnapshotAsync(_activeRepoProject, cluster.Name, cluster.ColorHex));
        UpdateHeuristicsButtonVisual();
        RenderRepoConstellation();
        _state.NotifyToast($"Rescanned {_activeRepoProject.Name} ({_repoSnapshot.TotalFiles} files · {_repoSnapshot.HeuristicEdges.Count} heuristics).", ToastKind.Success, 2200);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F1} MB",
        >= 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B"
    };
}
