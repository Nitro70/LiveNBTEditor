using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Shell;

/// <summary>
/// Drives a connection status dot: grey when idle, a soft breathing pulse while attaching,
/// connecting or reconnecting, steady accent when connected, with one ripple from the optional
/// ring at the moment a connection is made.
/// </summary>
public sealed class StatusDot
{
    private readonly Shape _dot;
    private readonly UIElement? _ring;
    private ConnectionPhase? _shown;

    public StatusDot(Shape dot, UIElement? ring = null)
    {
        _dot = dot;
        _ring = ring;
        Motion.EnabledChanged += () => { var p = _shown; _shown = null; if (p is { } ph) Show(ph); };
    }

    public void Show(ConnectionPhase phase)
    {
        if (_shown == phase) return;
        ConnectionPhase? before = _shown;
        _shown = phase;
        Brush accent = (Brush)Application.Current.FindResource("AccentBrush");
        Brush idle = (Brush)Application.Current.FindResource("StatusIdleBrush");
        Brush busy = (Brush)Application.Current.FindResource("AccentTextBrush");
        switch (phase)
        {
            case ConnectionPhase.Connected:
                _dot.Fill = accent;
                Motion.StopPulse(_dot);
                if (_ring is not null && before is not null and not ConnectionPhase.Connected) Motion.Ripple(_ring);
                break;
            case ConnectionPhase.Disconnected:
                _dot.Fill = idle;
                Motion.StopPulse(_dot);
                break;
            case ConnectionPhase.AuthFailed:
                // needs attention: bright and steady (the palette has no warning colour by design)
                _dot.Fill = (Brush)Application.Current.FindResource("TextPrimaryBrush");
                Motion.StopPulse(_dot);
                break;
            case ConnectionPhase.Waiting:
            case ConnectionPhase.WaitingForWorld:
                // calm, slow breathing: nothing is wrong, the game is just not up yet
                _dot.Fill = (Brush)Application.Current.FindResource("TextSecondaryBrush");
                Motion.Pulse(_dot, low: 0.35, high: 1, periodMs: 2200, scaleTo: 0.85);
                break;
            default:
                _dot.Fill = busy;
                Motion.Pulse(_dot, low: 0.3, high: 1, periodMs: 1100, scaleTo: 0.8);
                break;
        }
    }
}
