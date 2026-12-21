using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LiveNBT.App.GameData;

namespace LiveNBT.App.Views;

/// <summary>
/// A round sky dial for the World page: the sun and moon travel a circle (sunrise on the left, noon
/// at the top, sunset on the right, midnight at the bottom), the sky darkens at night, and the
/// hands glide to each new time. Drag the sun to pick a time; <see cref="TimePicked"/> fires on release.
/// </summary>
public sealed class WorldTimeDial : FrameworkElement
{
    public static readonly DependencyProperty DayTimeProperty = DependencyProperty.Register(
        nameof(DayTime), typeof(int), typeof(WorldTimeDial), new PropertyMetadata(0, OnDayTimeChanged));

    /// <summary>Game time of day, 0 to 23999.</summary>
    public int DayTime { get => (int)GetValue(DayTimeProperty); set => SetValue(DayTimeProperty, value); }

    public static readonly DependencyProperty MoonPhaseProperty = DependencyProperty.Register(
        nameof(MoonPhase), typeof(int), typeof(WorldTimeDial), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Moon phase 0 (full) to 7, drawn on the moon.</summary>
    public int MoonPhase { get => (int)GetValue(MoonPhaseProperty); set => SetValue(MoonPhaseProperty, value); }

    /// <summary>Width of the ring outside the sky disc that holds the hour labels, so the sun never covers them.</summary>
    public const double LabelBand = 13;

    private static readonly DependencyProperty ShownProperty = DependencyProperty.Register(
        "Shown", typeof(double), typeof(WorldTimeDial), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private double Shown { get => (double)GetValue(ShownProperty); set => SetValue(ShownProperty, value); }

    /// <summary>Raised with the picked day time when the user lets go of a drag.</summary>
    public event Action<int>? TimePicked;

    private bool _dragging, _initialized;

    public WorldTimeDial()
    {
        Cursor = Cursors.Hand;
        Focusable = false;
        ToolTip = "Drag the sun or moon to pick a time of day";
    }

    private static void OnDayTimeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var dial = (WorldTimeDial)d;
        if (dial._dragging) return;
        double from = dial.Shown, to = (int)e.NewValue;
        if (!dial._initialized || !dial.IsLoaded || !LiveNBT.App.Shell.Motion.Enabled)
        {
            dial._initialized = true;
            dial.BeginAnimation(ShownProperty, null);
            dial.Shown = to;
            return;
        }
        // always travel forward the short way round the clock (23900 -> 100 goes through midnight)
        double cur = ((from % 24000) + 24000) % 24000;
        double delta = to - cur;
        if (delta < -12000) delta += 24000;
        if (delta > 12000) delta -= 24000;
        bool small = Math.Abs(delta) < 200;   // normal ticking between polls: glide linearly
        dial.BeginAnimation(ShownProperty, new DoubleAnimation(cur, cur + delta,
            TimeSpan.FromMilliseconds(small ? 1000 : 650))
        {
            EasingFunction = small ? null : new CubicEase { EasingMode = EasingMode.EaseInOut },
        });
    }

    protected override Size MeasureOverride(Size available)
    {
        double s = Math.Min(double.IsInfinity(available.Width) ? 160 : available.Width,
                            double.IsInfinity(available.Height) ? 160 : available.Height);
        return new Size(s, s);
    }

    private static Color Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) is Color c ? c : fallback;

    private static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(255, (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    /// <summary>Sky brightness 0..1, close to the game's own curve (bright from about 23500 to 12500).</summary>
    public static double Daylight(double dayTime)
    {
        double celestial = (((dayTime / 24000.0) - 0.25) % 1 + 1) % 1;
        double v = Math.Cos(celestial * Math.PI * 2) * 2 + 0.5;
        return Math.Clamp(v, 0, 1);
    }

    private Point Orbit(Point c, double r, double t)
    {
        double phi = Math.PI * t / 12000.0;
        return new Point(c.X - r * Math.Cos(phi), c.Y - r * Math.Sin(phi));
    }

    /// <summary>
    /// Where things go for a dial of <paramref name="size"/>: the sky disc radius, the sun's orbit, the
    /// sun's outer edge and the distance of the hour labels from the centre. Labels sit in a band
    /// outside the disc, so the sun (which stays inside the disc) can never cover one.
    /// </summary>
    public static (double Disc, double Orbit, double SunEdge, double Labels) Layout(double size)
    {
        double disc = size / 2 - LabelBand;
        double orbit = disc * 0.74;
        double sun = Math.Max(7, disc * 0.11);
        return (disc, orbit, orbit + sun, size / 2 - LabelBand / 2);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size < 40) return;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        var (r, orbit, _, labelRadius) = Layout(size);
        double t = ((Shown % 24000) + 24000) % 24000;

        Color night = Res("Bg0", Color.FromRgb(0x1B, 0x1F, 0x24));
        Color day = Res("AccentSoftCol", Color.FromRgb(0x2C, 0x4A, 0x6E));
        Color dayHi = Res("AccentCol", Color.FromRgb(0x2D, 0x6C, 0xC4));
        Color ground = Res("Bg2", Color.FromRgb(0x2A, 0x31, 0x3A));
        Color line = Res("BorderCol", Color.FromRgb(0x3A, 0x42, 0x4C));
        Color text = Res("TextSecondaryCol", Color.FromRgb(0x9A, 0xA3, 0xAD));
        Color bright = Res("TextPrimaryCol", Color.FromRgb(0xE8, 0xEA, 0xED));

        double light = Daylight(t);
        var sky = new LinearGradientBrush(Mix(night, dayHi, light * 0.85), Mix(night, day, light), 90);
        var clip = new EllipseGeometry(c, r, r);
        dc.PushClip(clip);
        dc.DrawEllipse(sky, null, c, r, r);

        // a few stars when it is dark
        if (light < 0.6)
        {
            var star = new SolidColorBrush(Color.FromArgb((byte)(140 * (1 - light / 0.6)), bright.R, bright.G, bright.B));
            double[,] pts = { { -0.45, -0.55 }, { 0.3, -0.62 }, { 0.55, -0.25 }, { -0.2, -0.3 }, { 0.05, -0.75 }, { -0.62, -0.2 } };
            for (int i = 0; i < pts.GetLength(0); i++)
                dc.DrawEllipse(star, null, new Point(c.X + pts[i, 0] * r, c.Y + pts[i, 1] * r), 1.1, 1.1);
        }

        Point sun = Orbit(c, orbit, t), moon = Orbit(c, orbit, t + 12000);
        var faint = new Pen(new SolidColorBrush(Color.FromArgb(70, bright.R, bright.G, bright.B)), 1) { DashStyle = new DashStyle([2, 4], 0) };
        dc.DrawEllipse(null, faint, c, orbit, orbit);

        // moon in tonight's phase: a dim disc with the lit part on top (full at phase 0, dark at 4)
        double mr = Math.Max(6, r * 0.09);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(70, 0xC9, 0xD1, 0xDA)), null, moon, mr, mr);
        int phase = TimeOfDay.MoonPhase(MoonPhase);
        double lit = TimeOfDay.MoonLit(phase);
        if (lit > 0.02)
        {
            // the shadow disc slides off the moon as it fills; waxing phases (5 to 7) are lit on the right
            double offset = 2 * mr * lit * (phase >= 5 ? -1 : 1);
            Geometry moonGeo = phase == 0 ? new EllipseGeometry(moon, mr, mr)
                : new CombinedGeometry(GeometryCombineMode.Exclude, new EllipseGeometry(moon, mr, mr),
                    new EllipseGeometry(new Point(moon.X + offset, moon.Y), mr, mr));
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(235, 0xC9, 0xD1, 0xDA)), null, moonGeo);
        }

        // sun with a soft glow
        double sr = Math.Max(7, r * 0.11);
        var glow = new RadialGradientBrush(Color.FromArgb(90, 0xF2, 0xF5, 0xFA), Color.FromArgb(0, 0xF2, 0xF5, 0xFA));
        dc.DrawEllipse(glow, null, sun, sr * 2.4, sr * 2.4);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF7)), null, sun, sr, sr);

        // ground below the horizon (hides whatever has set)
        var groundBrush = new SolidColorBrush(Color.FromArgb(235, ground.R, ground.G, ground.B));
        dc.DrawRectangle(groundBrush, null, new Rect(c.X - r, c.Y, 2 * r, r));
        dc.DrawLine(new Pen(new SolidColorBrush(line), 1.2), new Point(c.X - r, c.Y), new Point(c.X + r, c.Y));
        dc.Pop();
        dc.DrawEllipse(null, new Pen(new SolidColorBrush(line), 1.2), c, r, r);

        // hour marks in the band outside the disc: 06 left (sunrise), 12 top, 18 right, 00 bottom
        var labelBrush = new SolidColorBrush(text);
        var tf = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var (tick, label) in new[] { (0.0, "06"), (6000.0, "12"), (12000.0, "18"), (18000.0, "00") })
        {
            Point p = Orbit(c, labelRadius, tick);
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9.5, labelBrush, dpi);
            dc.DrawText(ft, new Point(p.X - ft.Width / 2, p.Y - ft.Height / 2));
        }
    }

    private int TimeAt(Point p)
    {
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        double phi = Math.Atan2(c.Y - p.Y, c.X - p.X);
        double t = phi / Math.PI * 12000.0;
        return TimeOfDay.DayTimeOf((long)Math.Round(t));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!IsEnabled) return;
        _dragging = true;
        CaptureMouse();
        BeginAnimation(ShownProperty, null);
        Shown = TimeAt(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging) Shown = TimeAt(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        int picked = TimeOfDay.DayTimeOf((long)Math.Round(Shown));
        TimePicked?.Invoke(picked);
        e.Handled = true;
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters p) => new PointHitTestResult(this, p.HitPoint);
}
