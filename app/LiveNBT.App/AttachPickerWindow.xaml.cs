using System.Windows;
using System.Windows.Input;
using LiveNBT.App.Services;

namespace LiveNBT.App;

/// <summary>
/// Asks which game to attach to when several Minecraft clients or local servers run. Shown only
/// then: with one game, attach goes straight ahead. The remembered folder is preselected.
/// </summary>
public partial class AttachPickerWindow : Window
{
    private readonly List<AttachPickerItem> _items;

    public AttachPickerWindow(AttachDecision decision, AttachMemory? memory = null, DateTime? now = null,
        Func<string, AgentEndpoint?>? readConfig = null)
    {
        InitializeComponent();
        WindowTheming.UseDarkTitleBar(this);
        _items = decision.Candidates.Select(g => new AttachPickerItem(g, decision.Candidates, memory, now, readConfig)).ToList();
        Games.ItemsSource = _items;
        Games.SelectedItem = _items.FirstOrDefault(i => ReferenceEquals(i.Game, decision.Preselect)) ?? _items.FirstOrDefault();
        Heading.Text = decision.Candidates.Count == 2 ? "Two Minecraft games are running" : $"{decision.Candidates.Count} Minecraft games are running";
        Loaded += (_, _) =>
        {
            if (Games.ItemContainerGenerator.ContainerFromItem(Games.SelectedItem) is UIElement row) row.Focus();
        };
    }

    public MinecraftInstance? Chosen { get; private set; }

    private void OnAttach(object sender, RoutedEventArgs e)
    {
        if (Games.SelectedItem is not AttachPickerItem item) return;
        Chosen = item.Game;
        DialogResult = true;
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Games.SelectedItem is AttachPickerItem) OnAttach(sender, e);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Games.SelectedItem is AttachPickerItem)
        {
            e.Handled = true;
            OnAttach(sender, e);
        }
    }

    /// <summary>Registers the picker as <see cref="AttachPicker.Show"/> so the attach flow can ask.</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Register()
    {
        AttachPicker.Show ??= decision =>
        {
            Application? app = Application.Current;
            if (app is null) return Task.FromResult(decision.Preselect);
            var w = new AttachPickerWindow(decision, new AttachMemory());
            if (app.MainWindow is { IsVisible: true } owner) w.Owner = owner;
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return Task.FromResult(w.ShowDialog() == true ? w.Chosen : null);
        };
    }
}
