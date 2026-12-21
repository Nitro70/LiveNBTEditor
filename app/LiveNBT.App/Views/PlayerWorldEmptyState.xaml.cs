using System.Windows;
using System.Windows.Controls;
using LiveNBT.App.Shell;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>The shared empty state of the Player and World pages, with the same Attach action as the tree editor.</summary>
public partial class PlayerWorldEmptyState : UserControl
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(PlayerWorldEmptyState), new PropertyMetadata("\uE77B"));

    /// <summary>Icon shown for notices other than "not connected" (the page's own icon).</summary>
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    /// <summary>The shell's view model, for the Attach button. Set by the page.</summary>
    public MainViewModel? Main { get; set; }

    public PlayerWorldEmptyState() => InitializeComponent();

    private async void OnAttach(object sender, RoutedEventArgs e)
    {
        if (Main is { } m) await ShellActivity.Run(m.ShellAttachAsync);
    }

    private void OnConnection(object sender, RoutedEventArgs e) => ShellPages.Navigate("connection");
}
