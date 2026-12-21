using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>The Player page: friendly live editor for one online player. See <see cref="PlayerSettingsViewModel"/>.</summary>
public partial class PlayerPage : UserControl, IShellPage
{
    private readonly MainViewModel _main;
    private readonly PlayerSettingsViewModel _vm;
    private readonly LivePagePoller _poller;

    public PlayerPage(MainViewModel main)
    {
        InitializeComponent();
        _main = main;
        _vm = new PlayerSettingsViewModel(main, PlayerWorldPrefs.Current, () => main.EndpointText);
        _vm.Message += (text, kind) => Notify.Show(text, kind);
        DataContext = _vm;
        EmptyState.Main = main;
        _poller = new LivePagePoller(this, main, _vm, roots => _vm.SetRoots(roots));
        SizeChanged += (_, _) => LivePagePoller.Reflow(Columns, LeftColumn, RightColumn, ActualWidth);
    }

    public PlayerSettingsViewModel ViewModel => _vm;

    public Task OnNavigatedToAsync() => _poller.StartAsync();
    public void OnNavigatedFrom() => _poller.Stop();

    private async void OnHeal(object sender, RoutedEventArgs e) => await _vm.HealAsync();
    private async void OnFeed(object sender, RoutedEventArgs e) => await _vm.FeedAsync();
    private async void OnExtinguish(object sender, RoutedEventArgs e) => await _vm.ExtinguishAsync();
    private async void OnRefillAir(object sender, RoutedEventArgs e) => await _vm.RefillAirAsync();
    private async void OnClearEffects(object sender, RoutedEventArgs e) => await _vm.ClearEffectsAsync();
    private async void OnToSpawn(object sender, RoutedEventArgs e) => await _vm.TeleportToSpawnAsync();
    private async void OnTeleport(object sender, RoutedEventArgs e) => await _vm.TeleportAsync();
    private async void OnDefaultFly(object sender, RoutedEventArgs e) => await _vm.ResetFlySpeedAsync();
    private async void OnDefaultWalk(object sender, RoutedEventArgs e) => await _vm.ResetWalkSpeedAsync();
    private async void OnAddEffect(object sender, RoutedEventArgs e) => await _vm.AddEffectAsync();
    private async void OnSwitchBack(object sender, RoutedEventArgs e) => await _vm.SwitchBackAsync();
    private async void OnLastDeath(object sender, RoutedEventArgs e) => await _vm.GoToLastDeathAsync();
    private async void OnGoToPlayer(object sender, RoutedEventArgs e) => await _vm.GoToPlayerAsync();
    private void OnSaveSpot(object sender, RoutedEventArgs e) => _vm.SaveSpot();

    private void OnSpotNameKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        _vm.SaveSpot();
    }

    private async void OnGoToSpot(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SavedSpot s) await _vm.GoToSpotAsync(s);
    }

    private void OnCopySpot(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SavedSpot s) PwFx.CopyCommand(_vm.SpotCommand(s));
    }

    private void OnDeleteSpot(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SavedSpot s) _vm.DeleteSpot(s);
    }

    private async void OnAddEffectKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.Handled) return;
        e.Handled = true;
        await _vm.AddEffectAsync();
    }

    private async void OnRemoveEffect(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EffectRowViewModel row) await _vm.RemoveEffectAsync(row);
    }

    private async void OnAddLevels(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string s && int.TryParse(s, out int n))
            await _vm.XpLevelField.SetAndApplyAsync((_vm.XpLevel + n).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void OnCopyTp(object sender, RoutedEventArgs e) => PwFx.CopyCommand(_vm.TpCommand);

    private void OnOpenEditor(object sender, RoutedEventArgs e) => ShellPages.OpenInEditor(_vm.Root);

    private void OnOpenInventory(object sender, RoutedEventArgs e)
    {
        if (_main.Roots.Contains(_vm.Root)) _main.SelectedRoot = _vm.Root;
        ShellPages.Navigate("inventory");
    }
}

/// <summary>
/// Runs a page's live refresh only while the page is visible and the app is connected: polls every
/// second, mirrors the shell's connection state and root list into the view model, and stops when
/// the page is hidden. Shared by the Player and World pages.
/// </summary>
internal sealed class LivePagePoller
{
    private readonly FrameworkElement _page;
    private readonly MainViewModel _main;
    private readonly LivePageViewModel _vm;
    private readonly Action<IEnumerable<string>> _setRoots;
    private readonly DispatcherTimer _timer;
    private bool _wanted;

    public LivePagePoller(FrameworkElement page, MainViewModel main, LivePageViewModel vm, Action<IEnumerable<string>> setRoots)
    {
        _page = page;
        _main = main;
        _vm = vm;
        _setRoots = setRoots;
        _timer = new DispatcherTimer(DispatcherPriority.Background, page.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await _vm.PollAsync();

        vm.IsConnected = main.IsConnected;
        vm.Phase = main.Phase;
        setRoots(main.Roots.ToList());
        // weak enough for a page that lives as long as the shell: both are app-lifetime objects
        main.PropertyChanged += OnMainChanged;
        main.Roots.CollectionChanged += OnRootsChanged;
        page.IsVisibleChanged += (_, _) => { if (_page.IsVisible && _wanted) _timer.Start(); else _timer.Stop(); };
        page.Loaded += (_, _) => { if (!_wanted) _ = StartAsync(); };
        page.Unloaded += (_, _) => _timer.Stop();
    }

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Phase)) { _vm.Phase = _main.Phase; return; }
        if (e.PropertyName != nameof(MainViewModel.IsConnected)) return;
        _vm.IsConnected = _main.IsConnected;
        _vm.Phase = _main.Phase;
        if (_main.IsConnected && _wanted) _ = _vm.PollAsync();
    }

    private void OnRootsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_main.Roots.Count > 0 || !_main.IsConnected) _setRoots(_main.Roots.ToList());
    }

    public async Task StartAsync()
    {
        _wanted = true;
        _vm.IsConnected = _main.IsConnected;
        _timer.Start();
        await _vm.PollAsync();
    }

    public void Stop()
    {
        _wanted = false;
        _timer.Stop();
    }

    /// <summary>Two columns when there is room, one column below about 900 px.</summary>
    public static void Reflow(Grid columns, FrameworkElement left, FrameworkElement right, double width)
    {
        bool narrow = width < 900;
        Grid.SetColumnSpan(left, narrow ? 3 : 1);
        Grid.SetRow(right, narrow ? 1 : 0);
        Grid.SetColumn(right, narrow ? 0 : 2);
        Grid.SetColumnSpan(right, narrow ? 3 : 1);
    }
}
