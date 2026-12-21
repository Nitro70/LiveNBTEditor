using System.Windows;
using LiveNBT.App.Shell;

namespace LiveNBT.App;

/// <summary>A themed yes/no question with an optional "Don't ask again this session" box.</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string header, string body, string confirmText = "Delete", bool offerDontAsk = true)
    {
        InitializeComponent();
        WindowTheming.UseDarkTitleBar(this);
        HeaderText.Text = header;
        BodyText.Text = body;
        BodyText.Visibility = body.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ConfirmButton.Content = confirmText;
        DontAskBox.Visibility = offerDontAsk ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => ConfirmButton.Focus();
    }

    /// <summary>The user ticked "Don't ask again this session".</summary>
    public bool DontAskAgain => DontAskBox.IsChecked == true;

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
