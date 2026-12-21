using System.Windows.Controls;

namespace LiveNBT.App.Views;

/// <summary>The attach steps (find, load, wait for a world, connect) with a state mark per step.
/// Set DataContext to <c>MainViewModel.Attach</c>.</summary>
public partial class AttachProgressView : UserControl
{
    public AttachProgressView() => InitializeComponent();
}
