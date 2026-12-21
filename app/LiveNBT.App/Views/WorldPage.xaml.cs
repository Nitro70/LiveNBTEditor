using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LiveNBT.App.GameData;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>The World page: time, weather, difficulty, game rules, border and spawn. See <see cref="WorldSettingsViewModel"/>.</summary>
public partial class WorldPage : UserControl, IShellPage
{
    private readonly WorldSettingsViewModel _vm;
    private readonly LivePagePoller _poller;

    public WorldPage(MainViewModel main)
    {
        InitializeComponent();
        _vm = new WorldSettingsViewModel(main, PlayerWorldPrefs.Current);
        _vm.Message += (text, kind) => Notify.Show(text, kind);
        DataContext = _vm;
        EmptyState.Main = main;
        _poller = new LivePagePoller(this, main, _vm, roots => _vm.SetRoots(roots));
        SizeChanged += (_, _) => LivePagePoller.Reflow(Columns, LeftColumn, RightColumn, ActualWidth);
        Dial.TimePicked += async t => await _vm.DayTimeField.SetAndApplyAsync(t.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public WorldSettingsViewModel ViewModel => _vm;

    public Task OnNavigatedToAsync() => _poller.StartAsync();
    public void OnNavigatedFrom() => _poller.Stop();

    private async void OnPreset(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TimePreset p) await _vm.SetPresetAsync(p);
    }

    private async void OnNudge(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string s && int.TryParse(s, out int h)) await _vm.NudgeHoursAsync(h);
    }

    private async void OnBorderPreset(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BorderPreset p) await _vm.SetBorderPresetAsync(p);
    }

    private async void OnResetRule(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GameRuleRowViewModel r) await r.ResetAsync();
    }

    private async void OnResetAllRules(object sender, RoutedEventArgs e) => await _vm.ResetAllRulesAsync();
    private async void OnCenterBorder(object sender, RoutedEventArgs e) => await _vm.CenterBorderOnPlayerAsync();
    private async void OnSpawnHere(object sender, RoutedEventArgs e) => await _vm.SpawnAtPlayerAsync();

    private async void OnLockToggle(object sender, RoutedEventArgs e)
    {
        if (_vm.DifficultyLocked) await _vm.SetLockedAsync(false);
        else _vm.RequestLock();
    }

    private async void OnConfirmLock(object sender, RoutedEventArgs e) => await _vm.SetLockedAsync(true);
    private void OnCancelLock(object sender, RoutedEventArgs e) => _vm.CancelLock();

    private void OnRuleSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(_vm.RuleSearch)) { _vm.RuleSearch = ""; e.Handled = true; }
    }

    private void OnOpenEditor(object sender, RoutedEventArgs e) => ShellPages.OpenInEditor(_vm.Root);
}
