using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LiveNBT.App.Services;

namespace LiveNBT.App.Shell;

/// <summary>
/// The command palette overlay. The host supplies the commands each time it opens (so availability
/// is always current); typing ranks them with <see cref="FuzzyMatcher"/>. With an empty query it
/// shows Recent, then Pages, then Actions. Keyboard: Up/Down/PageUp/PageDown/Home/End, Enter, Esc.
/// </summary>
public partial class CommandPalette : UserControl
{
    /// <summary>One list row: a section header or a command.</summary>
    public sealed class Row
    {
        public ShellCommand? Command { get; init; }
        public string Header { get; init; } = "";
        public bool IsRow => Command is not null;
        public Visibility RowVisibility => IsRow ? Visibility.Visible : Visibility.Collapsed;
        public HighlightedText Title { get; init; } = new("", []);
        public string Glyph => Command?.Glyph ?? "";
        public string? Detail => Command?.Detail;
        public Visibility DetailVisibility => string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;
        public string Kind { get; init; } = "";
        public string? Keys => Command?.Keys;
        public Visibility KeysVisibility => string.IsNullOrEmpty(Keys) ? Visibility.Collapsed : Visibility.Visible;
    }

    private Func<IReadOnlyList<ShellCommand>> _source = () => [];
    private IReadOnlyList<ShellCommand> _commands = [];
    private IInputElement? _restoreFocus;
    private ListBoxItem? _pressed;

    public CommandPalette() => InitializeComponent();

    private bool _closing;

    /// <summary>True while open (false as soon as a close starts, even mid fade-out).</summary>
    public bool IsOpen => Visibility == Visibility.Visible && !_closing;

    /// <summary>Raised after a command ran (the host records it as recent).</summary>
    public event Action<ShellCommand>? Ran;

    public void SetSource(Func<IReadOnlyList<ShellCommand>> source) => _source = source;

    private int _generation;

    public void Open(string query = "")
    {
        _generation++;
        bool wasOpen = IsOpen;
        _closing = false;
        if (!wasOpen) _restoreFocus = Keyboard.FocusedElement;
        _commands = _source().Where(c => c.CanRun()).ToList();
        Query.Text = query;
        Query.CaretIndex = query.Length;
        Rebuild();
        if (!wasOpen)
        {
            Visibility = Visibility.Visible;
            Motion.FadeIn(Scrim, Motion.FastMs);
            var s = Motion.TransformOf<ScaleTransform>(Card, center: true);
            if (Motion.Enabled)
            {
                Motion.To(s, ScaleTransform.ScaleXProperty, 1, Motion.NormalMs, from: 0.97);
                Motion.To(s, ScaleTransform.ScaleYProperty, 1, Motion.NormalMs, from: 0.97);
            }
            Motion.FadeIn(Card, Motion.NormalMs, offsetY: -10);
        }
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => { Query.Focus(); Keyboard.Focus(Query); });
    }

    public void Close(bool restoreFocus = true)
    {
        if (!IsOpen) return;
        IInputElement? back = restoreFocus ? _restoreFocus : null;
        _closing = true;
        int generation = ++_generation;
        Motion.FadeOut(Scrim, Motion.FastMs);
        Motion.FadeOut(Card, Motion.FastMs, offsetY: -6, done: () =>
        {
            if (generation != _generation) return;   // reopened while fading out
            Visibility = Visibility.Collapsed;
            _closing = false;
            Motion.Snap(Scrim, OpacityProperty, 1);
            Motion.Snap(Card, OpacityProperty, 1);
        });
        if (back is UIElement { IsVisible: true } el) el.Focus();
    }

    private void Rebuild()
    {
        string q = Query.Text.Trim();
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var rows = new List<Row>();
        if (q.Length == 0)
        {
            var (recent, rest) = CommandHistory.Split(_commands, AppPreferences.Current.RecentCommands);
            AddSection(rows, "RECENT", recent);
            AddSection(rows, "PAGES", rest.Where(c => c.Section == "Pages"));
            AddSection(rows, "ACTIONS", rest.Where(c => c.Section != "Pages"));
        }
        else
        {
            var ranked = FuzzyMatcher.Rank(q, _commands, c => c.Title, c => c.Keywords);
            foreach (var r in ranked.Take(40))
                rows.Add(new Row
                {
                    Command = r.Item,
                    Title = new HighlightedText(r.Item.Title, r.Highlight),
                    Kind = r.Item.Section == "Pages" ? "Page" : r.Item.Section,
                });
        }
        List.ItemsSource = rows;
        NoResults.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        List.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SelectIndex(rows.FindIndex(r => r.IsRow), +1);
        List.ScrollIntoView(rows.FirstOrDefault());
    }

    private static void AddSection(List<Row> rows, string header, IEnumerable<ShellCommand> commands)
    {
        var list = commands.ToList();
        if (list.Count == 0) return;
        rows.Add(new Row { Header = header });
        foreach (var c in list)
            rows.Add(new Row { Command = c, Title = new HighlightedText(c.Title, []), Kind = c.Section == "Pages" ? "" : c.Section });
    }

    private List<Row> Rows => List.ItemsSource as List<Row> ?? [];

    /// <summary>Select the row at <paramref name="index"/>, skipping headers in direction <paramref name="dir"/>.</summary>
    private void SelectIndex(int index, int dir)
    {
        var rows = Rows;
        if (rows.Count == 0 || index < 0) { List.SelectedIndex = -1; return; }
        index = Math.Clamp(index, 0, rows.Count - 1);
        while (index >= 0 && index < rows.Count && !rows[index].IsRow) index += dir;
        if (index < 0 || index >= rows.Count)
        {
            // ran off the end over headers: search back the other way
            index = Math.Clamp(index, 0, rows.Count - 1);
            while (index >= 0 && index < rows.Count && !rows[index].IsRow) index -= dir;
        }
        if (index < 0 || index >= rows.Count) return;
        List.SelectedIndex = index;
        // keep a section header visible above the first row
        List.ScrollIntoView(index > 0 && !rows[index - 1].IsRow ? rows[index - 1] : rows[index]);
        List.ScrollIntoView(rows[index]);
    }

    private void Move(int delta)
    {
        var rows = Rows;
        int count = rows.Count(r => r.IsRow);
        if (count == 0) return;
        int i = List.SelectedIndex;
        int next = i + delta;
        // wrap around at the ends, like VS Code
        if (next >= rows.Count) next = rows.FindIndex(r => r.IsRow);
        else if (next < 0) next = rows.FindLastIndex(r => r.IsRow);
        SelectIndex(next, Math.Sign(delta) == 0 ? 1 : Math.Sign(delta));
    }

    private void RunSelected()
    {
        if (List.SelectedItem is not Row { Command: { } cmd }) return;
        Close(restoreFocus: true);
        Ran?.Invoke(cmd);
        try { cmd.Run(); }
        catch (Exception ex) { Notify.Show($"{cmd.Title} failed: {ex.Message}", NotifyKind.Error); }
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e) => Rebuild();

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down: Move(+1); e.Handled = true; break;
            case Key.Up: Move(-1); e.Handled = true; break;
            case Key.PageDown: Move(+8); e.Handled = true; break;
            case Key.PageUp: Move(-8); e.Handled = true; break;
            case Key.Tab: Move(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : +1); e.Handled = true; break;
            case Key.Enter: RunSelected(); e.Handled = true; break;
            case Key.Escape:
                // first Esc clears a query, the second closes (Raycast); an empty query closes at once
                if (Query.Text.Length > 0) Query.Clear();
                else Close();
                e.Handled = true;
                break;
        }
    }

    private void OnScrimDown(object sender, MouseButtonEventArgs e)
    {
        Close();
        e.Handled = true;
    }

    // rows are not focusable (typing stays in the box), so clicks are handled here: see
    // "WPF ListBoxItem ignores a click when it cannot take focus"
    private ListBoxItem? ItemUnder(object source)
    {
        DependencyObject? d = source as DependencyObject;
        while (d is not null and not ListBox)
        {
            if (d is ListBoxItem item) return item;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void OnListMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pressed = ItemUnder(e.OriginalSource);
        if (_pressed?.DataContext is Row { IsRow: true } row)
        {
            List.SelectedItem = row;
            e.Handled = true;
        }
    }

    private void OnListMouseUp(object sender, MouseButtonEventArgs e)
    {
        ListBoxItem? item = ItemUnder(e.OriginalSource);
        if (item is not null && item == _pressed && item.DataContext is Row { IsRow: true })
        {
            e.Handled = true;
            RunSelected();
        }
        _pressed = null;
    }
}
