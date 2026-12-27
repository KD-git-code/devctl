using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DevCtl.UI.Motion;

namespace DevCtl.UI.Themes.Observatory;

public enum ObservatoryMorphState
{
    Orbital = 0,
    Network = 1,
    Structure = 2
}

/// <summary>
/// Lightweight native WPF homage to KD Observatory's 48px technical drafting grid +
/// 3D-to-ASCII morphing orbital/network/tesseract canvas.
/// Runs only when KD Observatory mode is active (0% CPU when disabled).
/// </summary>
public sealed class ObservatoryBackdrop : FrameworkElement
{
    private const string AsciiRamp = " .:-=+*#%@";
    private readonly DispatcherTimer _timer;
    private readonly Typeface _monoFace = new(new FontFamily("Cascadia Code, Consolas, Courier New"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private readonly Pen _gridPen;
    private readonly SolidColorBrush[] _rampBrushes;

    private readonly MorphPt[] _points;
    private readonly StarPt[] _stars;

    private double _angleY;
    private double _angleX = 0.25;
    private double _morphCurrent;
    private double _morphTarget;
    private double _cursorX = 0.5;
    private double _cursorY = 0.5;
    private bool _isActive;

    private struct MorphPt
    {
        public double X0, Y0, Z0; // Orbital planet + ring
        public double X1, Y1, Z1; // Network Fibonacci constellation
        public double X2, Y2, Z2; // Structure nested wireframe tesseract
    }

    private struct StarPt
    {
        public double X, Y, Depth;
        public string Glyph;
    }

    public ObservatoryBackdrop()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;

        _gridPen = new Pen(new SolidColorBrush(Color.FromArgb(10, 250, 250, 250)), 1.0);
        _gridPen.Freeze();

        _rampBrushes = new SolidColorBrush[AsciiRamp.Length];
        for (int i = 0; i < AsciiRamp.Length; i++)
        {
            byte alpha = (byte)(12 + i * 7); // Atmospheric, never competes with foreground text
            var b = new SolidColorBrush(Color.FromArgb(alpha, 232, 236, 245));
            b.Freeze();
            _rampBrushes[i] = b;
        }

        (_points, _stars) = BuildGeometry(210);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(48) }; // ~20 FPS, ultra-lightweight
        _timer.Tick += (_, _) =>
        {
            _angleY += 0.015;
            _morphCurrent += (_morphTarget - _morphCurrent) * 0.08;
            InvalidateVisual();
        };

        Unloaded += (_, _) => _timer.Stop();
    }

    public void SetActive(bool active)
    {
        _isActive = active;
        Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active && MotionService.EffectiveEnabled)
            _timer.Start();
        else
            _timer.Stop();
        InvalidateVisual();
    }

    public void SetMorphTarget(ObservatoryMorphState state)
    {
        _morphTarget = (double)state;
        if (!_timer.IsEnabled && _isActive)
        {
            _morphCurrent = _morphTarget;
            InvalidateVisual();
        }
    }

    public void SetCursor(double normX, double normY)
    {
        _cursorX = Math.Clamp(normX, 0, 1);
        _cursorY = Math.Clamp(normY, 0, 1);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_isActive || ActualWidth < 20 || ActualHeight < 20) return;

        // 1. 48px Technical Drafting Grid
        const double step = 48.0;
        for (double x = 0; x < ActualWidth; x += step)
            dc.DrawLine(_gridPen, new Point(x, 0), new Point(x, ActualHeight));
        for (double y = 0; y < ActualHeight; y += step)
            dc.DrawLine(_gridPen, new Point(0, y), new Point(ActualWidth, y));

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 2. Ambient Parallax ASCII Starfield
        double px = (_cursorX - 0.5) * 18.0;
        double py = (_cursorY - 0.5) * 14.0;
        for (int i = 0; i < _stars.Length; i++)
        {
            var s = _stars[i];
            double sx = s.X * ActualWidth - px * s.Depth;
            double sy = s.Y * ActualHeight - py * s.Depth;
            var ft = new FormattedText(s.Glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                _monoFace, 10.5, _rampBrushes[2], dpi);
            dc.DrawText(ft, new Point(sx, sy));
        }

        // 3. 3D-to-ASCII Morphing Projection (anchored subtly on the right-center canvas)
        double cx = ActualWidth * 0.72 + (_cursorX - 0.5) * 16.0;
        double cy = ActualHeight * 0.56 + (_cursorY - 0.5) * 12.0;
        double scale = Math.Min(ActualWidth, ActualHeight) * 0.27;

        double rotY = _angleY + (_cursorX - 0.5) * 0.45;
        double rotX = _angleX + (_cursorY - 0.5) * 0.35;
        double cosY = Math.Cos(rotY), sinY = Math.Sin(rotY);
        double cosX = Math.Cos(rotX), sinX = Math.Sin(rotX);

        double m = Math.Clamp(_morphCurrent, 0, 2);

        for (int i = 0; i < _points.Length; i++)
        {
            var p = _points[i];
            double x, y, z;
            if (m <= 1.0)
            {
                double t = Smoothstep(m);
                x = p.X0 + (p.X1 - p.X0) * t;
                y = p.Y0 + (p.Y1 - p.Y0) * t;
                z = p.Z0 + (p.Z1 - p.Z0) * t;
            }
            else
            {
                double t = Smoothstep(m - 1.0);
                x = p.X1 + (p.X2 - p.X1) * t;
                y = p.Y1 + (p.Y2 - p.Y1) * t;
                z = p.Z1 + (p.Z2 - p.Z1) * t;
            }

            // Rotate Y then X
            double rx = x * cosY - z * sinY;
            double rz1 = x * sinY + z * cosY;
            double ry = y * cosX - rz1 * sinX;
            double rz = y * sinX + rz1 * cosX;

            double persp = 3.2 / (3.2 - rz);
            double screenX = cx + rx * scale * persp;
            double screenY = cy + ry * scale * persp;

            if (screenX < 0 || screenX > ActualWidth - 10 || screenY < 0 || screenY > ActualHeight - 10)
                continue;

            double depthNorm = Math.Clamp((rz + 1.5) / 3.0, 0.0, 0.999);
            int idx = Math.Clamp((int)(depthNorm * AsciiRamp.Length), 1, AsciiRamp.Length - 1);

            var ft = new FormattedText(AsciiRamp[idx].ToString(), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, _monoFace, 12.0, _rampBrushes[idx], dpi);
            dc.DrawText(ft, new Point(screenX, screenY));
        }
    }

    private static double Smoothstep(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static (MorphPt[] Points, StarPt[] Stars) BuildGeometry(int count)
    {
        var rng = new Random(20261228);
        var pts = new MorphPt[count];

        // Prebuild cube wireframe edges for State 2 (Nested Tesseract)
        var edges = new List<(double x1, double y1, double z1, double x2, double y2, double z2)>();
        void AddCube(double s)
        {
            double[,] v =
            {
                {-s,-s,-s},{s,-s,-s},{s,s,-s},{-s,s,-s},
                {-s,-s,s},{s,-s,s},{s,s,s},{-s,s,s}
            };
            int[,] pairs = { {0,1},{1,2},{2,3},{3,0},{4,5},{5,6},{6,7},{7,4},{0,4},{1,5},{2,6},{3,7} };
            for (int k = 0; k < 12; k++)
                edges.Add((v[pairs[k,0],0], v[pairs[k,0],1], v[pairs[k,0],2], v[pairs[k,1],0], v[pairs[k,1],1], v[pairs[k,1],2]));
        }
        AddCube(1.0);
        AddCube(0.54);
        int[] signs = { -1, 1 };
        foreach (var sx in signs)
            foreach (var sy in signs)
                foreach (var sz in signs)
                    edges.Add((sx * 0.54, sy * 0.54, sz * 0.54, sx * 1.0, sy * 1.0, sz * 1.0));

        // Fibonacci hubs for State 1 (Network Constellation)
        const int hubCount = 16;
        var hubs = new (double x, double y, double z)[hubCount];
        double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
        for (int h = 0; h < hubCount; h++)
        {
            double hy = 1.0 - (h / (double)(hubCount - 1)) * 2.0;
            double hr = Math.Sqrt(Math.Max(0, 1.0 - hy * hy));
            double th = golden * h;
            double rad = 1.15 + (rng.NextDouble() - 0.5) * 0.45;
            hubs[h] = (Math.Cos(th) * hr * rad, hy * rad * 0.88, Math.Sin(th) * hr * rad);
        }

        double ringTilt = 0.42;
        double cosT = Math.Cos(ringTilt), sinT = Math.Sin(ringTilt);
        int planetN = (int)(count * 0.58);

        for (int i = 0; i < count; i++)
        {
            // State 0: Orbital Sphere + Tilted Ring
            double x0, y0, z0;
            if (i < planetN)
            {
                double py = 1.0 - (i / (double)(planetN - 1)) * 2.0;
                double pr = Math.Sqrt(Math.Max(0, 1.0 - py * py));
                double th = golden * i;
                x0 = Math.Cos(th) * pr * 0.72;
                y0 = py * 0.72;
                z0 = Math.Sin(th) * pr * 0.72;
            }
            else
            {
                double a = (i - planetN) / (double)(count - planetN) * Math.PI * 2.0;
                double r = 1.12 + (i % 3) * 0.14;
                double rx = Math.Cos(a) * r;
                double rz = Math.Sin(a) * r;
                x0 = rx;
                y0 = -rz * sinT;
                z0 = rz * cosT;
            }

            // State 1: Network Hubs + Connecting Edges
            int hA = i % hubCount;
            int hB = (i * 5 + 3) % hubCount;
            double frac = (i % 7) / 6.0;
            double x1 = hubs[hA].x + (hubs[hB].x - hubs[hA].x) * frac;
            double y1 = hubs[hA].y + (hubs[hB].y - hubs[hA].y) * frac;
            double z1 = hubs[hA].z + (hubs[hB].z - hubs[hA].z) * frac;

            // State 2: Nested Tesseract Wireframe
            var e = edges[i % edges.Count];
            double ef = ((i / edges.Count) % 7 + 0.5) / 7.0;
            double x2 = e.x1 + (e.x2 - e.x1) * ef;
            double y2 = e.y1 + (e.y2 - e.y1) * ef;
            double z2 = e.z1 + (e.z2 - e.z1) * ef;

            pts[i] = new MorphPt { X0 = x0, Y0 = y0, Z0 = z0, X1 = x1, Y1 = y1, Z1 = z1, X2 = x2, Y2 = y2, Z2 = z2 };
        }

        string[] starChars = { ".", "·", "+", ":" };
        var stars = new StarPt[36];
        for (int s = 0; s < stars.Length; s++)
        {
            stars[s] = new StarPt
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                Depth = 0.3 + rng.NextDouble() * 0.8,
                Glyph = starChars[s % starChars.Length]
            };
        }

        return (pts, stars);
    }
}
