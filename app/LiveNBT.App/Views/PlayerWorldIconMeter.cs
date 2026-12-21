using System.Windows;
using System.Windows.Media;

namespace LiveNBT.App.Views;

/// <summary>
/// A row of hearts or drumsticks like the game's own HUD: each icon is two points, drawn full, half or
/// empty. Above 20 points the row keeps 10 icons and each stands for a bigger share, so the size never
/// explodes. Colours come from the theme (accent for hearts, the lighter accent for food).
/// </summary>
public sealed class PwIconMeter : FrameworkElement
{
    public enum IconKind { Heart, Food }

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(IconKind), typeof(PwIconMeter), new FrameworkPropertyMetadata(IconKind.Heart, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(PwIconMeter), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(PwIconMeter), new FrameworkPropertyMetadata(20.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IconKind Kind { get => (IconKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    private const double Icon = 16, Spacing = 3, Shape = 13;   // shapes are drawn in a 13 by 13 box and scaled up

    /// <summary>Fill of each icon, 0 (empty), 0.5 (half) or 1 (full), for a value out of a maximum (pure, for tests).</summary>
    public static double[] Fills(double value, double max)
    {
        int icons = (int)Math.Clamp(Math.Ceiling(max / 2), 1, 10);
        double per = Math.Max(2, max / icons);   // points per icon: 2 like the game, more above 20
        var fills = new double[icons];
        for (int i = 0; i < icons; i++)
        {
            double left = value - i * per;
            fills[i] = left >= per - 1e-9 ? 1 : left >= per / 2 - 1e-9 ? 0.5 : 0;
        }
        return fills;
    }

    protected override Size MeasureOverride(Size available)
    {
        int n = Fills(0, Maximum).Length;
        return new Size(n * Icon + (n - 1) * Spacing, Icon);
    }

    private static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static readonly Geometry HeartShape = Geometry.Parse(
        "M 6.5,12 C 6.5,12 0.5,8 0.5,4.2 C 0.5,2 2.2,0.6 4,0.6 C 5.2,0.6 6,1.3 6.5,2.2 C 7,1.3 7.8,0.6 9,0.6 C 10.8,0.6 12.5,2 12.5,4.2 C 12.5,8 6.5,12 6.5,12 Z");

    // a drumstick: round meat at the top right, a bone handle to the bottom left
    private static readonly Geometry FoodShape = Geometry.Combine(
        new EllipseGeometry(new Point(8.2, 4.8), 4.3, 4.3),
        Geometry.Parse("M 1.2,11 L 2.6,12.4 L 6,9 L 4,7 Z M 0.6,10.2 A 1.1,1.1 0 1 0 2.4,9.4 Z M 2.2,12.4 A 1.1,1.1 0 1 0 3.6,11.2 Z"),
        GeometryCombineMode.Union, null);

    protected override void OnRender(DrawingContext dc)
    {
        double[] fills = Fills(Value, Maximum);
        Brush full = Kind == IconKind.Heart ? Res("AccentBrush", Color.FromRgb(0x2D, 0x6C, 0xC4)) : Res("AccentHoverBrush", Color.FromRgb(0x3A, 0x7B, 0xD5));
        Brush empty = Res("Bg3Brush", Color.FromRgb(0x33, 0x3A, 0x44));
        var outline = new Pen(Res("BorderBrush", Color.FromRgb(0x3A, 0x42, 0x4C)), 0.8);
        Geometry shape = Kind == IconKind.Heart ? HeartShape : FoodShape;
        for (int i = 0; i < fills.Length; i++)
        {
            // like the HUD: hearts fill from the left, the food bar from the right
            bool fromRight = Kind == IconKind.Food;
            double x = (fromRight ? fills.Length - 1 - i : i) * (Icon + Spacing);
            dc.PushTransform(new TranslateTransform(x, 0));
            dc.PushTransform(new ScaleTransform(Icon / Shape, Icon / Shape));
            dc.DrawGeometry(empty, outline, shape);
            if (fills[i] > 0)
            {
                if (fills[i] < 1) dc.PushClip(new RectangleGeometry(new Rect(fromRight ? Shape / 2 : 0, 0, Shape / 2, Shape)));
                dc.DrawGeometry(full, null, shape);
                if (fills[i] < 1) dc.Pop();
            }
            dc.Pop();
            dc.Pop();
        }
    }
}
