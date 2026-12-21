using System.Windows;

namespace LiveNBT.App.Shell;

/// <summary>
/// Counts long-running operations (connect, attach, load) so the shell can show its thin progress
/// strip. Wrap work in <see cref="Run"/>; nesting is fine. Must be used from the UI thread.
/// </summary>
public static class ShellActivity
{
    private static int _count;

    public static bool IsBusy => _count > 0;

    public static event Action? Changed;

    public static async Task Run(Func<Task> work)
    {
        _count++;
        Changed?.Invoke();
        try { await work(); }
        finally
        {
            _count = Math.Max(0, _count - 1);
            Changed?.Invoke();
        }
    }
}
