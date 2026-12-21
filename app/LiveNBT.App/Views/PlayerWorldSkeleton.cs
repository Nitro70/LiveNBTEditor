using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LiveNBT.App.Shell;

namespace LiveNBT.App.Views;

/// <summary>
/// Placeholder cards shown while a Player or World page waits for its first read, so the page never
/// looks empty or broken. A soft highlight sweeps across the bars; with Reduce motion (the shell's
/// <see cref="Motion"/> switch) the bars stay still.
/// </summary>
public sealed class PlayerWorldSkeleton : FrameworkElement
{
    public static readonly DependencyProperty CardsProperty = DependencyProperty.Register(
        nameof(Cards), typeof(int), typeof(PlayerWorldSkeleton), new FrameworkPropertyMetadata(4, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>How many placeholder cards to draw (split over two columns when there is room).</summary>
    public int Cards { get => (int)GetValue(CardsProperty); set => SetValue(CardsProperty, value); }

    public static readonly DependencyProperty HasHeaderProperty = DependencyProperty.Register(
        nameof(HasHeader), typeof(bool), typeof(PlayerWorldSkeleton), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Draw a full-width summary card first (the Player page's header).</summary>
    public bool HasHeader { get => (bool)GetValue(HasHeaderProperty); set => SetValue(HasHeaderProperty, value); }

    private const double CardHeight = 196, Gap = 14, ShimmerWidth = 280;
    private readonly TranslateTransform _sweep = new(-ShimmerWidth, 0);
    private readonly LinearGradientBrush _shimmer;

    public PlayerWorldSkeleton()
    {
        IsHitTestVisible = false;
        _shimmer = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(ShimmerWidth, 0),
            Transform = _sweep,
        };
        _shimmer.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0));
        _shimmer.GradientStops.Add(new GradientStop(Color.FromArgb(22, 255, 255, 255), 0.5));
        _shimmer.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
        IsVisibleChanged += (_, _) => UpdateSweep();
        Loaded += (_, _) => { Motion.EnabledChanged += OnMotionChanged; UpdateSweep(); };
        Unloaded += (_, _) => { Motion.EnabledChanged -= OnMotionChanged; _sweep.BeginAnimation(TranslateTransform.XProperty, null); };
        SizeChanged += (_, _) => UpdateSweep();
    }

    /// <summary>True while the highlight is moving (visible, loaded and motion allowed).</summary>
    public bool IsSweeping { get; private set; }

    private void OnMotionChanged() => Dispatcher.Invoke(() => { UpdateSweep(); InvalidateVisual(); });

    private void UpdateSweep()
    {
        bool run = Motion.Enabled && IsVisible && IsLoaded && ActualWidth > 0;
        if (run == IsSweeping && !(run && IsLoaded)) return;
        IsSweeping = run;
        if (!run) { _sweep.BeginAnimation(TranslateTransform.XProperty, null); _sweep.X = -ShimmerWidth; return; }
        _sweep.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-ShimmerWidth, ActualWidth + ShimmerWidth, TimeSpan.FromMilliseconds(1500))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = Motion.EaseInOut,
        });
    }

    private bool TwoColumns => ActualWidth >= 820;

    protected override Size MeasureOverride(Size available)
    {
        double w = double.IsInfinity(available.Width) ? 900 : available.Width;
        int perColumn = w >= 820 ? (Cards + 1) / 2 : Cards;
        double h = perColumn * (CardHeight + Gap) + (HasHeader ? 150 + Gap : 0);
        return new Size(w, h);
    }

    private static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        if (w < 40) return;
        Brush card = Res("Bg1Brush", Color.FromRgb(0x22, 0x27, 0x2E));
        Brush bar = Res("Bg3Brush", Color.FromRgb(0x33, 0x3A, 0x44));
        Brush border = Res("BorderSubtleBrush", Color.FromRgb(0x2E, 0x35, 0x3E));
        var pen = new Pen(border, 1);
        bool shimmer = Motion.Enabled;

        void Bar(double x, double y, double bw, double bh, double r = 4)
        {
            var rect = new Rect(x, y, Math.Max(0, bw), bh);
            dc.DrawRoundedRectangle(bar, null, rect, r, r);
            if (shimmer) dc.DrawRoundedRectangle(_shimmer, null, rect, r, r);
        }

        void Card(Rect r, int lines)
        {
            dc.DrawRoundedRectangle(card, pen, r, 8, 8);
            double x = r.X + 18, y = r.Y + 16;
            Bar(x, y, 30, 30, 15);
            Bar(x + 40, y + 2, Math.Min(150, r.Width * 0.35), 12);
            Bar(x + 40, y + 20, Math.Min(260, r.Width * 0.55), 9);
            y += 50;
            for (int i = 0; i < lines; i++, y += 30)
                Bar(x, y, (r.Width - 36) * (i % 3 == 2 ? 0.55 : i % 2 == 0 ? 0.92 : 0.75), 22, 5);
        }

        double top = 0;
        if (HasHeader)
        {
            var h = new Rect(0.5, 0.5, w - 1, 150);
            dc.DrawRoundedRectangle(card, pen, h, 8, 8);
            Bar(20, 22, 58, 58, 29);
            Bar(94, 26, 140, 16);
            Bar(94, 54, 220, 12);
            Bar(Math.Max(330, w - 400), 26, Math.Min(380, w - 350), 8);
            Bar(Math.Max(330, w - 400), 56, Math.Min(380, w - 350), 8);
            Bar(20, 108, Math.Min(560, w - 40), 26, 5);
            top = 150 + Gap;
        }
        int cols = TwoColumns ? 2 : 1;
        double colW = cols == 2 ? (w - Gap) / 2 : w;
        for (int i = 0; i < Cards; i++)
        {
            int col = cols == 2 ? i % 2 : 0, row = cols == 2 ? i / 2 : i;
            var r = new Rect(col * (colW + Gap) + 0.5, top + row * (CardHeight + Gap) + 0.5, colW - 1, CardHeight);
            Card(r, 4);
        }
    }
}
