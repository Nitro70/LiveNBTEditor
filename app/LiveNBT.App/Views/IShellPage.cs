namespace LiveNBT.App.Views;

/// <summary>
/// Optional interface for pages hosted by the shell. The shell calls these as the user navigates,
/// so a page can start or stop its live refresh only while it is visible.
/// </summary>
public interface IShellPage
{
    /// <summary>Called each time the page becomes the visible page.</summary>
    Task OnNavigatedToAsync();

    /// <summary>Called when the user navigates away from the page.</summary>
    void OnNavigatedFrom();
}
