using System.Windows;
using System.Windows.Controls;

namespace LiveNBT.App.Views;

/// <summary>Help as a shell page (F1). "Open in a window" pops out the same content.</summary>
public partial class HelpPage : UserControl
{
    private HelpWindow? _window;

    public HelpPage() => InitializeComponent();

    private void OnPopOut(object sender, RoutedEventArgs e)
    {
        if (_window is { IsLoaded: true })
        {
            _window.Activate();
            return;
        }
        _window = new HelpWindow { Owner = Window.GetWindow(this) };
        _window.Show();
    }
}
