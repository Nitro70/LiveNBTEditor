using System.Windows;
using System.Windows.Input;

namespace LiveNBT.App;

/// <summary>The help reference in its own modeless window (Help page, "Open in a window"), so the
/// user can read it while editing. The content is <see cref="Views.HelpContent"/>.</summary>
public partial class HelpWindow : Window
{
    public HelpWindow()
    {
        InitializeComponent();
        WindowTheming.UseDarkTitleBar(this);
        // tall by default, but never taller than the screen it opens on
        double maxHeight = SystemParameters.WorkArea.Height - 40;
        if (Height > maxHeight) Height = Math.Max(MinHeight, maxHeight);
        // focus the scroller so PgUp/PgDn/Home/End/arrows scroll right away
        Loaded += (_, _) => Scroller.Focus();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
