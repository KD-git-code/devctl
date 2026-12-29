using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.Infrastructure.Intelligence;

namespace DevCtl.UI.Avalonia;

/// <summary>
/// Full-parity Intelligence Canvas partial:
/// - Ecosystem Impact Graph with persisted draggable node coordinates, OSV vulnerability scan + red warning dots,
///   outdated package indicators, selective uv upgrades, scoped .venv creation, and toggleable Cluster Counts card.
/// - Repo File Constellation with distinct vector silhouettes (Aperture RepoRoot, protruding Folder tabs,
///   5 file archetypes), toggleable folders, and Deeper Heuristics curved Bezier dependency arcs.
/// </summary>
public partial class MainWindow
{
    private const string EcosystemGraphScope = "ecosystem";

    private DependencyGraphSnapshot? _ecosystemSnapshot;
    private RepoVisualizerSnapshot? _repoVizSnapshot;
    private ProjectInfo? _repoVizProject;
    private HashSet<string> _expandedFolders = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<OsvAdvisoryItem>> _osvAdvisories = new(StringComparer.OrdinalIgnoreCase);

    private bool _isRepoVizMode;
    private bool _showHeuristics;

    // Viewport pan/zoom state
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panOffsetX;
    private double _panOffsetY;
    private double _zoomScale = 1.0;
    private readonly MatrixTransform _intelTransform = new();
    private Rect _lastGraphBounds = new(-320, -220, 640, 440);

    // Node dragging state (ecosystem mode)
    private string? _draggingNodeId;
    private Control? _draggingNodeVisual;
    private double _draggingNodeW;
    private double _draggingNodeH;
    private Point _dragStartViewportPt;
    private Point _dragStartNodeCenter;
    private bool _dragMoved;
    private readonly Dictionary<string, Point> _ecosystemNodePositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string SourceId, string TargetId, Line Visual)> _ecosystemEdges = new();

    // ==================== TOOLBAR HANDLERS ====================

    private void OnRebuildIntelClick(object? sender, RoutedEventArgs e)
    {
        if (_isRepoVizMode && _repoVizProject is not null)
            _ = OpenRepoVisualizerAsync(_repoVizProject);
        else
            RebuildEcosystemGraph();
    }

    private void OnBackToEcosystemClick(object? sender, RoutedEventArgs e)
    {
        _isRepoVizMode = false;
        BtnBackToEcosystem.IsVisible = false;
        BtnToggleHeuristics.IsVisible = false;
        BtnScanOsv.IsVisible = true;
        BtnToggleOsvDrawer.IsVisible = true;
        BtnResetLayout.IsVisible = true;
        TxtIntelBreadcrumb.Text = "Ecosystem Graph";
        ClearProbe("Drag canvas to pan · Drag nodes to reposition · Double-click any repo node for file constellation.");
        if (_ecosystemSnapshot is null)
            RebuildEcosystemGraph();
        else
            RenderEcosystemGraph();
    }

    private void OnToggleHeuristicsChanged(object? sender, RoutedEventArgs e)
    {
        _showHeuristics = BtnToggleHeuristics.IsChecked == true;
        if (_isRepoVizMode && _repoVizSnapshot is not null)
            RenderRepoVisualizer();
    }

    private void OnFitCanvasClick(object? sender, RoutedEventArgs e)
    {
        FitCanvasToBounds(_lastGraphBounds);
    }

    private void OnResetGraphLayoutClick(object? sender, RoutedEventArgs e)
    {
        int cleared = _host.Db.ClearNodePositions(EcosystemGraphScope);
        ShowToast(cleared > 0 ? $"Reset {cleared} custom node position(s)" : "Layout already at defaults");
        RebuildEcosystemGraph();
    }

    private async void OnScanOsvClick(object? sender, RoutedEventArgs e)
    {
        if (_ecosystemSnapshot is null)
            RebuildEcosystemGraph();
        if (_ecosystemSnapshot is null) return;

        BtnScanOsv.IsEnabled = false;
        ShowToast("Scanning dependencies against OSV.dev…");
        try
        {
            var pkgNodes = _ecosystemSnapshot.Nodes.Where(n => n.Kind == GraphNodeKind.Package).ToList();
            var (ok, advisories, summary) = await _host.Osv.ScanPackagesAsync(pkgNodes, _host.Cache);
            _osvAdvisories = advisories;
            UpdateOsvBadgeCount();
            RenderOsvDrawer();
            if (!_isRepoVizMode)
                RenderEcosystemGraph();
            ShowToast(summary, ok ? (advisories.Count > 0 ? "warning" : "success") : "danger");
            if (advisories.Count > 0)
            {
                OsvFindingsCard.IsVisible = true;
                BtnToggleOsvDrawer.IsChecked = true;
            }
        }
        finally
        {
            BtnScanOsv.IsEnabled = true;
        }
    }

    private void OnToggleOsvDrawerChanged(object? sender, RoutedEventArgs e)
    {
        OsvFindingsCard.IsVisible = BtnToggleOsvDrawer.IsChecked == true;
        if (OsvFindingsCard.IsVisible)
            RenderOsvDrawer();
    }

    private void OnCloseOsvDrawerClick(object? sender, RoutedEventArgs e)
    {
        OsvFindingsCard.IsVisible = false;
        BtnToggleOsvDrawer.IsChecked = false;
    }

    private void OnToggleClusterWidgetChanged(object? sender, RoutedEventArgs e)
    {
        ClusterCountCard.IsVisible = BtnToggleClusterWidget.IsChecked == true;
        if (ClusterCountCard.IsVisible)
            RenderClusterCountWidget();
    }

    private void OnCloseClusterWidgetClick(object? sender, RoutedEventArgs e)
    {
        ClusterCountCard.IsVisible = false;
        BtnToggleClusterWidget.IsChecked = false;
    }

    private void UpdateOsvBadgeCount()
    {
        int totalFindings = _osvAdvisories.Values.Sum(v => v.Count);
        BtnToggleOsvDrawer.Content = totalFindings > 0
            ? $"OSV Findings ({totalFindings})"
            : "OSV Findings (0)";
    }

    private void RenderOsvDrawer()
    {
        OsvFindingsList.Children.Clear();
        int total = _osvAdvisories.Values.Sum(v => v.Count);
        TxtOsvDrawerTitle.Text = $"OSV Advisories · {total} finding(s)";

        if (total == 0)
        {
            OsvFindingsList.Children.Add(new TextBlock
            {
                Text = "No cached vulnerability advisories. Click 🛡 Scan OSV to query OSV.dev.",
                FontSize = 11,
                Foreground = _textMuted,
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var (pkgId, items) in _osvAdvisories.OrderByDescending(kv => kv.Value.Count))
        {
            var pkgLabel = pkgId.Contains(':') ? pkgId[(pkgId.IndexOf(':') + 1)..] : pkgId;
            foreach (var adv in items.Take(4))
            {
                var card = new Border
                {
                    Background = _bgSunken,
                    BorderBrush = _semDanger,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(9, 7)
                };
                var sp = new StackPanel { Spacing = 3 };
                sp.Children.Add(new TextBlock
                {
                    Text = $"{pkgLabel}  ·  {adv.Id} ({adv.Severity})",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = _semDanger,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                sp.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(adv.Summary) ? "Advisory reported by OSV.dev" : adv.Summary,
                    FontSize = 10,
                    Foreground = _textSecondary,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 3
                });
                if (!string.IsNullOrWhiteSpace(adv.FixedVersion))
                {
                    sp.Children.Add(new TextBlock
                    {
                        Text = $"Fixed in: {adv.FixedVersion}",
                        FontSize = 10,
                        Foreground = _semSuccess
                    });
                }
                card.Child = sp;
                OsvFindingsList.Children.Add(card);
            }
        }
    }

    private void RenderClusterCountWidget()
    {
        ClusterCountList.Children.Clear();
        var active = _host.Projects.Where(p => !p.IsArchived).ToList();
        foreach (var c in _host.Clusters)
        {
            int count = active.Count(p => p.EffectivePrimaryClusterId.Equals(c.Id, StringComparison.OrdinalIgnoreCase));
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7 };
            row.Children.Add(new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = BrushFromHex(c.ColorHex),
                VerticalAlignment = VerticalAlignment.Center
            });
            var lbl = new TextBlock
            {
                Text = c.Name,
                FontSize = 11,
                Foreground = _textPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(lbl, 1);
            row.Children.Add(lbl);

            var cnt = new TextBlock
            {
                Text = count.ToString(),
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = _textSecondary
            };
            Grid.SetColumn(cnt, 2);
            row.Children.Add(cnt);

            ClusterCountList.Children.Add(row);
        }
    }

    // ==================== ECOSYSTEM IMPACT GRAPH ====================

    private void RebuildEcosystemGraph()
    {
        _ecosystemSnapshot = _host.GraphBuilder.BuildGraph(
            _host.Config.DevRoot,
            _host.Projects,
            _host.PythonEnvs,
            _host.Clusters);
        RenderClusterCountWidget();
        RenderEcosystemGraph();
    }

    private void RenderEcosystemGraph()
    {
        IntelCanvas.Children.Clear();
        _ecosystemNodePositions.Clear();
        _ecosystemEdges.Clear();
        if (_ecosystemSnapshot is null) return;

        var savedPositions = _host.Db.LoadNodePositions(EcosystemGraphScope);

        var repoNodes = _ecosystemSnapshot.Nodes
            .Where(n => n.Kind == GraphNodeKind.Repository)
            .OrderBy(n => n.Ecosystem)
            .ThenBy(n => n.Label)
            .ToList();

        var pkgNodes = _ecosystemSnapshot.Nodes
            .Where(n => n.Kind == GraphNodeKind.Package && (n.IsSharedImpact || _osvAdvisories.ContainsKey(n.Id)))
            .OrderByDescending(n => _osvAdvisories.ContainsKey(n.Id))
            .ThenByDescending(n => n.DependentRepoCount)
            .Take(28)
            .ToList();

        var visibleNodes = repoNodes.Concat(pkgNodes).ToList();

        // Cluster-spaced layout with persisted custom (x, y) overrides
        var clusterGroups = repoNodes.GroupBy(n => n.ClusterColorHex ?? n.Ecosystem.ToString()).ToList();
        double yCursor = -240;
        foreach (var grp in clusterGroups)
        {
            int idx = 0;
            foreach (var rn in grp)
            {
                if (savedPositions.TryGetValue(rn.Id, out var saved))
                {
                    _ecosystemNodePositions[rn.Id] = new Point(saved.X, saved.Y);
                }
                else
                {
                    int col = idx % 2;
                    int row = idx / 2;
                    _ecosystemNodePositions[rn.Id] = new Point(-430 + col * 210, yCursor + row * 62);
                }
                idx++;
            }
            int rows = Math.Max(1, (int)Math.Ceiling(grp.Count() / 2.0));
            yCursor += rows * 62 + 36; // Explicit gap between ecosystem clusters
        }

        for (int i = 0; i < pkgNodes.Count; i++)
        {
            var pn = pkgNodes[i];
            if (savedPositions.TryGetValue(pn.Id, out var saved))
            {
                _ecosystemNodePositions[pn.Id] = new Point(saved.X, saved.Y);
            }
            else
            {
                double angle = -Math.PI / 2 + (2 * Math.PI * i / Math.Max(1, pkgNodes.Count));
                _ecosystemNodePositions[pn.Id] = new Point(280 + Math.Cos(angle) * 215, Math.Sin(angle) * 245);
            }
        }

        // Draw edges (kept in _ecosystemEdges for live updates during node dragging)
        foreach (var edge in _ecosystemSnapshot.Edges)
        {
            if (!_ecosystemNodePositions.TryGetValue(edge.SourceId, out var p1) ||
                !_ecosystemNodePositions.TryGetValue(edge.TargetId, out var p2))
                continue;
            bool isVulnEdge = _osvAdvisories.ContainsKey(edge.TargetId);
            var line = new Line
            {
                StartPoint = p1,
                EndPoint = p2,
                Stroke = isVulnEdge ? _semDanger : BrushFromHex("#2F3B4A"),
                StrokeThickness = isVulnEdge ? 1.6 : 1.2,
                Opacity = isVulnEdge ? 0.85 : 0.7,
                IsHitTestVisible = false
            };
            _ecosystemEdges.Add((edge.SourceId, edge.TargetId, line));
            IntelCanvas.Children.Add(line);
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var node in visibleNodes)
        {
            if (!_ecosystemNodePositions.TryGetValue(node.Id, out var pt)) continue;
            bool isRepo = node.Kind == GraphNodeKind.Repository;
            bool hasVuln = _osvAdvisories.TryGetValue(node.Id, out var advs) && advs.Count > 0;
            bool isOutdated = !isRepo && _host.OutdatedPythonPackages.ContainsKey(node.Label);

            double w = isRepo ? 178 : 148;
            double h = isRepo ? 42 : 32;
            var accentHex = hasVuln
                ? "#CE6A75"
                : !string.IsNullOrWhiteSpace(node.ClusterColorHex)
                    ? node.ClusterColorHex
                    : isRepo ? "#74A1C8" : "#59AFA7";

            var box = new Border
            {
                Width = w,
                Height = h,
                Background = _bgRaised,
                BorderBrush = BrushFromHex(accentHex),
                BorderThickness = new Thickness(hasVuln ? 2 : isRepo ? 1.5 : 1),
                CornerRadius = new CornerRadius(isRepo ? 8 : 16),
                Padding = new Thickness(10, 4),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            if (hasVuln)
            {
                row.Children.Add(new Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = _semDanger,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            row.Children.Add(new TextBlock
            {
                Text = node.Label,
                FontSize = isRepo ? 12 : 10,
                FontWeight = isRepo ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = _textPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = w - (hasVuln || isOutdated ? 44 : 20)
            });

            if (isOutdated)
            {
                row.Children.Add(new TextBlock
                {
                    Text = "↑",
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = _semWarning,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            box.Child = row;
            Canvas.SetLeft(box, pt.X - w / 2);
            Canvas.SetTop(box, pt.Y - h / 2);

            box.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                if (ev.GetCurrentPoint(IntelViewport).Properties.IsLeftButtonPressed)
                {
                    if (isRepo && ev.ClickCount >= 2)
                    {
                        var match = _host.Projects.FirstOrDefault(p => p.Name.Equals(node.Label, StringComparison.OrdinalIgnoreCase));
                        if (match is not null)
                        {
                            _ = OpenRepoVisualizerAsync(match);
                            return;
                        }
                    }

                    // Begin node drag (persisted on release)
                    _draggingNodeId = node.Id;
                    _draggingNodeVisual = box;
                    _draggingNodeW = w;
                    _draggingNodeH = h;
                    _dragStartViewportPt = ev.GetPosition(IntelViewport);
                    _dragStartNodeCenter = _ecosystemNodePositions[node.Id];
                    _dragMoved = false;

                    ShowEcosystemNodeProbe(node, hasVuln ? advs : null, isOutdated);
                }
            };

            IntelCanvas.Children.Add(box);
            minX = Math.Min(minX, pt.X - w);
            minY = Math.Min(minY, pt.Y - h);
            maxX = Math.Max(maxX, pt.X + w);
            maxY = Math.Max(maxY, pt.Y + h);
        }

        if (minX < maxX)
            _lastGraphBounds = new Rect(minX, minY, maxX - minX, maxY - minY);
        FitCanvasToBounds(_lastGraphBounds);
    }

    private void ShowEcosystemNodeProbe(GraphNodeModel node, List<OsvAdvisoryItem>? advisories, bool isOutdated)
    {
        var vulnSummary = advisories is { Count: > 0 } ? $" · ⚠ {advisories.Count} OSV advisories" : "";
        var outSummary = isOutdated && _host.OutdatedPythonPackages.TryGetValue(node.Label, out var oi)
            ? $" · ↑ {oi.CurrentVersion} → {oi.LatestVersion}"
            : "";

        TxtProbeTitle.Text = $"{node.Label} ({node.Kind}){vulnSummary}{outSummary}";
        TxtProbeDetail.Text = string.IsNullOrWhiteSpace(node.Version) ? node.Subtitle : $"v{node.Version} · {node.Subtitle}";
        ProbeActionsPanel.Children.Clear();

        if (node.Kind == GraphNodeKind.Repository)
        {
            var match = _host.Projects.FirstOrDefault(p => p.Name.Equals(node.Label, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                var btnWs = new Button { Content = "Open Workspace", FontSize = 11 };
                btnWs.Classes.Add("secondary");
                btnWs.Click += (_, _) => _host.RequestOpenProject(match, "Git");
                ProbeActionsPanel.Children.Add(btnWs);

                var btnFiles = new Button { Content = "✦ Explore Files", FontSize = 11 };
                btnFiles.Classes.Add("primary");
                btnFiles.Click += (_, _) => _ = OpenRepoVisualizerAsync(match);
                ProbeActionsPanel.Children.Add(btnFiles);

                var btnVenv = new Button { Content = "Scoped .venv", FontSize = 11 };
                btnVenv.Classes.Add("ghost");
                btnVenv.Click += (_, _) => _ = OpenCreateScopedVenvDialogAsync(match);
                ProbeActionsPanel.Children.Add(btnVenv);
            }
        }
        else if (node.Ecosystem == GraphEcosystem.Python)
        {
            var btnUpgrade = new Button { Content = "Upgrade via uv ↑", FontSize = 11 };
            btnUpgrade.Classes.Add(isOutdated ? "primary" : "secondary");
            btnUpgrade.Click += (_, _) =>
            {
                _ = _host.ExecuteCommandAsync("uv.upgrade-package", new Dictionary<string, string>
                {
                    ["package"] = node.Label
                });
            };
            ProbeActionsPanel.Children.Add(btnUpgrade);
        }
    }

    // ==================== REPO FILE CONSTELLATION (DISTINCT SILHOUETTES) ====================

    private async Task OpenRepoVisualizerAsync(ProjectInfo repo)
    {
        _repoVizProject = repo;
        _isRepoVizMode = true;
        BtnBackToEcosystem.IsVisible = true;
        BtnToggleHeuristics.IsVisible = true;
        BtnScanOsv.IsVisible = false;
        BtnToggleOsvDrawer.IsVisible = false;
        BtnResetLayout.IsVisible = false;
        OsvFindingsCard.IsVisible = false;
        TxtIntelBreadcrumb.Text = $"{repo.Name} · File Constellation";
        SwitchTab("intelligence");
        ClearProbe($"Scanning {repo.Name}…", repo.FullPath);

        try
        {
            var snap = await _host.RepoVisualizer.BuildSnapshotAsync(repo);
            _repoVizSnapshot = snap;
            _expandedFolders = RepoVisualizerService.ComputeDefaultExpandedFolders(snap, maxInitialNodes: 36);
            RenderRepoVisualizer();
            ClearProbe($"{repo.Name} · {snap.TotalFiles} files · {snap.TotalLoc:N0} LOC", "Click folders to expand/collapse · Toggle ✦ Deeper Heuristics for cross-module links.");
        }
        catch (Exception ex)
        {
            ClearProbe("Failed to build repository constellation", ex.Message);
        }
    }

    private void RenderRepoVisualizer()
    {
        IntelCanvas.Children.Clear();
        if (_repoVizSnapshot is null) return;

        var layout = RepoVisualizerService.ComputeRadialLayout(_repoVizSnapshot, _expandedFolders);
        var byId = _repoVizSnapshot.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        // Concentric depth orbit rings
        var radii = layout.Values.Select(p => p.Radius).Where(r => r > 10).Distinct().OrderBy(r => r).ToList();
        foreach (var r in radii)
        {
            var ring = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = BrushFromHex("#22202B"),
                StrokeThickness = 1,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, -r);
            Canvas.SetTop(ring, -r);
            IntelCanvas.Children.Add(ring);
        }

        // Containment edges
        foreach (var kv in layout)
        {
            if (!byId.TryGetValue(kv.Key, out var node) || string.IsNullOrEmpty(node.ParentId)) continue;
            if (!layout.TryGetValue(node.ParentId, out var parentPt)) continue;
            IntelCanvas.Children.Add(new Line
            {
                StartPoint = new Point(parentPt.X, parentPt.Y),
                EndPoint = new Point(kv.Value.X, kv.Value.Y),
                Stroke = BrushFromHex("#312F3D"),
                StrokeThickness = 1,
                IsHitTestVisible = false
            });
        }

        // Optional Deeper Heuristics curved Bezier arcs
        if (_showHeuristics)
        {
            foreach (var edge in _repoVizSnapshot.HeuristicEdges.Take(120))
            {
                if (!layout.TryGetValue(edge.SourceId, out var sPt) || !layout.TryGetValue(edge.TargetId, out var tPt))
                    continue;
                var arcColor = edge.Kind switch
                {
                    RepoEdgeKind.TestTarget => "#65B380",
                    RepoEdgeKind.ConfigReference => "#D9A85B",
                    _ => "#59AFA7"
                };
                var midX = (sPt.X + tPt.X) * 0.5 * 0.72;
                var midY = (sPt.Y + tPt.Y) * 0.5 * 0.72;
                var fig = new PathFigure { StartPoint = new Point(sPt.X, sPt.Y), IsClosed = false };
                fig.Segments?.Add(new QuadraticBezierSegment
                {
                    Point1 = new Point(midX, midY),
                    Point2 = new Point(tPt.X, tPt.Y)
                });
                var geom = new PathGeometry();
                geom.Figures?.Add(fig);
                IntelCanvas.Children.Add(new global::Avalonia.Controls.Shapes.Path
                {
                    Data = geom,
                    Stroke = BrushFromHex(arcColor),
                    StrokeThickness = 1.4,
                    Opacity = 0.6,
                    IsHitTestVisible = false
                });
            }
        }

        double minX = -200, minY = -200, maxX = 200, maxY = 200;
        foreach (var kv in layout)
        {
            if (!byId.TryGetValue(kv.Key, out var node)) continue;
            var (w, h) = RepoVisualizerService.GetNodeFootprint(node.Kind);
            var color = BrushFromHex(string.IsNullOrWhiteSpace(node.ColorHex) ? "#74A1C8" : node.ColorHex);
            bool isExpanded = _expandedFolders.Contains(node.Id);

            Control visual = node.Kind switch
            {
                RepoNodeKind.RepoRoot => BuildRepoRootSilhouette(node, w, h, color),
                RepoNodeKind.Folder => BuildFolderSilhouette(node, w, h, color, isExpanded),
                _ => BuildFileSilhouette(node, w, h, color)
            };

            Canvas.SetLeft(visual, kv.Value.X - w / 2);
            Canvas.SetTop(visual, kv.Value.Y - h / 2);

            visual.PointerPressed += (_, ev) =>
            {
                ev.Handled = true;
                if (node.Kind == RepoNodeKind.Folder)
                {
                    if (!_expandedFolders.Add(node.Id))
                        _expandedFolders.Remove(node.Id);
                    RenderRepoVisualizer();
                    ShowNodeProbe(node);
                }
                else
                {
                    ShowNodeProbe(node);
                }
            };

            IntelCanvas.Children.Add(visual);
            minX = Math.Min(minX, kv.Value.X - w);
            minY = Math.Min(minY, kv.Value.Y - h);
            maxX = Math.Max(maxX, kv.Value.X + w);
            maxY = Math.Max(maxY, kv.Value.Y + h);
        }

        _lastGraphBounds = new Rect(minX, minY, maxX - minX, maxY - minY);
        FitCanvasToBounds(_lastGraphBounds);
    }

    private Control BuildRepoRootSilhouette(RepoTreeNode node, double w, double h, IBrush accent)
    {
        // Aperture Forge Hub: double border + glowing copper core dot + repo title
        var outer = new Border
        {
            Width = w,
            Height = h,
            Background = BrushFromHex("#241C1A"),
            BorderBrush = _accentForge,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(10, 4),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var aperture = new Grid { Width = 18, Height = 18 };
        aperture.Children.Add(new Ellipse { Width = 18, Height = 18, Stroke = _accentForge, StrokeThickness = 1.5 });
        aperture.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = _accentForge });
        row.Children.Add(aperture);

        row.Children.Add(new TextBlock
        {
            Text = node.Name,
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            Foreground = _textPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        outer.Child = row;
        return outer;
    }

    private Control BuildFolderSilhouette(RepoTreeNode node, double w, double h, IBrush accent, bool isExpanded)
    {
        // Protruding top-left folder tab silhouette + chevron + file count pill
        var root = new Grid
        {
            Width = w,
            Height = h,
            Cursor = new Cursor(StandardCursorType.Hand),
            RowDefinitions = new RowDefinitions("7,*")
        };

        // Top-left protruding tab
        var tab = new Border
        {
            Width = Math.Min(46, w * 0.42),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = BrushFromHex("#25232E"),
            BorderBrush = accent,
            BorderThickness = new Thickness(1.2, 1.2, 1.2, 0),
            CornerRadius = new CornerRadius(4, 4, 0, 0)
        };
        Grid.SetRow(tab, 0);
        root.Children.Add(tab);

        var body = new Border
        {
            Background = isExpanded ? BrushFromHex("#23212D") : _bgRaised,
            BorderBrush = accent,
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(0, 6, 6, 6),
            Padding = new Thickness(7, 2)
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 4 };
        row.Children.Add(new TextBlock
        {
            Text = isExpanded ? "▾" : "▸",
            FontSize = 10,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center
        });
        var lbl = new TextBlock
        {
            Text = node.Name,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(lbl, 1);
        row.Children.Add(lbl);

        if (node.TotalDescendantFiles > 0)
        {
            var cnt = new TextBlock
            {
                Text = node.TotalDescendantFiles.ToString(),
                FontSize = 9,
                Foreground = _textMuted,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(cnt, 2);
            row.Children.Add(cnt);
        }
        body.Child = row;
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        return root;
    }

    private Control BuildFileSilhouette(RepoTreeNode node, double w, double h, IBrush accent)
    {
        // Distinct 5-archetype file badges (Test / Config / Docs / Asset / Code) + Git state dot
        string glyph = node.IsTestFile
            ? "✓"
            : node.IsConfigFile
                ? "⚙"
                : node.Extension is ".md" or ".txt" or ".rst"
                    ? "¶"
                    : node.Extension is ".png" or ".svg" or ".ico" or ".jpg" or ".webp"
                        ? "◆"
                        : node.BadgeText;

        var borderBrush = node.IsTestFile ? _semSuccess : node.IsConfigFile ? _semWarning : accent;
        var corner = node.IsConfigFile
            ? new CornerRadius(3)
            : node.IsTestFile
                ? new CornerRadius(12)
                : new CornerRadius(5);

        var box = new Border
        {
            Width = w,
            Height = h,
            Background = _bgRaised,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(node.IsTestFile ? 1.4 : 1),
            CornerRadius = corner,
            Padding = new Thickness(6, 2),
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 5 };
        row.Children.Add(new Border
        {
            Background = _bgSunken,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = glyph,
                FontSize = 8,
                FontWeight = FontWeight.Bold,
                Foreground = borderBrush
            }
        });

        var name = new TextBlock
        {
            Text = node.Name,
            FontSize = 10,
            Foreground = _textPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(name, 1);
        row.Children.Add(name);

        if (node.GitState != RepoFileGitState.Clean)
        {
            var gitColor = node.GitState == RepoFileGitState.Added || node.GitState == RepoFileGitState.Untracked
                ? _semSuccess
                : _semWarning;
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = gitColor,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(dot, 2);
            row.Children.Add(dot);
        }

        box.Child = row;
        return box;
    }

    // ==================== PROBE BAR & PAN/ZOOM/DRAG ====================

    private void ClearProbe(string title, string detail = "")
    {
        TxtProbeTitle.Text = title;
        TxtProbeDetail.Text = detail;
        ProbeActionsPanel.Children.Clear();
    }

    private void ShowNodeProbe(RepoTreeNode node)
    {
        TxtProbeTitle.Text = $"{node.Name} ({node.Kind} · {node.Language})";
        TxtProbeDetail.Text = $"{node.RelativePath} · {node.LineCount:N0} lines";
        ProbeActionsPanel.Children.Clear();

        var root = _repoVizProject?.FullPath;
        if (node.Kind == RepoNodeKind.File)
        {
            var btnOpen = new Button { Content = "Open File", FontSize = 11 };
            btnOpen.Classes.Add("primary");
            btnOpen.Click += (_, _) => ShowToast(AppLauncher.OpenFile(node.FullPath, root).Message);
            ProbeActionsPanel.Children.Add(btnOpen);
        }

        var btnReveal = new Button { Content = "Reveal", FontSize = 11 };
        btnReveal.Classes.Add("secondary");
        btnReveal.Click += (_, _) => ShowToast(AppLauncher.RevealInExplorer(node.FullPath, root).Message);
        ProbeActionsPanel.Children.Add(btnReveal);
    }

    private void ApplyCanvasTransform()
    {
        _intelTransform.Matrix = new Matrix(_zoomScale, 0, 0, _zoomScale, _panOffsetX, _panOffsetY);
    }

    private void FitCanvasToBounds(Rect bounds)
    {
        double vw = IntelViewport.Bounds.Width > 50 ? IntelViewport.Bounds.Width : 960;
        double vh = IntelViewport.Bounds.Height > 50 ? IntelViewport.Bounds.Height : 560;
        double pad = 64;
        double sx = (vw - pad) / Math.Max(100, bounds.Width);
        double sy = (vh - pad) / Math.Max(100, bounds.Height);
        _zoomScale = Math.Clamp(Math.Min(sx, sy), 0.25, 1.5);
        _panOffsetX = vw / 2 - (bounds.X + bounds.Width / 2) * _zoomScale;
        _panOffsetY = vh / 2 - (bounds.Y + bounds.Height / 2) * _zoomScale;
        ApplyCanvasTransform();
    }

    private void OnIntelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_draggingNodeId is not null) return;
        if (e.GetCurrentPoint(IntelViewport).Properties.IsLeftButtonPressed)
        {
            _isPanning = true;
            _panStartPoint = e.GetPosition(IntelViewport);
        }
    }

    private void OnIntelPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingNodeId is not null && _draggingNodeVisual is not null)
        {
            var cur = e.GetPosition(IntelViewport);
            double dx = (cur.X - _dragStartViewportPt.X) / _zoomScale;
            double dy = (cur.Y - _dragStartViewportPt.Y) / _zoomScale;
            if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2) _dragMoved = true;

            var next = new Point(_dragStartNodeCenter.X + dx, _dragStartNodeCenter.Y + dy);
            _ecosystemNodePositions[_draggingNodeId] = next;
            Canvas.SetLeft(_draggingNodeVisual, next.X - _draggingNodeW / 2);
            Canvas.SetTop(_draggingNodeVisual, next.Y - _draggingNodeH / 2);

            // Live-update connected edges
            foreach (var (src, dst, line) in _ecosystemEdges)
            {
                if (string.Equals(src, _draggingNodeId, StringComparison.OrdinalIgnoreCase))
                    line.StartPoint = next;
                else if (string.Equals(dst, _draggingNodeId, StringComparison.OrdinalIgnoreCase))
                    line.EndPoint = next;
            }
            return;
        }

        if (!_isPanning) return;
        var pos = e.GetPosition(IntelViewport);
        _panOffsetX += pos.X - _panStartPoint.X;
        _panOffsetY += pos.Y - _panStartPoint.Y;
        _panStartPoint = pos;
        ApplyCanvasTransform();
    }

    private void OnIntelPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingNodeId is not null)
        {
            if (_dragMoved && _ecosystemNodePositions.TryGetValue(_draggingNodeId, out var finalPt))
            {
                _host.Db.SaveNodePosition(_draggingNodeId, finalPt.X, finalPt.Y, EcosystemGraphScope);
            }
            _draggingNodeId = null;
            _draggingNodeVisual = null;
            _dragMoved = false;
        }
        _isPanning = false;
    }

    private void OnIntelPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var pos = e.GetPosition(IntelViewport);
        double factor = e.Delta.Y > 0 ? 1.12 : 0.89;
        double nextScale = Math.Clamp(_zoomScale * factor, 0.2, 3.0);
        double ratio = nextScale / _zoomScale;
        _panOffsetX = pos.X - (pos.X - _panOffsetX) * ratio;
        _panOffsetY = pos.Y - (pos.Y - _panOffsetY) * ratio;
        _zoomScale = nextScale;
        ApplyCanvasTransform();
    }
}
