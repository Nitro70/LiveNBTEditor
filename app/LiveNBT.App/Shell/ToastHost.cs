using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using LiveNBT.App.Services;

namespace LiveNBT.App.Shell;

/// <summary>
/// Renders <see cref="Notify"/> toasts stacked at the bottom right: slide and fade in, auto-dismiss
/// with a shrinking time bar, hover pauses, click dismisses, a repeat of the same message bumps
/// a counter instead of stacking. <see cref="Notify.Raised"/> may fire on any thread.
/// </summary>
public sealed class ToastHost : StackPanel
{
    public const int MaxVisible = 4;

    public ToastHost()
    {
        VerticalAlignment = VerticalAlignment.Bottom;
        HorizontalAlignment = HorizontalAlignment.Right;
        Width = 360;
        Margin = new Thickness(0, 0, 18, 18);
    }

    public void Attach()
    {
        Notify.Raised += OnRaised;
        Notify.RaisedWithAction += OnRaisedWithAction;
    }

    public void Detach()
    {
        Notify.Raised -= OnRaised;
        Notify.RaisedWithAction -= OnRaisedWithAction;
    }

    private void OnRaised(string message, NotifyKind kind)
    {
        if (Dispatcher.CheckAccess()) Show(message, kind);
        else Dispatcher.BeginInvoke(() => Show(message, kind));
    }

    private void OnRaisedWithAction(string message, NotifyKind kind, string actionText, Action action)
    {
        if (Dispatcher.CheckAccess()) Show(message, kind, actionText, action);
        else Dispatcher.BeginInvoke(() => Show(message, kind, actionText, action));
    }

    public void Show(string message, NotifyKind kind) => Show(message, kind, null, null);

    /// <summary>Show a toast; with <paramref name="actionText"/> it carries one button that runs
    /// <paramref name="action"/> and dismisses the toast.</summary>
    public void Show(string message, NotifyKind kind, string? actionText, Action? action)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        foreach (Toast existing in Children.OfType<Toast>())
            if (!existing.Leaving && existing.Message == message && existing.Kind == kind)
            {
                existing.Repeat();
                return;
            }
        var toast = new Toast(this, message, kind, actionText, action);
        Children.Add(toast);
        var live = Children.OfType<Toast>().Where(t => !t.Leaving).ToList();
        for (int i = 0; i < live.Count - MaxVisible; i++) live[i].Dismiss();
    }

    /// <summary>Dismiss every toast (Esc when nothing else is open).</summary>
    public bool DismissAll()
    {
        var live = Children.OfType<Toast>().Where(t => !t.Leaving).ToList();
        foreach (var t in live) t.Dismiss();
        return live.Count > 0;
    }

    public static TimeSpan LifetimeFor(string message, NotifyKind kind)
    {
        double baseMs = kind switch
        {
            NotifyKind.Error => 8000,
            NotifyKind.Warning => 5500,
            _ => 3500,
        };
        return TimeSpan.FromMilliseconds(baseMs + Math.Min(4000, message.Length * 30));
    }

    private sealed class Toast : Border
    {
        private readonly ToastHost _host;
        private readonly DispatcherTimer _timer = new();
        private readonly Stopwatch _clock = new();
        private readonly ScaleTransform _bar = new(1, 1);
        private readonly Border _barEl;
        private readonly TextBlock _countText;
        private readonly TextBlock _close;
        private TimeSpan _lifetime;
        private TimeSpan _remaining;
        private int _count = 1;

        public string Message { get; }
        public NotifyKind Kind { get; }
        public bool Leaving { get; private set; }

        public Toast(ToastHost host, string message, NotifyKind kind, string? actionText = null, Action? action = null)
        {
            _host = host;
            Message = message;
            Kind = kind;
            _lifetime = _remaining = LifetimeFor(message, kind) + (action is null ? TimeSpan.Zero : TimeSpan.FromSeconds(3));

            Brush tint = Res(kind switch
            {
                NotifyKind.Success => "AccentBrush",
                NotifyKind.Info => "AccentTextBrush",
                NotifyKind.Warning => "TextSecondaryBrush",
                _ => "TextPrimaryBrush",
            });
            string glyph = kind switch
            {
                NotifyKind.Success => "\uE73E",
                NotifyKind.Warning => "\uE7BA",
                NotifyKind.Error => "\uE783",
                _ => "\uE946",
            };

            // The toast itself stays transparent: the shadow is a separate layer behind the content,
            // because an Effect on the content would render its text through a bitmap and blur it.
            Brush face = Res(kind == NotifyKind.Error ? "Bg3Brush" : "Bg2Brush");
            Background = Brushes.Transparent;
            Margin = new Thickness(0, 8, 0, 0);
            Cursor = Cursors.Hand;
            ClipToBounds = false;
            ToolTip = null;
            AutomationPropertiesHelper(this, message);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var stripe = new Border { Background = tint, CornerRadius = new CornerRadius(7, 0, 0, 7) };
            Grid.SetRowSpan(stripe, 2);
            grid.Children.Add(stripe);

            var icon = new TextBlock
            {
                Text = glyph, FontSize = 16, Foreground = tint, Margin = new Thickness(12, 11, 10, 11),
                FontFamily = (FontFamily)Application.Current.FindResource("IconFont"),
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);

            var text = new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap, Foreground = Res("TextPrimaryBrush"),
                Margin = new Thickness(0, 11, 6, 11), MaxHeight = 140, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(text, 2);
            grid.Children.Add(text);

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 9, 10, 0) };
            if (actionText is not null && action is not null)
            {
                var button = new Button
                {
                    Content = actionText, Padding = new Thickness(9, 2, 9, 3), Margin = new Thickness(0, -2, 8, 0),
                    FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Arrow,
                };
                if (Application.Current.TryFindResource("AccentButton") is Style accent) button.Style = accent;
                button.Click += (_, e) =>
                {
                    e.Handled = true;
                    try { action(); }
                    finally { Dismiss(); }
                };
                right.Children.Add(button);
            }
            _countText = new TextBlock
            {
                FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Res("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed,
            };
            _close = new TextBlock
            {
                Text = "\uE711", FontSize = 10, Foreground = Res("TextSecondaryBrush"), Opacity = 0.35,
                FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0),
            };
            right.Children.Add(_countText);
            right.Children.Add(_close);
            Grid.SetColumn(right, 3);
            grid.Children.Add(right);

            _barEl = new Border
            {
                Height = 2, Background = tint, Opacity = 0.55, Margin = new Thickness(0, 0, 8, 1),
                RenderTransform = _bar, RenderTransformOrigin = new Point(0, 0.5), CornerRadius = new CornerRadius(1),
            };
            Grid.SetRow(_barEl, 1);
            Grid.SetColumn(_barEl, 1);
            Grid.SetColumnSpan(_barEl, 3);
            grid.Children.Add(_barEl);
            var shadow = new Border
            {
                Background = face, CornerRadius = new CornerRadius(8), IsHitTestVisible = false,
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Direction = 270, Opacity = 0.45, Color = Colors.Black },
            };
            var surface = new Border
            {
                Background = face, BorderBrush = Res("BorderBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Child = grid,
            };
            var layers = new Grid();
            layers.Children.Add(shadow);
            layers.Children.Add(surface);
            Child = layers;

            _timer.Tick += (_, _) => Dismiss();
            MouseEnter += (_, _) => { Pause(); Motion.To(_close, OpacityProperty, 1, Motion.FastMs); };
            MouseLeave += (_, _) => { Resume(); Motion.To(_close, OpacityProperty, 0.35, Motion.FastMs); };
            MouseLeftButtonUp += (_, e) => { e.Handled = true; Dismiss(); };

            Loaded += (_, _) =>
            {
                Motion.FadeIn(this, Motion.SlowMs, offsetX: 48);
                Start();
            };
        }

        private static void AutomationPropertiesHelper(DependencyObject d, string message) =>
            System.Windows.Automation.AutomationProperties.SetName(d, message);

        private void Start()
        {
            _clock.Restart();
            _timer.Interval = _remaining;
            _timer.Start();
            if (Motion.Enabled)
            {
                _barEl.Visibility = Visibility.Visible;
                var anim = new DoubleAnimation(0, _remaining) { From = _remaining.TotalMilliseconds / _lifetime.TotalMilliseconds };
                _bar.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            }
            else _barEl.Visibility = Visibility.Collapsed;   // no movement at all under Reduce motion
        }

        private void Pause()
        {
            if (Leaving || !_timer.IsEnabled) return;
            _timer.Stop();
            _remaining -= _clock.Elapsed;
            if (_remaining < TimeSpan.FromMilliseconds(1200)) _remaining = TimeSpan.FromMilliseconds(1200);
            double now = _bar.ScaleX;
            _bar.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _bar.ScaleX = now;
        }

        private void Resume()
        {
            if (Leaving) return;
            Start();
        }

        public void Repeat()
        {
            _count++;
            _countText.Text = "×" + _count;
            _countText.Visibility = Visibility.Visible;
            _timer.Stop();
            _lifetime = _remaining = LifetimeFor(Message, Kind);
            if (!IsMouseOver) Start();
            // a small bump so the user sees it was said again
            var s = Motion.TransformOf<ScaleTransform>(this, center: true);
            if (Motion.Enabled)
            {
                Motion.To(s, ScaleTransform.ScaleXProperty, 1, Motion.SlowMs, from: 1.04);
                Motion.To(s, ScaleTransform.ScaleYProperty, 1, Motion.SlowMs, from: 1.04);
            }
        }

        public void Dismiss()
        {
            if (Leaving) return;
            Leaving = true;
            _timer.Stop();
            IsHitTestVisible = false;
            if (!Motion.Enabled) { _host.Children.Remove(this); return; }
            Motion.FadeOut(this, Motion.NormalMs, offsetX: 48, done: () =>
            {
                // then close the gap smoothly
                double h = ActualHeight;
                Motion.To(this, MaxHeightProperty, 0, Motion.FastMs, from: h, done: () => _host.Children.Remove(this));
                var m = Margin;
                var shrink = new ThicknessAnimation(m, new Thickness(m.Left, 0, m.Right, 0), TimeSpan.FromMilliseconds(Motion.FastMs));
                BeginAnimation(MarginProperty, shrink);
            });
        }

        private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
    }
}
