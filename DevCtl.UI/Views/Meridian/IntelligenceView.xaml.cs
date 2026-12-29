using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Intelligence;
using DevCtl.UI.Controls;
using DevCtl.UI.Motion;
using DevCtl.UI.Services;
using DevCtl.UI.ViewModels;
using DevCtl.UI.Windows;
using WpfPath = System.Windows.Shapes.Path;

namespace DevCtl.UI.Views.Meridian;

public partial class IntelligenceView : UserControl
{
    private const string GraphCacheKey = "intelligence.graph.v2";

    // Static frozen brushes for zero per-frame allocations (locked 60 FPS pan/zoom/drag!)
    private static readonly SolidColorBrush BgRuntime = Freeze(Color.FromRgb(25, 24, 31));
    private static readonly SolidColorBrush BgRepo = Freeze(Color.FromRgb(22, 20, 26));
    private static readonly SolidColorBrush BgPkg = Freeze(Color.FromRgb(19, 18, 23));
    private static readonly SolidColorBrush DotStrokeDark = Freeze(Color.FromRgb(14, 13, 17));
    private static readonly SolidColorBrush DefaultEdgeStroke = Freeze(Color.FromArgb(85, 116, 161, 200));
    private static readonly SolidColorBrush DefaultArrowFill = Freeze(Color.FromArgb(120, 116, 161, 200));
    private static readonly SolidColorBrush DimEdgeStroke = Freeze(Color.FromArgb(38, 116, 161, 200));
    private static readonly SolidColorBrush ForgeEdgeStroke = Freeze(Color.FromRgb(210, 134, 92));
    private static readonly SolidColorBrush ForgePulseStroke = Freeze(Color.FromRgb(255, 198, 158));
    private static readonly SolidColorBrush MeridianEdgeStroke = Freeze(Color.FromRgb(89, 175, 167));
    private static readonly SolidColorBrush MeridianPulseStroke = Freeze(Color.FromRgb(166, 245, 236));
    private static readonly SolidColorBrush HoverEdgeStroke = Freeze(Color.FromArgb(190, 116, 195, 188));
    private static readonly Dictionary<(string Hex, byte Alpha), SolidColorBrush> HexBrushCache = new();

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static SolidColorBrush GetFrozenHexBrush(string? hex, byte alpha = 255, string fallbackHex = "#8E9BB8")
    {
        var keyHex = ClusterCatalog.IsValidHexColor(hex) ? hex!.Trim().ToUpperInvariant() : fallbackHex;
        var key = (keyHex, alpha);
        if (HexBrushCache.TryGetValue(key, out var cached)) return cached;
        try
        {
            var col = (Color)ColorConverter.ConvertFromString(keyHex);
            col.A = alpha;
            var b = Freeze(col);
            HexBrushCache[key] = b;
            return b;
        }
        catch
        {
            return Freeze(Color.FromArgb(alpha, 142, 155, 184));
        }
    }

    private sealed class NodeVisual
    {
        public required GraphNodeModel Model { get; init; }
        public required Border Root { get; init; }
        public required Border GlowRing { get; init; }
        public required Ellipse OsvDot { get; init; }
        public required Border OutdatedBadge { get; init; }
        public required Brush AccentBrush { get; init; }
        public required Brush RestBorderBrush { get; init; }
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
        public GraphNodeModel? Node { get; }
        public RepoTreeNode? RepoNode { get; }
        public string Label => RepoNode?.Name ?? Node?.Label ?? "";
        public string Subtitle => RepoNode is not null
            ? (string.IsNullOrWhiteSpace(RepoNode.RelativePath) ? "Repository Root" : RepoNode.RelativePath)
            : (Node?.Subtitle ?? "");
        public string TierTag => RepoNode is not null
            ? (RepoNode.Kind == RepoNodeKind.Folder ? "DIR" : RepoNode.BadgeText)
            : Node!.Kind == GraphNodeKind.Repository ? "REPO"
                : Node.Kind == GraphNodeKind.Runtime ? "HUB"
                : Node.Tier >= 3 ? "T3 · PKG" : "PKG";
        public SearchMatchVm(GraphNodeModel n) => Node = n;
        public SearchMatchVm(RepoTreeNode r) => RepoNode = r;
    }

    public sealed record ClusterOptionItem(string Id, string Name);

    private readonly WorkstationState _state;
    private DependencyGraphSnapshot? _snapshot;
    private Dictionary<string, (double X, double Y)> _savedPositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (double X, double Y)> _tempExpandedPositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _expandedChildrenByParent = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<OsvAdvisoryItem>> _advisories = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, NodeVisual> _nodeVisuals = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EdgeVisual> _edgeVisuals = new();
    private readonly HashSet<string> _forcedVisibleIds = new(StringComparer.OrdinalIgnoreCase);

    private string _scopeFilter = "ALL";
    private string? _selectedNodeId;
    private string? _hoveredNodeId;
    private bool _clustersExpanded;
    private bool _isMorphingClusters;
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
    private int _lastClusterCount = -1;
    private string? _pendingFocusQuery;
    private ProjectInfo? _probeRepoTarget;

    public IntelligenceView(WorkstationState state, string? focusQuery = null)
    {
        _state = state;
        _pendingFocusQuery = focusQuery;
        InitializeComponent();

        // Restore persisted ViewState (0ms tab-switch continuity!)
        var vs = _state.ViewState;
        _scopeFilter = vs.IntelligenceFilter;
        _selectedNodeId = vs.IntelligenceSelectedNodeId;
        _clustersExpanded = vs.IntelligenceClustersExpanded;
        foreach (var id in vs.IntelligenceExpandedNodeIds)
            _forcedVisibleIds.Add(id);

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
            UpdateOutdatedButtonLabel();
            await LoadGraphAsync(forceRebuild: false);
        };

        Unloaded += (_, _) =>
        {
            _state.StateChanged -= OnWorkstationStateChanged;
            _isCameraAnimating = false;
            SaveViewportToViewState();
            StopAllEdgeAnimations();
            StopAllRepoEdgeAnimations();
            CompositionTarget.Rendering -= OnCameraAnimationTick;
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                SearchResultsPopup.Visibility = Visibility.Collapsed;
                if (_isRepoMode)
                {
                    if (_repoSelectedNodeId is not null)
                    {
                        ClearRepoSelection();
                        return;
                    }
                    _ = ExitRepoVisualizerAsync();
                    return;
                }
                if (OsvWidgetCard.Visibility == Visibility.Visible)
                {
                    OsvWidgetCard.Visibility = Visibility.Collapsed;
                    return;
                }
                if (_selectedNodeId is not null)
                    ClearSelection();
            }
            else if (e.Key == Key.Back && _isRepoMode && !TxtGraphSearch.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                _ = ExitRepoVisualizerAsync();
            }
        };
    }

    public void FocusSearch() => TxtGraphSearch.Focus();

    private void OnWorkstationStateChanged()
    {
        Dispatcher.InvokeAsync(async () =>
        {
            if (_isRepoMode) return;
            UpdateOutdatedButtonLabel();
            RefreshOutdatedBadgesOnNodes();

            int curActive = _state.Projects.Count(p => !p.IsArchived);
            int curClusters = _state.Clusters.Count;
            if ((curActive > 0 && curActive != _lastBuiltProjectCount) ||
                (curClusters != _lastClusterCount && _lastClusterCount >= 0))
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
        UpdateOsvControls();
        UpdateOutdatedButtonLabel();

        _savedPositions = await Task.Run(() => _state.Db.LoadNodePositions("default"));

        int activeProjCount = _state.Projects.Count(p => !p.IsArchived);
        var clustersSnapshot = _state.Clusters.ToList();
        _lastClusterCount = clustersSnapshot.Count;

        if (!forceRebuild && activeProjCount > 0 &&
            _state.Cache.TryGet<DependencyGraphSnapshot>(GraphCacheKey, out var cached, out var stale) &&
            cached is not null && cached.RepoCount == activeProjCount)
        {
            _snapshot = cached;
            _lastBuiltProjectCount = cached.RepoCount;
            RebuildDynamicScopeChips();
            RenderClusterCountWidget();
            RenderOsvWidgetList();
            RenderGraph();
            TryApplyPendingFocus();
            if (!stale) return;
        }

        TxtGraphStats.Text = "Scanning local manifests & .dist-info/METADATA…";
        var built = await Task.Run(() =>
            _state.GraphBuilder.BuildGraph(_state.Config.DevRoot, _state.Projects, _state.PythonEnvs, clustersSnapshot));
        _snapshot = built;
        _lastBuiltProjectCount = built.RepoCount;
        if (built.RepoCount > 0)
            _state.Cache.Set(GraphCacheKey, built, TimeSpan.FromMinutes(10), persistToDisk: false);

        RebuildDynamicScopeChips();
        RenderClusterCountWidget();
        RenderOsvWidgetList();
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

    // ==================== DYNAMIC PRIMARY-CLUSTER FILTER CHIPS & WIDGETS ====================

    private void RebuildDynamicScopeChips()
    {
        PanelScopeChips.Children.Clear();
        if (_snapshot is null) return;

        void AddChip(string text, string tag, string? colorHex = null, string? tooltip = null)
        {
            var btn = new Button
            {
                Tag = tag,
                Style = Application.Current.Resources[string.Equals(tag, _scopeFilter, StringComparison.OrdinalIgnoreCase) ? "ChipButtonActive" : "ChipButton"] as Style,
                Padding = new Thickness(8, 2.5, 8, 2.5),
                FontSize = 10,
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = tooltip
            };

            if (!string.IsNullOrEmpty(colorHex))
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = GetFrozenHexBrush(colorHex),
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
                btn.Content = sp;
            }
            else
            {
                btn.Content = text;
            }

            btn.Click += ScopeChip_Click;
            PanelScopeChips.Children.Add(btn);
        }

        AddChip("Ecosystem", "ALL", tooltip: "All primary clusters & top shared dependencies");
        AddChip("Shared", "SHARED", tooltip: "Highlight packages depended on by 2+ repositories");

        var repoClusterIds = _snapshot.Nodes
            .Where(n => n.Kind == GraphNodeKind.Repository && !string.IsNullOrWhiteSpace(n.PrimaryClusterId))
            .Select(n => n.PrimaryClusterId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Migrate legacy saved filter tags cleanly
        if (_scopeFilter == "PYTHON") _scopeFilter = "CLUSTER:python-ml";
        else if (_scopeFilter == "DOTNET") _scopeFilter = "CLUSTER:dotnet";
        else if (_scopeFilter == "WEBNODE") _scopeFilter = "CLUSTER:web-node";

        foreach (var cluster in _state.Clusters)
        {
            if (!repoClusterIds.Contains(cluster.Id)) continue;
            AddChip(cluster.Name, $"CLUSTER:{cluster.Id}", cluster.ColorHex, $"Filter by Primary Cluster: {cluster.Name}");
        }

        SyncScopeChipsUi();
    }

    private void RenderClusterCountWidget()
    {
        PanelClusterCountRows.Children.Clear();
        if (_snapshot is null) return;

        var repoNodes = _snapshot.Nodes.Where(n => n.Kind == GraphNodeKind.Repository).ToList();
        TxtClusterWidgetHdr.Text = $"CLUSTERS · {repoNodes.Count} REPOS";
        TxtClusterPillLabel.Text = $"Clusters · {repoNodes.Count}";

        var counts = repoNodes
            .GroupBy(n => string.IsNullOrWhiteSpace(n.PrimaryClusterId) ? "systems" : n.PrimaryClusterId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var cluster in _state.Clusters)
        {
            counts.TryGetValue(cluster.Id, out int count);
            if (count == 0) continue;

            var tag = $"CLUSTER:{cluster.Id}";
            bool isSelected = string.Equals(_scopeFilter, tag, StringComparison.OrdinalIgnoreCase);
            var rowBtn = new Button
            {
                Style = Application.Current.Resources["BtnGhost"] as Style,
                Background = isSelected ? GetFrozenHexBrush(cluster.ColorHex, 42) : Brushes.Transparent,
                BorderBrush = isSelected ? GetFrozenHexBrush(cluster.ColorHex, 150) : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 0, 3),
                Cursor = Cursors.Hand,
                ToolTip = $"Click to filter canvas to {cluster.Name} (click again for All)"
            };

            var dock = new DockPanel();
            var cntTxt = new TextBlock
            {
                Text = count.ToString(),
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = GetFrozenHexBrush(cluster.ColorHex),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(cntTxt, Dock.Right);
            dock.Children.Add(cntTxt);

            var leftSp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            leftSp.Children.Add(new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = GetFrozenHexBrush(cluster.ColorHex),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            leftSp.Children.Add(new TextBlock
            {
                Text = cluster.Name,
                FontSize = 11,
                Foreground = UiRes.Brush("Text.Primary"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            dock.Children.Add(leftSp);
            rowBtn.Content = dock;

            rowBtn.Click += (_, _) =>
            {
                _scopeFilter = isSelected ? "ALL" : tag;
                _state.ViewState.IntelligenceFilter = _scopeFilter;
                SyncScopeChipsUi();
                RenderClusterCountWidget();
                RenderGraph();
                FitViewport(animate: true);
            };
            PanelClusterCountRows.Children.Add(rowBtn);
        }

        ApplyClustersMorphImmediate();
    }

    private double ComputeExpandedClusterHeight()
    {
        int rows = Math.Max(1, PanelClusterCountRows.Children.Count);
        return Math.Clamp(44 + rows * 29, 86, 250);
    }

    private void ApplyClustersMorphImmediate()
    {
        if (_isMorphingClusters) return;
        if (_clustersExpanded)
        {
            ClusterMorphCard.Width = 236;
            ClusterMorphCard.Height = ComputeExpandedClusterHeight();
            BtnClusterPill.Visibility = Visibility.Collapsed;
            ClusterExpandedPanel.Visibility = Visibility.Visible;
            ClusterExpandedPanel.Opacity = 1.0;
        }
        else
        {
            ClusterMorphCard.Width = 128;
            ClusterMorphCard.Height = 30;
            ClusterExpandedPanel.Visibility = Visibility.Collapsed;
            ClusterExpandedPanel.Opacity = 0.0;
            BtnClusterPill.Visibility = Visibility.Visible;
            BtnClusterPill.Opacity = 1.0;
        }
    }

    private async void BtnExpandClusters_Click(object sender, RoutedEventArgs e)
    {
        if (_clustersExpanded || _isMorphingClusters) return;
        _isMorphingClusters = true;
        _clustersExpanded = true;
        _state.ViewState.IntelligenceClustersExpanded = true;
        try
        {
            double targetH = ComputeExpandedClusterHeight();
            BtnClusterPill.Visibility = Visibility.Collapsed;
            ClusterExpandedPanel.Visibility = Visibility.Visible;
            ClusterExpandedPanel.Opacity = 0.0;

            await Task.WhenAll(
                MotionService.AnimateWidthAsync(ClusterMorphCard, ClusterMorphCard.ActualWidth > 40 ? ClusterMorphCard.ActualWidth : 128, 236, 240),
                MotionService.AnimateHeightAsync(ClusterMorphCard, ClusterMorphCard.ActualHeight > 20 ? ClusterMorphCard.ActualHeight : 30, targetH, 240));
            await MotionService.FadeAsync(ClusterExpandedPanel, 0.0, 1.0, 140);
        }
        finally
        {
            _isMorphingClusters = false;
        }
    }

    private async void BtnCollapseClusters_Click(object sender, RoutedEventArgs e)
    {
        if (!_clustersExpanded || _isMorphingClusters) return;
        _isMorphingClusters = true;
        _clustersExpanded = false;
        _state.ViewState.IntelligenceClustersExpanded = false;
        try
        {
            await MotionService.FadeAsync(ClusterExpandedPanel, ClusterExpandedPanel.Opacity, 0.0, 110);
            ClusterExpandedPanel.Visibility = Visibility.Collapsed;

            await Task.WhenAll(
                MotionService.AnimateWidthAsync(ClusterMorphCard, ClusterMorphCard.ActualWidth > 40 ? ClusterMorphCard.ActualWidth : 236, 128, 220),
                MotionService.AnimateHeightAsync(ClusterMorphCard, ClusterMorphCard.ActualHeight > 20 ? ClusterMorphCard.ActualHeight : 140, 30, 220));

            BtnClusterPill.Opacity = 0.0;
            BtnClusterPill.Visibility = Visibility.Visible;
            await MotionService.FadeAsync(BtnClusterPill, 0.0, 1.0, 120);
        }
        finally
        {
            _isMorphingClusters = false;
        }
    }

    private void RenderOsvWidgetList()
    {
        PanelOsvWidgetList.Children.Clear();
        if (_snapshot is null) return;

        var byId = _snapshot.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var entries = _advisories
            .Where(kv => kv.Value.Count > 0 && byId.ContainsKey(kv.Key))
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => byId[kv.Key].Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        TxtOsvWidgetTitle.Text = entries.Count > 0
            ? $"OSV ADVISORIES · {entries.Count} PKG(S)"
            : "OSV ADVISORIES · ALL CLEAR";

        if (entries.Count == 0)
        {
            PanelOsvWidgetList.Children.Add(new TextBlock
            {
                Text = "No known CVEs found in cached OSV scan. Click '↻ Scan' to query api.osv.dev for current installed versions.",
                Style = Application.Current.Resources["Text.Meta"] as Style,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 6, 2, 6)
            });
            return;
        }

        foreach (var (nodeId, vulns) in entries)
        {
            var node = byId[nodeId];
            var card = new Border
            {
                Background = UiRes.Brush("Surface.Sunken"),
                BorderBrush = UiRes.Brush("Semantic.Danger"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 7)
            };

            var stack = new StackPanel();
            var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var glideBtn = new Button
            {
                Content = "Glide →",
                Style = Application.Current.Resources["BtnMeridian"] as Style,
                Padding = new Thickness(7, 1.5, 7, 1.5),
                FontSize = 9.5
            };
            glideBtn.Click += (_, _) => FocusOrRevealNode(node.Id);
            DockPanel.SetDock(glideBtn, Dock.Right);
            hdr.Children.Add(glideBtn);

            hdr.Children.Add(new TextBlock
            {
                Text = $"{node.Label} v{node.Version} ({node.DependentRepoCount} repo{(node.DependentRepoCount == 1 ? "" : "s")})",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = UiRes.Brush("Text.Primary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(hdr);

            foreach (var v in vulns.Take(3))
            {
                var linkBtn = new Button
                {
                    Content = $"⚠ {v.Id} [{v.Severity}] — {(v.Summary.Length > 46 ? v.Summary[..46] + "…" : v.Summary)}",
                    Style = Application.Current.Resources["BtnGhost"] as Style,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(2, 1.5, 2, 1.5),
                    FontSize = 10,
                    Foreground = UiRes.Brush("Semantic.Danger"),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    ToolTip = $"{v.Summary}\nFixed: {(string.IsNullOrEmpty(v.FixedVersion) ? "see advisory" : v.FixedVersion)}\nClick to open {v.Url}"
                };
                linkBtn.Click += (_, _) => AppLauncher.OpenUrl(v.Url);
                stack.Children.Add(linkBtn);
            }

            card.Child = stack;
            PanelOsvWidgetList.Children.Add(card);
        }
    }

    // ==================== CANVAS RENDERING & TIER FILTERING ====================

    private void RenderGraph()
    {
        if (_snapshot is null) return;

        StopAllEdgeAnimations();
        BandBackdropLayer.Children.Clear();
        EdgeBaseLayer.Children.Clear();
        EdgePulseLayer.Children.Clear();
        NodeLayer.Children.Clear();
        _nodeVisuals.Clear();
        _edgeVisuals.Clear();
        _hoveredNodeId = null;

        var visibleNodes = ResolveVisibleNodes(_snapshot);
        var visibleIds = visibleNodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 0. Render machined cluster band backdrops when showing repo bands in default layout
        RenderClusterBandBackdrops(visibleIds);

        // 1. Spawn razor-sharp native vector node visuals (zero scaled DropShadowEffect!)
        foreach (var node in visibleNodes)
        {
            var (x, y) = _savedPositions.TryGetValue(node.Id, out var saved)
                ? saved
                : _tempExpandedPositions.TryGetValue(node.Id, out var tempPos)
                    ? tempPos
                    : (node.DefaultX, node.DefaultY);
            var nv = CreateNodeVisual(node, x, y);
            _nodeVisuals[node.Id] = nv;
            NodeLayer.Children.Add(nv.Root);
        }

        // 2. Spawn smooth Cubic Bezier edges + on-demand pulse overlays (collapsed at rest = 60 FPS!)
        foreach (var edge in _snapshot.Edges)
        {
            if (!visibleIds.Contains(edge.SourceId) || !visibleIds.Contains(edge.TargetId))
                continue;
            if (_scopeFilter == "SHARED" && edge.Kind == GraphEdgeKind.UsesRuntime)
                continue;

            var ev = CreateEdgeVisual(edge);
            _edgeVisuals.Add(ev);
            EdgeBaseLayer.Children.Add(ev.BasePath);
            EdgeBaseLayer.Children.Add(ev.ArrowPath);
            EdgePulseLayer.Children.Add(ev.PulsePath);
            UpdateEdgeGeometry(ev);
        }

        TxtGraphStats.Text = $"{_snapshot.RepoCount} Repos · {visibleNodes.Count} Nodes · {_snapshot.BuildMs:F0} ms";

        if (!_state.ViewState.IntelligenceHasViewport && visibleNodes.Count > 0)
            Dispatcher.InvokeAsync(() => FitViewport(animate: false), System.Windows.Threading.DispatcherPriority.Loaded);

        if (!string.IsNullOrEmpty(_selectedNodeId) && _nodeVisuals.ContainsKey(_selectedNodeId))
            SelectNode(_selectedNodeId, animateCamera: false, animateProbe: false);
        else
            ApplyHighlightState(null);
    }

    private void RenderClusterBandBackdrops(HashSet<string> visibleIds)
    {
        if (_snapshot?.ClusterBands is null || _snapshot.ClusterBands.Count == 0) return;
        if (_savedPositions.Count > 0) return; // Don't box manually rearranged layouts

        foreach (var band in _snapshot.ClusterBands)
        {
            if (_scopeFilter.StartsWith("CLUSTER:", StringComparison.OrdinalIgnoreCase))
            {
                var targetId = _scopeFilter["CLUSTER:".Length..];
                if (!band.ClusterId.Equals(targetId, StringComparison.OrdinalIgnoreCase)) continue;
            }
            bool anyRepoVisible = _snapshot.Nodes.Any(n =>
                n.Kind == GraphNodeKind.Repository &&
                n.PrimaryClusterId.Equals(band.ClusterId, StringComparison.OrdinalIgnoreCase) &&
                visibleIds.Contains(n.Id));
            if (!anyRepoVisible) continue;

            var frame = new Border
            {
                Width = 248,
                Height = Math.Max(84, band.MaxY - band.MinY + 8),
                CornerRadius = new CornerRadius(8),
                Background = GetFrozenHexBrush(band.ColorHex, 14),
                BorderBrush = GetFrozenHexBrush(band.ColorHex, 58),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false
            };

            var hdr = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(10, 5, 0, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            hdr.Children.Add(new Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Fill = GetFrozenHexBrush(band.ColorHex),
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            hdr.Children.Add(new TextBlock
            {
                Text = $"{band.ClusterName.ToUpperInvariant()}  ·  {band.RepoCount}",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 8.5,
                FontWeight = FontWeights.Bold,
                Foreground = GetFrozenHexBrush(band.ColorHex, 215)
            });
            frame.Child = hdr;

            Canvas.SetLeft(frame, 38);
            Canvas.SetTop(frame, band.MinY - 4);
            BandBackdropLayer.Children.Add(frame);
        }
    }

    private List<GraphNodeModel> ResolveVisibleNodes(DependencyGraphSnapshot snap)
    {
        var all = snap.Nodes;
        var byId = all.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, GraphNodeModel>(StringComparer.OrdinalIgnoreCase);

        if (_scopeFilter.StartsWith("CLUSTER:", StringComparison.OrdinalIgnoreCase))
        {
            // Filter strictly by PrimaryClusterId (Secondary is intentionally optional and not used for filtering!)
            var targetCluster = _scopeFilter["CLUSTER:".Length..];
            var clusterRepos = all.Where(n =>
                n.Kind == GraphNodeKind.Repository &&
                n.PrimaryClusterId.Equals(targetCluster, StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var r in clusterRepos)
            {
                result[r.Id] = r;
                foreach (var e in snap.Edges.Where(e => e.SourceId.Equals(r.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    if (byId.TryGetValue(e.TargetId, out var tgt) && tgt.Tier <= 2)
                        result[tgt.Id] = tgt;
                }
            }
        }
        else if (_scopeFilter == "SHARED")
        {
            foreach (var n in all.Where(n =>
                n.IsSharedImpact ||
                (n.Kind == GraphNodeKind.Repository &&
                 snap.Edges.Any(e => e.SourceId == n.Id && byId.TryGetValue(e.TargetId, out var t) && t.IsSharedImpact))))
            {
                result[n.Id] = n;
            }
        }
        else
        {
            foreach (var n in all.Where(n => n.Tier <= 2))
                result[n.Id] = n;
        }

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

    // ==================== RAZOR-SHARP VECTOR NODE & EDGE FACTORIES ====================

    private NodeVisual CreateNodeVisual(GraphNodeModel node, double x, double y)
    {
        double w = node.Kind switch
        {
            GraphNodeKind.Runtime => 210,
            GraphNodeKind.Repository => 214,
            _ => 204
        };
        double h = node.Kind switch
        {
            GraphNodeKind.Runtime => 64,
            GraphNodeKind.Repository => 58,
            _ => 48
        };

        var accentBrush = GetNodeAccentBrush(node);
        var softBrush = GetNodeSoftBrush(node);
        var borderBrush = GetNodeBorderBrush(node);
        var restBorder = node.Kind == GraphNodeKind.Runtime ? borderBrush : UiRes.Brush("Border.Subtle");

        var glowRing = new Border
        {
            CornerRadius = new CornerRadius(node.Kind == GraphNodeKind.Runtime ? 9 : 6),
            BorderBrush = accentBrush,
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
            Stroke = DotStrokeDark,
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -3, -3, 0),
            Visibility = hasCve ? Visibility.Visible : Visibility.Collapsed,
            ToolTip = hasCve ? $"{cves!.Count} OSV security advisory(ies)" : null
        };

        var outdatedInfo = ResolveOutdatedInfo(node);
        var outdatedBadge = new Border
        {
            Background = UiRes.Brush("Semantic.WarningSoft"),
            BorderBrush = UiRes.Brush("Semantic.Warning"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0.5, 4, 0.5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Visibility = outdatedInfo is not null ? Visibility.Visible : Visibility.Collapsed,
            ToolTip = outdatedInfo is not null ? $"Update available: {outdatedInfo.CurrentVersion} → {outdatedInfo.LatestVersion}" : null
        };
        outdatedBadge.Child = new TextBlock
        {
            Text = "↑",
            FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = UiRes.Brush("Semantic.Warning")
        };

        // Crisp vector border with ZERO DropShadowEffect inside ScaleTransform (prevents 720p blur + 10x faster!)
        var card = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(node.Kind == GraphNodeKind.Runtime ? 8 : 6),
            Background = node.Kind == GraphNodeKind.Runtime ? BgRuntime
                : node.Kind == GraphNodeKind.Repository ? BgRepo : BgPkg,
            BorderBrush = restBorder,
            BorderThickness = new Thickness(node.Kind == GraphNodeKind.Runtime ? 1.4 : 1.1),
            Cursor = Cursors.Hand
        };

        var rootGrid = new Grid();
        rootGrid.Children.Add(glowRing);

        var innerClip = new Border { CornerRadius = card.CornerRadius, ClipToBounds = true };
        var innerGrid = new Grid();

        if (node.Kind == GraphNodeKind.Runtime)
        {
            innerGrid.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Top,
                Height = 2.5,
                Background = accentBrush
            });
        }
        else if (node.Kind == GraphNodeKind.Repository)
        {
            innerGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 3.5,
                Background = accentBrush
            });
        }

        var contentDock = new DockPanel
        {
            Margin = node.Kind == GraphNodeKind.Repository
                ? new Thickness(11, 7, 9, 7)
                : new Thickness(10, 7, 9, 7)
        };

        var rightBadges = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (node.Kind == GraphNodeKind.Package && node.DependentRepoCount >= 2)
        {
            var badge = new Border
            {
                Background = UiRes.Brush("Accent.ForgeSoft"),
                BorderBrush = UiRes.Brush("Accent.ForgeBorder"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(4, 0, 0, 0),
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
            rightBadges.Children.Add(badge);
        }
        else if (node.Kind == GraphNodeKind.Repository && node.ChildDependencyCount > 0)
        {
            var badge = new Border
            {
                Background = softBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(4, 0, 0, 0)
            };
            badge.Child = new TextBlock
            {
                Text = $"{node.ChildDependencyCount}d",
                FontFamily = (FontFamily)Application.Current.Resources["Font.Mono"],
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = accentBrush
            };
            rightBadges.Children.Add(badge);
        }
        if (node.Kind == GraphNodeKind.Package && node.Ecosystem == GraphEcosystem.Python)
            rightBadges.Children.Add(outdatedBadge);

        if (rightBadges.Children.Count > 0)
        {
            DockPanel.SetDock(rightBadges, Dock.Right);
            contentDock.Children.Add(rightBadges);
        }

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new Ellipse
        {
            Width = node.Kind == GraphNodeKind.Runtime ? 8 : 6.5,
            Height = node.Kind == GraphNodeKind.Runtime ? 8 : 6.5,
            Fill = accentBrush,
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
            MaxWidth = w - 76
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
            MaxWidth = w - 46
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
            OutdatedBadge = outdatedBadge,
            AccentBrush = accentBrush,
            RestBorderBrush = restBorder,
            X = x,
            Y = y,
            Width = w,
            Height = h
        };

        card.MouseEnter += (_, _) =>
        {
            if (_selectedNodeId != node.Id)
                card.BorderBrush = accentBrush;
            if (_selectedNodeId is null && _draggingNode is null)
            {
                _hoveredNodeId = node.Id;
                ApplyHoverPulses(node.Id);
            }
        };
        card.MouseLeave += (_, _) =>
        {
            if (_selectedNodeId != node.Id)
                card.BorderBrush = restBorder;
            if (_selectedNodeId is null && _hoveredNodeId == node.Id)
            {
                _hoveredNodeId = null;
                ClearHoverPulses();
            }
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
            Stroke = DefaultEdgeStroke,
            StrokeThickness = 1.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        var arrowPath = new WpfPath
        {
            Fill = DefaultArrowFill,
            IsHitTestVisible = false
        };
        var pulsePath = new WpfPath
        {
            Stroke = MeridianPulseStroke,
            StrokeThickness = 2.0,
            StrokeDashArray = new DoubleCollection { 4.5, 24.0 },
            StrokeDashCap = PenLineCap.Round,
            Opacity = 0.0,
            Visibility = Visibility.Collapsed,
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

    // ==================== 60 FPS ON-DEMAND HOVER/FOCUS PULSES ====================

    private void ApplyHoverPulses(string hoveredNodeId)
    {
        foreach (var ev in _edgeVisuals)
        {
            bool isAdjacent = ev.Model.SourceId.Equals(hoveredNodeId, StringComparison.OrdinalIgnoreCase) ||
                              ev.Model.TargetId.Equals(hoveredNodeId, StringComparison.OrdinalIgnoreCase);
            if (isAdjacent)
            {
                bool isIncoming = ev.Model.TargetId.Equals(hoveredNodeId, StringComparison.OrdinalIgnoreCase);
                ev.BasePath.Stroke = isIncoming ? ForgeEdgeStroke : HoverEdgeStroke;
                ev.BasePath.StrokeThickness = 1.85;
                ev.ArrowPath.Fill = isIncoming ? ForgeEdgeStroke : HoverEdgeStroke;
                ev.PulsePath.Stroke = isIncoming ? ForgePulseStroke : MeridianPulseStroke;
                ev.PulsePath.StrokeThickness = 2.2;
                ev.PulsePath.Opacity = 0.85;
                ev.PulsePath.Visibility = Visibility.Visible;
                StartEdgePulse(ev.PulsePath, durationSec: 1.65);
            }
            else
            {
                ev.BasePath.Stroke = DefaultEdgeStroke;
                ev.BasePath.StrokeThickness = 1.15;
                ev.ArrowPath.Fill = DefaultArrowFill;
                ev.PulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
                ev.PulsePath.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ClearHoverPulses()
    {
        foreach (var ev in _edgeVisuals)
        {
            ev.BasePath.Stroke = DefaultEdgeStroke;
            ev.BasePath.StrokeThickness = 1.2;
            ev.ArrowPath.Fill = DefaultArrowFill;
            ev.PulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
            ev.PulsePath.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyHighlightState(string? focusNodeId)
    {
        StopAllEdgeAnimations();

        if (string.IsNullOrEmpty(focusNodeId) || _snapshot is null || !_nodeVisuals.ContainsKey(focusNodeId))
        {
            foreach (var nv in _nodeVisuals.Values)
            {
                nv.Root.Opacity = 1.0;
                nv.GlowRing.Opacity = 0.0;
                nv.Root.BorderBrush = nv.RestBorderBrush;
                Panel.SetZIndex(nv.Root, 1);
            }

            // ZERO animations at rest for buttery locked 60 FPS pan/zoom/drag!
            foreach (var ev in _edgeVisuals)
            {
                ev.BasePath.Stroke = DefaultEdgeStroke;
                ev.BasePath.StrokeThickness = 1.2;
                ev.BasePath.Opacity = 0.88;
                ev.ArrowPath.Fill = DefaultArrowFill;
                ev.ArrowPath.Opacity = 0.88;
                ev.PulsePath.Opacity = 0.0;
                ev.PulsePath.Visibility = Visibility.Collapsed;
            }
            return;
        }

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
                nv.GlowRing.BorderBrush = nv.AccentBrush;
                nv.Root.BorderBrush = nv.AccentBrush;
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

        foreach (var ev in _edgeVisuals)
        {
            bool isDirectDown = ev.Model.SourceId.Equals(focusNodeId, StringComparison.OrdinalIgnoreCase) ||
                                (downstreamIds.Contains(ev.Model.SourceId) && downstreamIds.Contains(ev.Model.TargetId));
            bool isDirectUp = ev.Model.TargetId.Equals(focusNodeId, StringComparison.OrdinalIgnoreCase) ||
                              (upstreamIds.Contains(ev.Model.SourceId) && (upstreamIds.Contains(ev.Model.TargetId) || ev.Model.TargetId.Equals(focusNodeId, StringComparison.OrdinalIgnoreCase)));

            if (isDirectUp)
            {
                ev.BasePath.Stroke = ForgeEdgeStroke;
                ev.BasePath.StrokeThickness = 2.2;
                ev.BasePath.Opacity = 0.92;
                ev.ArrowPath.Fill = ForgeEdgeStroke;
                ev.ArrowPath.Opacity = 1.0;
                ev.PulsePath.Stroke = ForgePulseStroke;
                ev.PulsePath.StrokeThickness = 2.5;
                ev.PulsePath.Opacity = 0.95;
                ev.PulsePath.Visibility = Visibility.Visible;
                StartEdgePulse(ev.PulsePath, durationSec: 1.35);
            }
            else if (isDirectDown)
            {
                ev.BasePath.Stroke = MeridianEdgeStroke;
                ev.BasePath.StrokeThickness = 2.1;
                ev.BasePath.Opacity = 0.92;
                ev.ArrowPath.Fill = MeridianEdgeStroke;
                ev.ArrowPath.Opacity = 1.0;
                ev.PulsePath.Stroke = MeridianPulseStroke;
                ev.PulsePath.StrokeThickness = 2.4;
                ev.PulsePath.Opacity = 0.95;
                ev.PulsePath.Visibility = Visibility.Visible;
                StartEdgePulse(ev.PulsePath, durationSec: 1.5);
            }
            else
            {
                ev.BasePath.Stroke = DimEdgeStroke;
                ev.BasePath.StrokeThickness = 1.0;
                ev.BasePath.Opacity = 0.18;
                ev.ArrowPath.Fill = DimEdgeStroke;
                ev.ArrowPath.Opacity = 0.16;
                ev.PulsePath.Opacity = 0.0;
                ev.PulsePath.Visibility = Visibility.Collapsed;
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
        {
            ev.PulsePath.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
            ev.PulsePath.Visibility = Visibility.Collapsed;
        }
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
            _savedPositions[nv.Model.Id] = (nv.X, nv.Y);
            BandBackdropLayer.Children.Clear();
            var idCopy = nv.Model.Id;
            var xCopy = nv.X;
            var yCopy = nv.Y;
            _ = Task.Run(() => _state.Db.SaveNodePosition(idCopy, xCopy, yCopy, "default"));
            TxtCanvasHint.Text = $"Saved manual position for '{nv.Model.Label}' · Reset Layout restores defaults";
            return;
        }

        var now = DateTime.UtcNow;
        if (_lastClickedNodeId == nv.Model.Id && (now - _lastClickUtc).TotalMilliseconds < 360)
        {
            _lastClickedNodeId = null;
            if (nv.Model.Kind == GraphNodeKind.Repository)
            {
                var proj = _state.FindProject(nv.Model.PathOrExe);
                if (proj is not null)
                {
                    _ = EnterRepoVisualizerAsync(proj, nv);
                    return;
                }
            }
            ToggleExpandNode(nv.Model.Id);
            return;
        }
        _lastClickedNodeId = nv.Model.Id;
        _lastClickUtc = now;

        SelectNode(nv.Model.Id, animateCamera: true, animateProbe: true);
    }

    private void ToggleExpandNode(string nodeId)
    {
        if (_snapshot is null) return;
        if (_state.ViewState.IntelligenceExpandedNodeIds.Contains(nodeId))
        {
            _state.ViewState.IntelligenceExpandedNodeIds.Remove(nodeId);
            if (_expandedChildrenByParent.TryGetValue(nodeId, out var prevChildren))
            {
                _expandedChildrenByParent.Remove(nodeId);
                // Only remove children not claimed by another expanded parent
                var stillClaimed = _expandedChildrenByParent.Values
                    .SelectMany(x => x)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var cid in prevChildren)
                {
                    if (!stillClaimed.Contains(cid))
                    {
                        _forcedVisibleIds.Remove(cid);
                        _tempExpandedPositions.Remove(cid);
                    }
                }
            }
            RenderGraph();
            if (_nodeVisuals.ContainsKey(nodeId))
                SelectNode(nodeId, animateCamera: true, animateProbe: false);
            _state.NotifyToast("Collapsed expanded dependencies.", ToastKind.Info, 1700);
            return;
        }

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

            // Force-reveal every expanded child so Tier-2 capping (.Skip(24)) NEVER hides them again!
            _expandedChildrenByParent[nodeId] = children;
            int cols = children.Count > 8 ? 2 : 1;
            int rowsPerCol = (int)Math.Ceiling(children.Count / (double)cols);
            double startY = parentNv.Y - (rowsPerCol - 1) * 30.0;
            for (int i = 0; i < children.Count; i++)
            {
                var cid = children[i];
                _forcedVisibleIds.Add(cid);
                if (!_savedPositions.ContainsKey(cid))
                {
                    int col = i / rowsPerCol;
                    int row = i % rowsPerCol;
                    _tempExpandedPositions[cid] = (parentNv.X + parentNv.Width + 95 + col * 230, startY + row * 60);
                }
            }
            _state.ViewState.IntelligenceExpandedNodeIds.Add(nodeId);
            RenderGraph();
            SelectNode(nodeId, animateCamera: true, animateProbe: false);
            _state.NotifyToast($"Expanded +{children.Count} dependency node(s) from {parentNv.Model.Label}", ToastKind.Success, 2200);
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
            double targetScale = Math.Clamp(WorldScale.ScaleX < 0.78 ? 0.92 : WorldScale.ScaleX, 0.72, 1.35);
            double desiredScreenX = Math.Max(220, CanvasViewport.ActualWidth * 0.36);
            double desiredScreenY = CanvasViewport.ActualHeight * 0.48;
            double targetPanX = desiredScreenX - (nv.X + nv.Width / 2.0) * targetScale;
            double targetPanY = desiredScreenY - (nv.Y + nv.Height / 2.0) * targetScale;
            AnimateCameraTo(targetScale, targetPanX, targetPanY, durationMs: 320);
        }

        ProbeCard.Visibility = Visibility.Visible;
        ProbeLeaderLine.Visibility = Visibility.Visible;
        ProbeAnchorDot.Visibility = Visibility.Visible;
        PositionFloatingProbeWidget();

        if (animateProbe)
            _ = MotionService.PopInAsync(ProbeCard, 220);
    }

    private void ClearSelection()
    {
        _selectedNodeId = null;
        _probeRepoTarget = null;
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

        var accentBrush = GetNodeAccentBrush(node);
        var softBrush = GetNodeSoftBrush(node);
        ProbeTopStripe.Background = accentBrush;
        ProbeCard.BorderBrush = GetNodeBorderBrush(node);
        ProbeLeaderLine.Stroke = accentBrush;
        ProbeAnchorDot.Fill = accentBrush;

        TxtProbeKind.Text = node.Kind switch
        {
            GraphNodeKind.Runtime => "RUNTIME HUB",
            GraphNodeKind.Repository => string.IsNullOrWhiteSpace(node.ClusterName) ? "REPOSITORY" : node.ClusterName.ToUpperInvariant(),
            _ => node.Ecosystem switch
            {
                GraphEcosystem.Python => "PYPI · DEV\\.VENV",
                GraphEcosystem.DotNet => "NUGET · .NET 8",
                GraphEcosystem.WebNode => "NPM · WEB",
                _ => "PACKAGE"
            }
        };
        ProbeKindBadge.Background = softBrush;
        TxtProbeKind.Foreground = accentBrush;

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

        // Outdated Package section
        var outdated = ResolveOutdatedInfo(node);
        if (outdated is not null)
        {
            BoxProbeOutdated.Visibility = Visibility.Visible;
            TxtProbeOutdatedDetail.Text = $"v{outdated.CurrentVersion}  →  v{outdated.LatestVersion} available on PyPI";
        }
        else
            BoxProbeOutdated.Visibility = Visibility.Collapsed;

        // Inline Primary / Secondary Cluster editor for Repository nodes
        _probeRepoTarget = node.Kind == GraphNodeKind.Repository ? _state.FindProject(node.PathOrExe) : null;
        if (_probeRepoTarget is not null)
        {
            BoxProbeClusters.Visibility = Visibility.Visible;
            var primaryOpts = _state.Clusters.Select(c => new ClusterOptionItem(c.Id, c.Name)).ToList();
            var secOpts = new List<ClusterOptionItem> { new("", "(None)") };
            secOpts.AddRange(primaryOpts);
            CmbProbePrimaryCluster.ItemsSource = primaryOpts;
            CmbProbeSecondaryCluster.ItemsSource = secOpts;
            CmbProbePrimaryCluster.SelectedValue = _probeRepoTarget.EffectivePrimaryClusterId;
            CmbProbeSecondaryCluster.SelectedValue = _probeRepoTarget.SecondaryClusterId ?? "";
        }
        else
        {
            BoxProbeClusters.Visibility = Visibility.Collapsed;
        }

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

        // Reverse Impact Chips
        PanelProbeImpactChips.Children.Clear();
        TxtProbeImpactHdr.Text = node.Kind == GraphNodeKind.Repository
            ? "DIRECT DEPENDENTS"
            : $"REVERSE IMPACT · {impact.ImpactedRepos.Count} AFFECTED REPOSITORY(IES)";
        var impactTargets = node.Kind == GraphNodeKind.Repository ? impact.DirectDependents : impact.ImpactedRepos;
        TxtProbeNoImpact.Visibility = impactTargets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var target in impactTargets.Take(10))
            PanelProbeImpactChips.Children.Add(CreateNavChip(target, isImpact: true));

        // Downstream Dependencies Chips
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
        int expandedCount = _expandedChildrenByParent.TryGetValue(node.Id, out var expList) ? expList.Count : 0;

        if (hiddenChildCount > 0 || isExpanded)
        {
            var expText = isExpanded
                ? (expandedCount > 0 ? $"Collapse Deps (−{expandedCount})" : "Collapse Deps")
                : $"Expand (+{hiddenChildCount})";
            var expBtn = MakeProbeBtn(expText, "BtnSecondary");
            expBtn.Click += (_, _) => ToggleExpandNode(node.Id);
            ProbeActionsPanel.Children.Add(expBtn);
        }

        if (node.Kind == GraphNodeKind.Package && node.Ecosystem == GraphEcosystem.Python)
        {
            var pyExe = string.IsNullOrWhiteSpace(node.PathOrExe)
                ? System.IO.Path.Combine(_state.Config.DevRoot, ".venv", "Scripts", "python.exe")
                : node.PathOrExe;

            var upgLabel = outdated is not null ? $"↑ Update to {outdated.LatestVersion} (uv)" : "Upgrade (uv)";
            var upgStyle = outdated is not null ? "BtnPrimary" : "BtnMeridian";
            var upgBtn = MakeProbeBtn(upgLabel, upgStyle);
            upgBtn.ToolTip = impact.ImpactedRepos.Count >= 2
                ? $"⚠ Shared by {impact.ImpactedRepos.Count} repos: {string.Join(", ", impact.ImpactedRepos.Select(r => r.Label))}"
                : $"Selectively upgrade ONLY {node.Label} inside dev\\.venv";
            upgBtn.Click += async (_, _) =>
            {
                var (_, res) = await _state.ExecuteCommandAsync("uv.upgrade", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["package"] = node.Label,
                    ["python"] = pyExe
                });
                if (res.Ok)
                {
                    _state.OutdatedPythonPackages.Remove(DependencyGraphService.NormalizePkgName(node.Label));
                    await LoadGraphAsync(forceRebuild: true);
                }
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
        else if (node.Kind == GraphNodeKind.Repository && _probeRepoTarget is not null)
        {
            var proj = _probeRepoTarget;
            var exploreBtn = MakeProbeBtn("✦ Explore Files", "BtnPrimary");
            exploreBtn.ToolTip = $"Zoom into Radial Constellation file tree & intra-repo heuristics for {proj.Name} (or double-click node)";
            exploreBtn.Click += (_, _) =>
            {
                _nodeVisuals.TryGetValue(node.Id, out var repoNv);
                _ = EnterRepoVisualizerAsync(proj, repoNv);
            };
            ProbeActionsPanel.Children.Add(exploreBtn);

            var openBtn = MakeProbeBtn("Open Vector →", "BtnSecondary");
            openBtn.Click += (_, _) => _state.RequestOpenProject(proj);
            ProbeActionsPanel.Children.Add(openBtn);

            var venvBtn = MakeProbeBtn("+ Scoped .venv", "BtnMeridian");
            venvBtn.ToolTip = $"Create an isolated or global-inheriting scoped .venv inside {proj.Name}";
            venvBtn.Click += async (_, _) =>
            {
                var dlg = new CreateScopedVenvWindow(_state, proj) { Owner = Window.GetWindow(this) };
                if (dlg.ShowDialog() == true)
                    await LoadGraphAsync(forceRebuild: true);
            };
            ProbeActionsPanel.Children.Add(venvBtn);

            var testBtn = MakeProbeBtn("Run Tests", "BtnSecondary");
            testBtn.Click += async (_, _) => await _state.ExecuteCommandAsync("project.test", targetProject: proj);
            ProbeActionsPanel.Children.Add(testBtn);

            var sweepBtn = MakeProbeBtn("Sweep Cache", "BtnGhost");
            sweepBtn.Click += async (_, _) => await _state.ExecuteCommandAsync("cache.clean-repo", targetProject: proj);
            ProbeActionsPanel.Children.Add(sweepBtn);
        }
        else if (node.Kind == GraphNodeKind.Runtime)
        {
            if (node.Ecosystem == GraphEcosystem.Python)
            {
                var envBtn = MakeProbeBtn("Python Envs →", "BtnMeridian");
                envBtn.Click += (_, _) => _state.RequestNavigate("Doctor", "Envs");
                ProbeActionsPanel.Children.Add(envBtn);

                var venvBtn = MakeProbeBtn("+ Scoped .venv", "BtnSecondary");
                venvBtn.Click += async (_, _) =>
                {
                    var dlg = new CreateScopedVenvWindow(_state, null) { Owner = Window.GetWindow(this) };
                    if (dlg.ShowDialog() == true)
                        await LoadGraphAsync(forceRebuild: true);
                };
                ProbeActionsPanel.Children.Add(venvBtn);

                var chkBtn = MakeProbeBtn("uv pip check", "BtnGhost");
                chkBtn.Click += async (_, _) => await _state.ExecuteCommandAsync("uv.check");
                ProbeActionsPanel.Children.Add(chkBtn);
            }
            var osvBtn = MakeProbeBtn("Scan OSV", "BtnGhost");
            osvBtn.Click += BtnScanOsv_Click;
            ProbeActionsPanel.Children.Add(osvBtn);
        }
    }

    private async void BtnProbeSaveClusters_Click(object sender, RoutedEventArgs e)
    {
        if (_probeRepoTarget is null) return;
        var primary = CmbProbePrimaryCluster.SelectedValue as string;
        var secondary = CmbProbeSecondaryCluster.SelectedValue as string;
        if (string.IsNullOrWhiteSpace(primary)) return;

        var repoNodeId = $"repo:{_probeRepoTarget.Name.ToLowerInvariant()}";
        bool primaryChanged = !string.Equals(_probeRepoTarget.EffectivePrimaryClusterId, primary, StringComparison.OrdinalIgnoreCase);

        _state.SetProjectClusters(_probeRepoTarget, primary, string.IsNullOrWhiteSpace(secondary) ? null : secondary);

        // If Primary Cluster changed, clear saved layout coordinates so the repo glides cleanly into its new cluster band!
        if (primaryChanged)
        {
            await MotionService.FadeAsync(GraphWorld, 1.0, 0.25, 130);
            _savedPositions.Clear();
            await Task.Run(() => _state.Db.ClearNodePositions("default"));
            _state.ViewState.IntelligenceHasViewport = false;
        }

        await LoadGraphAsync(forceRebuild: true);

        if (primaryChanged)
        {
            await MotionService.FadeAsync(GraphWorld, 0.25, 1.0, 220);
            if (_nodeVisuals.ContainsKey(repoNodeId))
                SelectNode(repoNodeId, animateCamera: true, animateProbe: false);
            else
                FitViewport(animate: true);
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

    private void PositionFloatingProbeWidget()
    {
        if (_isRepoMode)
        {
            PositionRepoFloatingProbeWidget();
            return;
        }
        if (_selectedNodeId is null || ProbeCard.Visibility != Visibility.Visible ||
            !_nodeVisuals.TryGetValue(_selectedNodeId, out var nv))
            return;

        double vw = CanvasViewport.ActualWidth;
        double vh = CanvasViewport.ActualHeight;
        if (vw < 100 || vh < 100) return;

        double scale = WorldScale.ScaleX;
        double nodeScreenLeft = nv.X * scale + WorldPan.X;
        double nodeScreenRight = (nv.X + nv.Width) * scale + WorldPan.X;
        double nodeScreenMidY = (nv.Y + nv.Height / 2.0) * scale + WorldPan.Y;

        double cardW = ProbeCard.Width;
        double cardH = ProbeCard.ActualHeight > 60 ? ProbeCard.ActualHeight : 380;
        const double gap = 28;
        const double topSafe = 66;
        const double bottomSafe = 54;

        bool placeRight = (nodeScreenRight + gap + cardW + 14) <= vw || (nodeScreenLeft - gap - cardW - 14) < 0;
        double cardX = placeRight
            ? Math.Clamp(nodeScreenRight + gap, 14, Math.Max(14, vw - cardW - 14))
            : Math.Clamp(nodeScreenLeft - gap - cardW, 14, Math.Max(14, vw - cardW - 14));
        double cardY = Math.Clamp(nodeScreenMidY - cardH * 0.42, topSafe, Math.Max(topSafe, vh - cardH - bottomSafe));

        Canvas.SetLeft(ProbeCard, Math.Round(cardX));
        Canvas.SetTop(ProbeCard, Math.Round(cardY));

        double pinX = Math.Round(placeRight ? nodeScreenRight : nodeScreenLeft);
        double pinY = Math.Round(nodeScreenMidY);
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

    // ==================== CAMERA PAN, ZOOM & SMOOTH GLIDE ====================

    private void AnimateCameraTo(double targetScale, double targetPanX, double targetPanY, int durationMs = 320)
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
            if (!IsLoaded) return;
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
        if (Math.Abs(cur.X - _panStartScreen.X) < 4 && Math.Abs(cur.Y - _panStartScreen.Y) < 4)
        {
            if (_isRepoMode && _repoSelectedNodeId is not null) ClearRepoSelection();
            else if (!_isRepoMode && _selectedNodeId is not null) ClearSelection();
        }
    }

    private void CanvasViewport_SizeChanged(object sender, SizeChangedEventArgs e)
        => PositionFloatingProbeWidget();

    private void FitViewport(bool animate)
    {
        if (_nodeVisuals.Count == 0 || CanvasViewport.ActualWidth < 120 || CanvasViewport.ActualHeight < 120) return;

        double minX = _nodeVisuals.Values.Min(n => n.X) - 20;
        double minY = _nodeVisuals.Values.Min(n => n.Y) - 24;
        double maxX = _nodeVisuals.Values.Max(n => n.X + n.Width);
        double maxY = _nodeVisuals.Values.Max(n => n.Y + n.Height);

        double contentW = Math.Max(200, maxX - minX);
        double contentH = Math.Max(200, maxY - minY);

        double availW = CanvasViewport.ActualWidth - (_clustersExpanded ? 160 : 80);
        double availH = CanvasViewport.ActualHeight - 135;
        double targetScale = Math.Clamp(Math.Min(availW / contentW, availH / contentH), 0.42, 1.05);

        double targetPanX = 28 + (availW - contentW * targetScale) / 2.0 - minX * targetScale;
        double targetPanY = 74 + (availH - contentH * targetScale) / 2.0 - minY * targetScale;

        if (animate)
            AnimateCameraTo(targetScale, targetPanX, targetPanY, 320);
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
        if (_isRepoMode) return;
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
            if (d is Border b && b.Name is "ProbeCard" or "SearchResultsPopup" or "OsvWidgetCard" or "ClusterMorphCard") return true;
            if (d is Button or TextBox or ComboBox) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    // ==================== TOOLBAR, SEARCH, OUTDATED & OSV HANDLERS ====================

    private void ScopeChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _scopeFilter = tag;
        _state.ViewState.IntelligenceFilter = tag;
        SyncScopeChipsUi();
        RenderClusterCountWidget();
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
        if (_suppressSearchEvents) return;
        if (_isRepoMode)
        {
            HandleRepoSearchTextChanged();
            return;
        }
        if (_snapshot is null) return;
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
            if (first.RepoNode is not null) FocusOrRevealRepoNode(first.RepoNode.Id);
            else if (first.Node is not null) FocusOrRevealNode(first.Node.Id);
        }
    }

    private void LstSearchMatches_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstSearchMatches.SelectedItem is not SearchMatchVm vm) return;
        SearchResultsPopup.Visibility = Visibility.Collapsed;
        LstSearchMatches.SelectedItem = null;
        if (vm.RepoNode is not null) FocusOrRevealRepoNode(vm.RepoNode.Id);
        else if (vm.Node is not null) FocusOrRevealNode(vm.Node.Id);
    }

    private async void BtnCheckOutdated_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckOutdated.IsEnabled = false;
        BtnCheckOutdated.Content = "Checking…";
        try
        {
            var (ok, summary) = await _state.CheckOutdatedPythonPackagesAsync(force: true);
            UpdateOutdatedButtonLabel();
            RefreshOutdatedBadgesOnNodes();
            if (_selectedNodeId is not null && _nodeVisuals.TryGetValue(_selectedNodeId, out var nv))
                PopulateFloatingProbeWidget(nv.Model);
            _state.NotifyToast(summary, ok ? ToastKind.Success : ToastKind.Warning, 3000);
        }
        finally
        {
            BtnCheckOutdated.IsEnabled = true;
            UpdateOutdatedButtonLabel();
        }
    }

    private void UpdateOutdatedButtonLabel()
    {
        int n = _state.OutdatedPythonPackages.Count;
        BtnCheckOutdated.Content = n > 0 ? $"↑ {n} Outdated" : "↑ Outdated";
        BtnCheckOutdated.Foreground = n > 0 ? UiRes.Brush("Semantic.Warning") : UiRes.Brush("Text.Secondary");
    }

    private OutdatedPackageInfo? ResolveOutdatedInfo(GraphNodeModel node)
    {
        if (node.Kind != GraphNodeKind.Package || node.Ecosystem != GraphEcosystem.Python) return null;
        var norm = DependencyGraphService.NormalizePkgName(node.Label);
        return _state.OutdatedPythonPackages.TryGetValue(norm, out var info) ? info : null;
    }

    private void RefreshOutdatedBadgesOnNodes()
    {
        foreach (var nv in _nodeVisuals.Values)
        {
            var info = ResolveOutdatedInfo(nv.Model);
            nv.OutdatedBadge.Visibility = info is not null ? Visibility.Visible : Visibility.Collapsed;
            nv.OutdatedBadge.ToolTip = info is not null ? $"Update available: {info.CurrentVersion} → {info.LatestVersion}" : null;
        }
    }

    private void BtnToggleOsvWidget_Click(object sender, RoutedEventArgs e)
    {
        bool show = OsvWidgetCard.Visibility != Visibility.Visible;
        if (show) RenderOsvWidgetList();
        OsvWidgetCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnScanOsv_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        BtnScanOsv.IsEnabled = false;
        BtnScanOsv.Content = "Scanning…";
        try
        {
            var pkgNodes = _snapshot.Nodes.Where(n => n.Kind == GraphNodeKind.Package).ToList();
            var (ok, advisories, summary) = await _state.Osv.ScanPackagesAsync(pkgNodes, _state.Cache);
            _advisories = advisories;
            UpdateOsvControls();
            RefreshOsvIndicatorsOnNodes();
            RenderOsvWidgetList();
            if (advisories.Any(kv => kv.Value.Count > 0))
                OsvWidgetCard.Visibility = Visibility.Visible;
            if (_selectedNodeId is not null && _nodeVisuals.TryGetValue(_selectedNodeId, out var nv))
                PopulateFloatingProbeWidget(nv.Model);
            _state.NotifyToast(summary, ok ? (advisories.Count > 0 ? ToastKind.Warning : ToastKind.Success) : ToastKind.Danger, 3600);
        }
        finally
        {
            BtnScanOsv.IsEnabled = true;
            UpdateOsvControls();
        }
    }

    private void UpdateOsvControls()
    {
        int cvePkgs = _advisories.Count(kv => kv.Value.Count > 0);
        BtnScanOsv.Content = "Scan OSV";
        BtnToggleOsvWidget.Content = cvePkgs > 0 ? $"OSV · {cvePkgs} Alert(s)" : "OSV · 0 Alerts";
        BtnToggleOsvWidget.Foreground = cvePkgs > 0 ? UiRes.Brush("Semantic.Danger") : UiRes.Brush("Text.Secondary");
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

    private void BtnCloseProbe_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepoMode) ClearRepoSelection();
        else ClearSelection();
    }
    private void BtnZoomIn_Click(object sender, RoutedEventArgs e)
        => ZoomAroundPoint(WorldScale.ScaleX * 1.18, new Point(CanvasViewport.ActualWidth / 2, CanvasViewport.ActualHeight / 2));
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e)
        => ZoomAroundPoint(WorldScale.ScaleX / 1.18, new Point(CanvasViewport.ActualWidth / 2, CanvasViewport.ActualHeight / 2));
    private void BtnFitView_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepoMode) FitRepoViewport(animate: true);
        else FitViewport(animate: true);
    }

    private async void BtnResetLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepoMode)
        {
            ResetRepoLayout();
            return;
        }
        await Task.Run(() => _state.Db.ClearNodePositions("default"));
        _savedPositions.Clear();
        _tempExpandedPositions.Clear();
        _expandedChildrenByParent.Clear();
        _state.ViewState.IntelligenceExpandedNodeIds.Clear();
        _forcedVisibleIds.Clear();
        RenderGraph();
        FitViewport(animate: true);
        _state.NotifyToast("Cleared saved node positions and restored clean layered auto-layout.", ToastKind.Info, 2200);
    }

    private async void BtnRebuildGraph_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepoMode)
        {
            await RebuildRepoVisualizerAsync();
            return;
        }
        await LoadGraphAsync(forceRebuild: true);
        _state.NotifyToast("Dependency graph rebuilt from local manifests & .dist-info/METADATA.", ToastKind.Success, 2200);
    }

    // ==================== FROZEN CLUSTER & ECOSYSTEM PALETTE HELPERS ====================

    private static Brush GetNodeAccentBrush(GraphNodeModel node)
    {
        if (node.Kind == GraphNodeKind.Repository && ClusterCatalog.IsValidHexColor(node.ClusterColorHex))
            return GetFrozenHexBrush(node.ClusterColorHex);
        return GetEcosystemBrush(node.Ecosystem);
    }

    private static Brush GetNodeSoftBrush(GraphNodeModel node)
    {
        if (node.Kind == GraphNodeKind.Repository && ClusterCatalog.IsValidHexColor(node.ClusterColorHex))
            return GetFrozenHexBrush(node.ClusterColorHex, 38);
        return GetEcosystemSoftBrush(node.Ecosystem);
    }

    private static Brush GetNodeBorderBrush(GraphNodeModel node)
    {
        if (node.Kind == GraphNodeKind.Repository && ClusterCatalog.IsValidHexColor(node.ClusterColorHex))
            return GetFrozenHexBrush(node.ClusterColorHex, 145);
        return GetEcosystemBorderBrush(node.Ecosystem);
    }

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
