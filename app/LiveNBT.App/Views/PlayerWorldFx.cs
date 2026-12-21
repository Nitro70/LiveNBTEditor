using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>
/// Attached behaviours shared by the Player and World pages: live text boxes (Enter applies, Esc
/// reverts, focus tracking so polls never overwrite typing), flashes when the game changes a value,
/// a tick when an edit lands, sliders that apply on release, and animated meters.
/// </summary>
public static class PwFx
{
    private static Color Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) is Color c ? c : fallback;

    private static Color AccentSoft => Res("AccentSoftCol", Color.FromRgb(0x2C, 0x4A, 0x6E));
    private static Color Bg2 => Res("Bg2", Color.FromRgb(0x2A, 0x31, 0x3A));

    // ===== live text box =====
    public static readonly DependencyProperty FieldProperty = DependencyProperty.RegisterAttached(
        "Field", typeof(LiveField), typeof(PwFx), new PropertyMetadata(null, OnFieldChanged));

    public static LiveField? GetField(DependencyObject d) => (LiveField?)d.GetValue(FieldProperty);
    public static void SetField(DependencyObject d, LiveField? v) => d.SetValue(FieldProperty, v);

    private static readonly DependencyProperty HookProperty = DependencyProperty.RegisterAttached(
        "Hook", typeof(Hook), typeof(PwFx), new PropertyMetadata(null));

    /// <summary>Holds the event subscriptions for one element so they can be undone when the item changes.</summary>
    private sealed class Hook(Action detach)
    {
        public void Detach() => detach();
    }

    private static void Replace(DependencyObject d, Hook? hook)
    {
        (d.GetValue(HookProperty) as Hook)?.Detach();
        d.SetValue(HookProperty, hook);
    }

    private static void OnFieldChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox tb) return;
        tb.GotKeyboardFocus -= OnBoxFocus;
        tb.LostKeyboardFocus -= OnBoxBlur;
        tb.PreviewKeyDown -= OnBoxKey;
        tb.GotKeyboardFocus += OnBoxFocus;
        tb.LostKeyboardFocus += OnBoxBlur;
        tb.PreviewKeyDown += OnBoxKey;

        if (e.NewValue is not LiveField f) { Replace(tb, null); return; }
        void Game() => FlashBackground(tb, AccentSoft, Bg2, 1.2);
        void Bad() => FlashBackground(tb, Color.FromRgb(0x4A, 0x52, 0x5E), Bg2, 0.9);
        f.GameChanged += Game;
        f.Failed += Bad;
        Replace(tb, new Hook(() => { f.GameChanged -= Game; f.Failed -= Bad; }));
    }

    private static void OnBoxFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var tb = (TextBox)sender;
        if (GetField(tb) is { } f) f.IsFocused = true;
        if (e.KeyboardDevice.IsKeyDown(Key.Tab)) tb.SelectAll();
    }

    private static void OnBoxBlur(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (GetField((TextBox)sender) is { } f) f.IsFocused = false;
    }

    private static async void OnBoxKey(object sender, KeyEventArgs e)
    {
        var tb = (TextBox)sender;
        if (GetField(tb) is not { } f) return;
        if (e.Key is Key.Up or Key.Down && f.IsNumeric)
        {
            // arrow keys nudge the number (Shift ten steps, Ctrl a tenth); Enter still applies, Esc reverts
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            var mods = Keyboard.Modifiers;
            if (f.Nudge(e.Key == Key.Up ? 1 : -1, mods.HasFlag(ModifierKeys.Shift), mods.HasFlag(ModifierKeys.Control)))
            {
                e.Handled = true;
                tb.CaretIndex = tb.Text.Length;
            }
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (await f.ApplyAsync()) tb.SelectAll();
        }
        else if (e.Key == Key.Escape)
        {
            if (!f.IsDirty && !f.HasError) return;   // let Esc bubble (close popups and so on)
            e.Handled = true;
            f.Revert();
            tb.SelectAll();
        }
    }

    private static void FlashBackground(Control c, Color from, Color to, double seconds)
    {
        if (!LiveNBT.App.Shell.Motion.Enabled) { c.ClearValue(Control.BackgroundProperty); return; }   // Reduce motion: no flashing
        var brush = new SolidColorBrush(from);
        c.Background = brush;
        var anim = new ColorAnimation(from, to, TimeSpan.FromSeconds(seconds)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }

    // ===== flash a container when the game changed something =====
    public static readonly DependencyProperty FlashProperty = DependencyProperty.RegisterAttached(
        "Flash", typeof(ILiveFeedback), typeof(PwFx), new PropertyMetadata(null, OnFlashChanged));

    public static ILiveFeedback? GetFlash(DependencyObject d) => (ILiveFeedback?)d.GetValue(FlashProperty);
    public static void SetFlash(DependencyObject d, ILiveFeedback? v) => d.SetValue(FlashProperty, v);

    private static readonly DependencyProperty FlashHookProperty = DependencyProperty.RegisterAttached(
        "FlashHook", typeof(Hook), typeof(PwFx), new PropertyMetadata(null));

    private static void OnFlashChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        (d.GetValue(FlashHookProperty) as Hook)?.Detach();
        d.SetValue(FlashHookProperty, null);
        if (d is not Border b || e.NewValue is not ILiveFeedback f) return;
        void Game()
        {
            if (!LiveNBT.App.Shell.Motion.Enabled) return;
            Color soft = AccentSoft;
            var brush = new SolidColorBrush(soft);
            b.Background = brush;
            brush.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(soft, Color.FromArgb(0, soft.R, soft.G, soft.B), TimeSpan.FromSeconds(1.4)));
        }
        f.GameChanged += Game;
        d.SetValue(FlashHookProperty, new Hook(() => f.GameChanged -= Game));
    }

    // ===== tick that fades in and out when an edit lands =====
    public static readonly DependencyProperty TickProperty = DependencyProperty.RegisterAttached(
        "Tick", typeof(ILiveFeedback), typeof(PwFx), new PropertyMetadata(null, OnTickChanged));

    public static ILiveFeedback? GetTick(DependencyObject d) => (ILiveFeedback?)d.GetValue(TickProperty);
    public static void SetTick(DependencyObject d, ILiveFeedback? v) => d.SetValue(TickProperty, v);

    private static readonly DependencyProperty TickHookProperty = DependencyProperty.RegisterAttached(
        "TickHook", typeof(Hook), typeof(PwFx), new PropertyMetadata(null));

    private static void OnTickChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        (d.GetValue(TickHookProperty) as Hook)?.Detach();
        d.SetValue(TickHookProperty, null);
        if (d is not UIElement el || e.NewValue is not ILiveFeedback f) return;
        el.Opacity = 0;
        void Applied()
        {
            // Reduce motion: the tick still shows (it is information), it just appears and goes without fading
            bool smooth = LiveNBT.App.Shell.Motion.Enabled;
            var a = new DoubleAnimationUsingKeyFrames();
            if (smooth) a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
            else a.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300))));
            a.KeyFrames.Add(smooth
                ? new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1800)))
                : new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1800))));
            el.BeginAnimation(UIElement.OpacityProperty, a);
        }
        f.Applied += Applied;
        d.SetValue(TickHookProperty, new Hook(() => f.Applied -= Applied));
    }

    // ===== slider that edits a LiveField and applies on release =====
    public static readonly DependencyProperty SliderFieldProperty = DependencyProperty.RegisterAttached(
        "SliderField", typeof(LiveField), typeof(PwFx), new PropertyMetadata(null, OnSliderFieldChanged));

    public static LiveField? GetSliderField(DependencyObject d) => (LiveField?)d.GetValue(SliderFieldProperty);
    public static void SetSliderField(DependencyObject d, LiveField? v) => d.SetValue(SliderFieldProperty, v);

    private static void OnSliderFieldChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider s) return;
        s.PreviewMouseLeftButtonDown -= OnSliderDown;
        s.PreviewMouseLeftButtonUp -= OnSliderUp;
        s.LostMouseCapture -= OnSliderCaptureLost;
        s.KeyUp -= OnSliderKeyUp;
        s.PreviewMouseLeftButtonDown += OnSliderDown;
        s.PreviewMouseLeftButtonUp += OnSliderUp;
        s.LostMouseCapture += OnSliderCaptureLost;
        s.KeyUp += OnSliderKeyUp;
    }

    private static void OnSliderDown(object sender, MouseButtonEventArgs e)
    {
        if (GetSliderField((Slider)sender) is { } f) f.IsFocused = true;
    }

    private static void OnSliderUp(object sender, MouseButtonEventArgs e) => _ = CommitSlider((Slider)sender);

    private static void OnSliderCaptureLost(object sender, MouseEventArgs e)
    {
        if (Mouse.LeftButton == MouseButtonState.Released) _ = CommitSlider((Slider)sender);
    }

    private static void OnSliderKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            _ = CommitSlider((Slider)sender);
    }

    private static async Task CommitSlider(Slider s)
    {
        if (GetSliderField(s) is not { } f) return;
        if (f.IsDirty) await f.ApplyAsync();
        f.IsFocused = false;
    }

    // ===== drag a label left or right to scrub its number (like a design tool) =====
    public static readonly DependencyProperty ScrubProperty = DependencyProperty.RegisterAttached(
        "Scrub", typeof(LiveField), typeof(PwFx), new PropertyMetadata(null, OnScrubChanged));

    public static LiveField? GetScrub(DependencyObject d) => (LiveField?)d.GetValue(ScrubProperty);
    public static void SetScrub(DependencyObject d, LiveField? v) => d.SetValue(ScrubProperty, v);

    /// <summary>Pixels of mouse travel per step while scrubbing.</summary>
    public const double ScrubPixelsPerStep = 6;

    private sealed class ScrubState
    {
        public double StartX, StartValue;
        public bool Moved;
    }

    private static readonly DependencyProperty ScrubStateProperty = DependencyProperty.RegisterAttached(
        "ScrubState", typeof(ScrubState), typeof(PwFx), new PropertyMetadata(null));

    private static void OnScrubChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el) return;
        el.MouseLeftButtonDown -= OnScrubDown;
        el.MouseMove -= OnScrubMove;
        el.MouseLeftButtonUp -= OnScrubUp;
        el.LostMouseCapture -= OnScrubLost;
        if (e.NewValue is not LiveField { IsNumeric: true }) { el.ClearValue(FrameworkElement.CursorProperty); return; }
        el.Cursor = Cursors.SizeWE;
        if (el is TextBlock tb && tb.Background is null) tb.Background = Brushes.Transparent;   // hit-test the whole label
        el.MouseLeftButtonDown += OnScrubDown;
        el.MouseMove += OnScrubMove;
        el.MouseLeftButtonUp += OnScrubUp;
        el.LostMouseCapture += OnScrubLost;
    }

    private static void OnScrubDown(object sender, MouseButtonEventArgs e)
    {
        var el = (FrameworkElement)sender;
        if (GetScrub(el) is not { IsEnabled: true, IsBusy: false } f || f.CurrentNumber() is not double start) return;
        el.SetValue(ScrubStateProperty, new ScrubState { StartX = e.GetPosition(el).X, StartValue = start });
        f.IsFocused = true;   // polls must not overwrite the value while it is being dragged
        el.CaptureMouse();
        e.Handled = true;
    }

    private static void OnScrubMove(object sender, MouseEventArgs e)
    {
        var el = (FrameworkElement)sender;
        if (el.GetValue(ScrubStateProperty) is not ScrubState st || GetScrub(el) is not { Number: { } n } f) return;
        double dx = e.GetPosition(el).X - st.StartX;
        if (!st.Moved && Math.Abs(dx) < 3) return;
        st.Moved = true;
        var mods = Keyboard.Modifiers;
        f.SetNumber(ScrubValue(st.StartValue, dx, n, mods.HasFlag(ModifierKeys.Shift), mods.HasFlag(ModifierKeys.Control)));
    }

    /// <summary>The value after dragging <paramref name="dx"/> pixels from <paramref name="start"/> (pure, for tests).</summary>
    public static double ScrubValue(double start, double dx, NumberSpec n, bool shift, bool ctrl) =>
        n.Clamp(start + Math.Truncate(dx / ScrubPixelsPerStep) * n.StepFor(shift, ctrl));

    private static void OnScrubUp(object sender, MouseButtonEventArgs e)
    {
        var el = (FrameworkElement)sender;
        if (el.IsMouseCaptured) el.ReleaseMouseCapture();   // LostMouseCapture commits
        e.Handled = true;
    }

    private static async void OnScrubLost(object sender, MouseEventArgs e)
    {
        var el = (FrameworkElement)sender;
        if (el.GetValue(ScrubStateProperty) is not ScrubState st) return;
        el.ClearValue(ScrubStateProperty);
        if (GetScrub(el) is not { } f) return;
        if (st.Moved && f.IsDirty) await f.ApplyAsync();
        f.IsFocused = false;
    }

    // ===== copy as command =====
    /// <summary>On a Button: clicking it drops the edit of this field and takes the game's value ("Use it").</summary>
    public static readonly DependencyProperty UseGameValueProperty = DependencyProperty.RegisterAttached(
        "UseGameValue", typeof(LiveField), typeof(PwFx), new PropertyMetadata(null, (d, e) =>
        {
            if (d is not ButtonBase b) return;
            b.Click -= OnUseGameValue;
            if (e.NewValue is LiveField) b.Click += OnUseGameValue;
        }));

    public static LiveField? GetUseGameValue(DependencyObject d) => (LiveField?)d.GetValue(UseGameValueProperty);
    public static void SetUseGameValue(DependencyObject d, LiveField? v) => d.SetValue(UseGameValueProperty, v);

    private static void OnUseGameValue(object sender, RoutedEventArgs e) => GetUseGameValue((DependencyObject)sender)?.UseGameValue();

    /// <summary>On a Button: clicking it copies this command text.</summary>
    public static readonly DependencyProperty CopiesProperty = DependencyProperty.RegisterAttached(
        "Copies", typeof(string), typeof(PwFx), new PropertyMetadata(null, (d, e) =>
        {
            if (d is not ButtonBase b) return;
            b.Click -= OnCopies;
            b.Click += OnCopies;
        }));

    public static string? GetCopies(DependencyObject d) => (string?)d.GetValue(CopiesProperty);
    public static void SetCopies(DependencyObject d, string? v) => d.SetValue(CopiesProperty, v);

    private static void OnCopies(object sender, RoutedEventArgs e) => CopyCommand(GetCopies((DependencyObject)sender));

    /// <summary>Puts a game command on the clipboard and says so in a toast.</summary>
    public static void CopyCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        try
        {
            Clipboard.SetText(command);
            string shown = command.Contains('\n') ? command.Replace("\n", "  and  ") : command;
            LiveNBT.App.Services.Notify.Show($"Copied {shown}", LiveNBT.App.Services.NotifyKind.Success);
        }
        catch (Exception ex)
        {
            LiveNBT.App.Services.Notify.Show($"Could not copy: {ex.Message}", LiveNBT.App.Services.NotifyKind.Error);
        }
    }

    // ===== meters that glide to new values =====
    public static readonly DependencyProperty AnimatedValueProperty = DependencyProperty.RegisterAttached(
        "AnimatedValue", typeof(double), typeof(PwFx), new PropertyMetadata(0.0, OnAnimatedValueChanged));

    public static double GetAnimatedValue(DependencyObject d) => (double)d.GetValue(AnimatedValueProperty);
    public static void SetAnimatedValue(DependencyObject d, double v) => d.SetValue(AnimatedValueProperty, v);

    private static void OnAnimatedValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RangeBase r) return;
        double to = Math.Clamp((double)e.NewValue, r.Minimum, r.Maximum);
        if (!r.IsLoaded || !LiveNBT.App.Shell.Motion.Enabled) { r.BeginAnimation(RangeBase.ValueProperty, null); r.Value = to; return; }
        r.BeginAnimation(RangeBase.ValueProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }
}

/// <summary>Collapses an element when the bound value is null, empty, false or zero (ConverterParameter "invert" flips it).</summary>
public sealed class PwVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool visible = value switch
        {
            null => false,
            bool b => b,
            string s => s.Length > 0,
            int i => i != 0,
            double dd => dd != 0,
            System.Collections.ICollection c => c.Count > 0,
            _ => true,
        };
        if (parameter as string == "invert") visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Inverts a bool (null counts as false).</summary>
public sealed class PwNotConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is bool b ? !b : value is null;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is bool b ? !b : Binding.DoNothing;
}

/// <summary>Multiplies a number by the parameter (percent bars).</summary>
public sealed class PwScaleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d && double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double k) ? d * k : value ?? 0.0;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>"minecraft:the_nether" shown as "The Nether".</summary>
public sealed class PwDimensionNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        LivePageViewModel.DimensionName(value as string);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
