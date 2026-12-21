using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace LiveNBT.App.Shell;

/// <summary>
/// Tooltips that show the shortcut as a keycap: <c>shell:Tip.Text="Undo" shell:Tip.Keys="Ctrl+Z"</c>,
/// optional <c>shell:Tip.Detail</c> for a second, quieter line.
/// </summary>
public static class Tip
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Tip), new PropertyMetadata(null, OnChanged));
    public static string? GetText(DependencyObject d) => (string?)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, string? v) => d.SetValue(TextProperty, v);

    public static readonly DependencyProperty KeysProperty = DependencyProperty.RegisterAttached(
        "Keys", typeof(string), typeof(Tip), new PropertyMetadata(null, OnChanged));
    public static string? GetKeys(DependencyObject d) => (string?)d.GetValue(KeysProperty);
    public static void SetKeys(DependencyObject d, string? v) => d.SetValue(KeysProperty, v);

    public static readonly DependencyProperty DetailProperty = DependencyProperty.RegisterAttached(
        "Detail", typeof(string), typeof(Tip), new PropertyMetadata(null, OnChanged));
    public static string? GetDetail(DependencyObject d) => (string?)d.GetValue(DetailProperty);
    public static void SetDetail(DependencyObject d, string? v) => d.SetValue(DetailProperty, v);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement fe) fe.ToolTip = Build(GetText(d), GetKeys(d), GetDetail(d));
    }

    /// <summary>The tooltip content: text, keycap(s) on the right, optional detail line.</summary>
    public static object? Build(string? text, string? keys, string? detail)
    {
        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(keys)) return null;
        var top = new StackPanel { Orientation = Orientation.Horizontal };
        if (!string.IsNullOrEmpty(text))
            top.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = Res("TextPrimaryBrush") });
        if (!string.IsNullOrEmpty(keys))
            top.Children.Add(new Border
            {
                Style = Application.Current?.TryFindResource("Keycap") as Style,
                Margin = new Thickness(string.IsNullOrEmpty(text) ? 0 : 10, 0, 0, 0),
                Child = new TextBlock { Text = keys, Style = Application.Current?.TryFindResource("KeycapText") as Style },
            });
        if (string.IsNullOrEmpty(detail)) return top;
        var stack = new StackPanel { MaxWidth = 320 };
        stack.Children.Add(top);
        stack.Children.Add(new TextBlock
        {
            Text = detail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0),
            Foreground = Res("TextSecondaryBrush"),
        });
        return stack;
    }

    private static Brush? Res(string key) => Application.Current?.TryFindResource(key) as Brush;
}

/// <summary>Renders a title with fuzzy-matched characters emphasised (command palette rows).</summary>
public static class Highlight
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(HighlightedText), typeof(Highlight), new PropertyMetadata(null, OnSource));
    public static HighlightedText? GetSource(DependencyObject d) => (HighlightedText?)d.GetValue(SourceProperty);
    public static void SetSource(DependencyObject d, HighlightedText? v) => d.SetValue(SourceProperty, v);

    private static void OnSource(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Inlines.Clear();
        if (e.NewValue is not HighlightedText h) return;
        var marks = new HashSet<int>(h.Indices);
        int i = 0;
        while (i < h.Text.Length)
        {
            bool on = marks.Contains(i);
            int j = i;
            while (j < h.Text.Length && marks.Contains(j) == on) j++;
            var run = new Run(h.Text[i..j]);
            if (on)
            {
                run.FontWeight = FontWeights.Bold;
                run.Foreground = Application.Current?.TryFindResource("AccentTextBrush") as Brush;
            }
            tb.Inlines.Add(run);
            i = j;
        }
    }
}

public sealed record HighlightedText(string Text, IReadOnlyList<int> Indices);

/// <summary>Inherited flag set on the sidebar when it is collapsed to icons; nav item templates hide their labels.</summary>
public static class ShellNav
{
    public static readonly DependencyProperty CompactProperty = DependencyProperty.RegisterAttached(
        "Compact", typeof(bool), typeof(ShellNav),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetCompact(DependencyObject d) => (bool)d.GetValue(CompactProperty);
    public static void SetCompact(DependencyObject d, bool v) => d.SetValue(CompactProperty, v);
}

/// <summary>
/// Page hosting options. By default the shell puts a page in a vertical ScrollViewer with standard
/// margins. A page that manages its own scrolling and wants the whole content area (the tree
/// editor, the inventory grid) sets <c>shell:ShellPage.FillsViewport="True"</c> on its root.
/// </summary>
public static class ShellPage
{
    public static readonly DependencyProperty FillsViewportProperty = DependencyProperty.RegisterAttached(
        "FillsViewport", typeof(bool), typeof(ShellPage), new PropertyMetadata(false));
    public static bool GetFillsViewport(DependencyObject d) => (bool)d.GetValue(FillsViewportProperty);
    public static void SetFillsViewport(DependencyObject d, bool v) => d.SetValue(FillsViewportProperty, v);
}

/// <summary>
/// A Windows 11 Settings style card: icon, header, description on the left, the control on the
/// right (Content). Styled in Themes/Shell.xaml.
/// </summary>
public class SettingsCard : ContentControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(string), typeof(SettingsCard), new PropertyMetadata(""));
    public string Header { get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(object), typeof(SettingsCard), new PropertyMetadata(null));
    public object? Description { get => GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(SettingsCard), new PropertyMetadata(""));
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
}

/// <summary>Root id converters for templates: <c>{Binding Converter={x:Static shell:RootConverters.Label}}</c>.</summary>
public static class RootConverters
{
    public static readonly IValueConverter Label = new Fn(v => RootNames.Label(v as string));
    public static readonly IValueConverter Kind = new Fn(v => RootNames.Kind(v as string));
    public static readonly IValueConverter Glyph = new Fn(v => RootNames.Glyph(v as string));

    private sealed class Fn(Func<object?, object?> f) : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => f(value);
        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
