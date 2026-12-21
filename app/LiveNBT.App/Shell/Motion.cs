using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LiveNBT.App.Shell;

/// <summary>
/// The single place every animation in the app goes through, so "Reduce motion" is one switch.
///
/// Code calls <see cref="To"/>, <see cref="FadeIn"/>, <see cref="Pulse"/> and friends. XAML templates
/// never use storyboards; instead triggers set a target value on an attached property here
/// (<c>shell:Motion.ToOpacity</c>, <c>ToAngle</c>, <c>ToScale</c>, <c>ToX</c>, <c>ToY</c>) and the
/// helper eases the real property there. With motion off (or before the element is loaded) the
/// value is applied instantly, so a reduced-motion user sees the same end states with no movement.
/// </summary>
public static class Motion
{
    public const double FastMs = 120;
    public const double NormalMs = 180;
    public const double SlowMs = 220;

    private static bool _enabled = SystemParameters.ClientAreaAnimation;

    /// <summary>False when the user (or Windows) asked for reduced motion.</summary>
    public static bool Enabled => _enabled;

    public static event Action? EnabledChanged;

    public static void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        EnabledChanged?.Invoke();
    }

    /// <summary>Fluent's "fast in, slow out": most of the distance in the first third.</summary>
    public static readonly IEasingFunction EaseOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    public static readonly IEasingFunction EaseInOut = Freeze(new SineEase { EasingMode = EasingMode.EaseInOut });

    private static IEasingFunction Freeze(EasingFunctionBase e) { e.Freeze(); return e; }

    // ================= code API =================

    /// <summary>Ease <paramref name="property"/> of <paramref name="target"/> to <paramref name="to"/>.
    /// Instant when motion is off. <paramref name="done"/> runs either way.</summary>
    public static void To(IAnimatable target, DependencyProperty property, double to, double ms = NormalMs,
                          double? from = null, IEasingFunction? ease = null, Action? done = null)
    {
        if (!Enabled || ms <= 0)
        {
            Snap(target, property, to);
            done?.Invoke();
            return;
        }
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = ease ?? EaseOut,
            FillBehavior = FillBehavior.HoldEnd,
        };
        if (from is { } f) anim.From = f;
        var running = Running.GetOrCreateValue(target);
        running[property] = anim;
        anim.Completed += (_, _) =>
        {
            // a newer animation replaced this one: leave the property to it
            if (!running.TryGetValue(property, out var current) || !ReferenceEquals(current, anim)) return;
            running.Remove(property);
            // hand the end value back to the base layer so later instant sets are not masked
            target.BeginAnimation(property, null);
            ((DependencyObject)target).SetValue(property, to);
            done?.Invoke();
        };
        target.BeginAnimation(property, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IAnimatable, Dictionary<DependencyProperty, AnimationTimeline>> Running = new();

    /// <summary>Stop any running animation on the property and set it now.</summary>
    public static void Snap(IAnimatable target, DependencyProperty property, double value)
    {
        if (Running.TryGetValue(target, out var running)) running.Remove(property);
        target.BeginAnimation(property, null);
        ((DependencyObject)target).SetValue(property, value);
    }

    /// <summary>Fade in and settle from a small offset (page transitions, toasts, list items).</summary>
    public static void FadeIn(UIElement el, double ms = NormalMs, double offsetX = 0, double offsetY = 0, Action? done = null)
    {
        var t = TransformOf<TranslateTransform>(el);
        if (!Enabled)
        {
            Snap(el, UIElement.OpacityProperty, 1);
            Snap(t, TranslateTransform.XProperty, 0);
            Snap(t, TranslateTransform.YProperty, 0);
            done?.Invoke();
            return;
        }
        To(el, UIElement.OpacityProperty, 1, ms, from: 0, done: done);
        if (offsetX != 0) To(t, TranslateTransform.XProperty, 0, ms, from: offsetX);
        if (offsetY != 0) To(t, TranslateTransform.YProperty, 0, ms, from: offsetY);
    }

    /// <summary>Fade out and drift; <paramref name="done"/> runs at the end (collapse or remove there).</summary>
    public static void FadeOut(UIElement el, double ms = FastMs, double offsetX = 0, double offsetY = 0, Action? done = null)
    {
        if (!Enabled) { done?.Invoke(); return; }
        var t = TransformOf<TranslateTransform>(el);
        To(el, UIElement.OpacityProperty, 0, ms, ease: EaseInOut, done: done);
        if (offsetX != 0) To(t, TranslateTransform.XProperty, offsetX, ms, ease: EaseInOut);
        if (offsetY != 0) To(t, TranslateTransform.YProperty, offsetY, ms, ease: EaseInOut);
    }

    /// <summary>A soft, endless breathing pulse on opacity (and optional scale). Off: steady at <paramref name="high"/>.</summary>
    public static void Pulse(UIElement el, double low = 0.35, double high = 1, double periodMs = 1100, double scaleTo = 1)
    {
        StopPulse(el, high);
        if (!Enabled) return;
        var op = new DoubleAnimation(high, low, TimeSpan.FromMilliseconds(periodMs / 2))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = EaseInOut,
        };
        el.BeginAnimation(UIElement.OpacityProperty, op);
        if (scaleTo != 1)
        {
            var s = TransformOf<ScaleTransform>(el, center: true);
            var sc = new DoubleAnimation(1, scaleTo, TimeSpan.FromMilliseconds(periodMs / 2))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = EaseInOut,
            };
            s.BeginAnimation(ScaleTransform.ScaleXProperty, sc);
            s.BeginAnimation(ScaleTransform.ScaleYProperty, sc);
        }
    }

    public static void StopPulse(UIElement el, double opacity = 1)
    {
        Snap(el, UIElement.OpacityProperty, opacity);
        if (el.RenderTransform is ScaleTransform or TransformGroup)
        {
            var s = TransformOf<ScaleTransform>(el, center: true);
            Snap(s, ScaleTransform.ScaleXProperty, 1);
            Snap(s, ScaleTransform.ScaleYProperty, 1);
        }
    }

    /// <summary>One expanding, fading ring: the "connected" ping. Nothing when motion is off.</summary>
    public static void Ripple(UIElement ring, double scaleTo = 2.6, double ms = 650)
    {
        if (!Enabled) { Snap(ring, UIElement.OpacityProperty, 0); return; }
        var s = TransformOf<ScaleTransform>(ring, center: true);
        To(s, ScaleTransform.ScaleXProperty, scaleTo, ms, from: 1);
        To(s, ScaleTransform.ScaleYProperty, scaleTo, ms, from: 1);
        To(ring, UIElement.OpacityProperty, 0, ms, from: 0.7);
    }

    /// <summary>Endless left-to-right sweep for an indeterminate progress bar (X from -width to +width).</summary>
    public static void Sweep(TranslateTransform t, double from, double to, double ms = 1300)
    {
        t.BeginAnimation(TranslateTransform.XProperty, null);
        if (!Enabled) { t.X = 0; return; }
        t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = EaseInOut,
        });
    }

    /// <summary>Get (or install) a mutable transform of type T on the element, keeping any others.</summary>
    public static T TransformOf<T>(UIElement el, bool center = false) where T : Transform, new()
    {
        if (center && el.RenderTransformOrigin == default) el.RenderTransformOrigin = new Point(0.5, 0.5);
        Transform rt = el.RenderTransform;
        if (rt is T same && !same.IsFrozen) return same;
        if (rt is TransformGroup g && !g.IsFrozen)
        {
            if (g.Children.OfType<T>().FirstOrDefault() is { IsFrozen: false } found) return found;
            var add = new T();
            g.Children.Add(add);
            return add;
        }
        if (rt is T frozen)   // a shared/frozen template value: take a private copy
        {
            var copy = (T)frozen.Clone();
            el.RenderTransform = copy;
            return copy;
        }
        var created = new T();
        if (rt is null || rt.Value.IsIdentity) el.RenderTransform = created;
        else
        {
            var group = new TransformGroup();
            group.Children.Add(rt.IsFrozen ? rt.Clone() : rt);
            group.Children.Add(created);
            el.RenderTransform = group;
        }
        return created;
    }

    // ================= attached targets for templates =================

    public static readonly DependencyProperty ToOpacityProperty = DependencyProperty.RegisterAttached(
        "ToOpacity", typeof(double), typeof(Motion), new PropertyMetadata(double.NaN, OnToOpacity));
    public static double GetToOpacity(DependencyObject d) => (double)d.GetValue(ToOpacityProperty);
    public static void SetToOpacity(DependencyObject d, double v) => d.SetValue(ToOpacityProperty, v);

    private static void OnToOpacity(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.NewValue is not double v || double.IsNaN(v)) return;
        if (IsLive(el)) To(el, UIElement.OpacityProperty, v, GetDuration(el));
        else Snap(el, UIElement.OpacityProperty, v);
    }

    public static readonly DependencyProperty ToAngleProperty = DependencyProperty.RegisterAttached(
        "ToAngle", typeof(double), typeof(Motion), new PropertyMetadata(double.NaN, OnToAngle));
    public static double GetToAngle(DependencyObject d) => (double)d.GetValue(ToAngleProperty);
    public static void SetToAngle(DependencyObject d, double v) => d.SetValue(ToAngleProperty, v);

    private static void OnToAngle(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.NewValue is not double v || double.IsNaN(v)) return;
        var r = TransformOf<RotateTransform>(el);
        if (IsLive(el)) To(r, RotateTransform.AngleProperty, v, GetDuration(el));
        else Snap(r, RotateTransform.AngleProperty, v);
    }

    public static readonly DependencyProperty ToScaleProperty = DependencyProperty.RegisterAttached(
        "ToScale", typeof(double), typeof(Motion), new PropertyMetadata(double.NaN, OnToScale));
    public static double GetToScale(DependencyObject d) => (double)d.GetValue(ToScaleProperty);
    public static void SetToScale(DependencyObject d, double v) => d.SetValue(ToScaleProperty, v);

    private static void OnToScale(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.NewValue is not double v || double.IsNaN(v)) return;
        var s = TransformOf<ScaleTransform>(el, center: true);
        double ms = GetDuration(el);
        if (IsLive(el))
        {
            To(s, ScaleTransform.ScaleXProperty, v, ms);
            To(s, ScaleTransform.ScaleYProperty, v, ms);
        }
        else
        {
            Snap(s, ScaleTransform.ScaleXProperty, v);
            Snap(s, ScaleTransform.ScaleYProperty, v);
        }
    }

    public static readonly DependencyProperty ToXProperty = DependencyProperty.RegisterAttached(
        "ToX", typeof(double), typeof(Motion), new PropertyMetadata(double.NaN, OnToX));
    public static double GetToX(DependencyObject d) => (double)d.GetValue(ToXProperty);
    public static void SetToX(DependencyObject d, double v) => d.SetValue(ToXProperty, v);

    private static void OnToX(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.NewValue is not double v || double.IsNaN(v)) return;
        var t = TransformOf<TranslateTransform>(el);
        if (IsLive(el)) To(t, TranslateTransform.XProperty, v, GetDuration(el));
        else Snap(t, TranslateTransform.XProperty, v);
    }

    /// <summary>Per-element duration override for the To* targets (ms). Default <see cref="FastMs"/>.</summary>
    public static readonly DependencyProperty DurationProperty = DependencyProperty.RegisterAttached(
        "Duration", typeof(double), typeof(Motion), new PropertyMetadata(FastMs));
    public static double GetDuration(DependencyObject d) => (double)d.GetValue(DurationProperty);
    public static void SetDuration(DependencyObject d, double v) => d.SetValue(DurationProperty, v);

    /// <summary>Fade (and lift by 4 px) when the element first loads: list items, focus rings.</summary>
    public static readonly DependencyProperty AppearProperty = DependencyProperty.RegisterAttached(
        "Appear", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnAppear));
    public static bool GetAppear(DependencyObject d) => (bool)d.GetValue(AppearProperty);
    public static void SetAppear(DependencyObject d, bool v) => d.SetValue(AppearProperty, v);

    private static void OnAppear(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe || e.NewValue is not true) return;
        // opacity drops to 0 only inside Loaded, right before animating, so an element that is
        // rendered without ever loading (offscreen screenshots) still shows at full opacity
        fe.Loaded += (_, _) => { if (Enabled) FadeIn(fe, NormalMs, offsetY: GetAppearOffset(fe)); };
    }

    public static readonly DependencyProperty AppearOffsetProperty = DependencyProperty.RegisterAttached(
        "AppearOffset", typeof(double), typeof(Motion), new PropertyMetadata(4.0));
    public static double GetAppearOffset(DependencyObject d) => (double)d.GetValue(AppearOffsetProperty);
    public static void SetAppearOffset(DependencyObject d, double v) => d.SetValue(AppearOffsetProperty, v);

    private static bool IsLive(UIElement el) => Enabled && el is FrameworkElement { IsLoaded: true } && el.IsVisible;
}
