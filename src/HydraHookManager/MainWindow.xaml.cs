using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using HydraHookManager.Models;
using HydraHookManager.Services;
using HydraHookManager.ViewModels;
using HydraHookManager.Views;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Wpf.Ui.Extensions;

namespace HydraHookManager;

public partial class MainWindow : FluentWindow
{
    private readonly MainWindowViewModel _viewModel;
    private readonly IModuleScannerService _moduleScanner;
    private readonly IContentDialogService _contentDialogService;
    private readonly DispatcherTimer _autoRefreshTimer;
    private readonly ProfilesPage _profilesPage;
    private string? _profileToOpen;
    private WindowState _lastWindowState = WindowState.Normal;

    public MainWindow(
        MainWindowViewModel viewModel,
        IModuleScannerService moduleScanner,
        ISnackbarService snackbarService,
        IContentDialogService contentDialogService,
        INavigationViewPageProvider pageProvider,
        ProfilesPage profilesPage)
    {
        _viewModel = viewModel;
        _moduleScanner = moduleScanner;
        _contentDialogService = contentDialogService;
        _profilesPage = profilesPage;
        DataContext = viewModel;

        InitializeComponent();
        ApplicationThemeManager.Apply(this);
        ApplySavedPlacement();
        RootNavigation.SetPageProviderService(pageProvider);

        snackbarService.SetSnackbarPresenter(SnackbarPresenter);
        contentDialogService.SetDialogHost(RootContentDialog);

        _autoRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _autoRefreshTimer.Tick += AutoRefreshTimer_Tick;

        PreviewKeyDown += MainWindow_PreviewKeyDown;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;
        Activated += MainWindow_Activated;
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        viewModel.ExitRequested += (_, _) => Close();
        viewModel.UpdateAvailable += ViewModel_UpdateAvailable;
        viewModel.InspectModulesRequested += ViewModel_InspectModulesRequested;
        viewModel.WatchConfigRequested += ViewModel_WatchConfigRequested;
        viewModel.NavigateToProfilesRequested += (_, _) => RootNavigation.Navigate(typeof(ProfilesPage));
        viewModel.ChooseRunningTargetAsync = ChooseRunningTargetAsync;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _viewModel.SetMinimized(WindowState == WindowState.Minimized);
        RootNavigation.Navigate(typeof(ProcessesPage));

        if (_profileToOpen is null)
        {
            await _viewModel.RefreshDemosAndRestoreWatchAsync(() => _profilesPage.DownloadDemoToolsAsync(automatic: true));
        }

        if (!_viewModel.IsWatchArmed)
        {
            await _viewModel.RefreshAsync();
        }

        UpdateAutoRefreshTimer();
        if (!_viewModel.Settings.DismissedDemoToolsPrompt)
        {
            await ShowDemoToolsPromptAsync();
        }

        if (_profileToOpen is string profilePath)
        {
            _profileToOpen = null;
            RootNavigation.Navigate(typeof(ProfilesPage));
            await _profilesPage.ImportProfileFromPathAsync(profilePath);
        }

        await _viewModel.CheckForUpdatesAsync(manual: false);
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _autoRefreshTimer.Stop();
        _viewModel.CancelPendingWork();

        Rect bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        WindowPlacementPolicy.Write(_viewModel.Settings, WindowState, bounds);
        _viewModel.SaveSettings();
    }

    private void ApplySavedPlacement()
    {
        if (!WindowPlacementPolicy.TryRead(_viewModel.Settings, out WindowPlacementSnapshot saved))
        {
            return;
        }

        Rect virtualScreen = new(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        WindowPlacementSnapshot placement = WindowPlacementPolicy.Resolve(saved, [virtualScreen], SystemParameters.WorkArea);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = placement.Left;
        Top = placement.Top;
        Width = placement.Width;
        Height = placement.Height;
        if (placement.State == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsAutoRefreshEnabled))
        {
            UpdateAutoRefreshTimer();
            if (_viewModel.IsAutoRefreshEnabled && WindowState != WindowState.Minimized && IsLoaded)
            {
                _ = _viewModel.RefreshIfIdleAsync();
            }
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsWatchArmed))
        {
            UpdateAutoRefreshTimer();
        }
    }

    private void ViewModel_WatchConfigRequested(object? sender, WatchConfigRequestedEventArgs e)
    {
        WatchConfigViewModel config = new(
            e.SuggestedTarget ?? _viewModel.WatchTarget,
            _viewModel.WatchTrigger,
            _viewModel.WatchDelayMs,
            _viewModel.DllSelectionSummary);
        WatchConfigWindow window = new(config) { Owner = this };
        bool? armed = window.ShowDialog();
        if (armed == true && window.Result is WatchConfig watch)
        {
            _viewModel.ArmWatch(watch);
        }
    }

    private async void AutoRefreshTimer_Tick(object? sender, EventArgs e)
    {
        await _viewModel.RefreshIfIdleAsync();
    }

    private async void MainWindow_Activated(object? sender, EventArgs e)
    {
        if (!_viewModel.IsAutoRefreshEnabled || WindowState == WindowState.Minimized)
        {
            return;
        }

        UpdateAutoRefreshTimer();
        await _viewModel.RefreshIfIdleAsync();
    }

    private async void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        WindowState previous = _lastWindowState;
        _lastWindowState = WindowState;
        _viewModel.SetMinimized(WindowState == WindowState.Minimized);
        UpdateAutoRefreshTimer();
        if (previous == WindowState.Minimized
            && WindowState != WindowState.Minimized
            && (_viewModel.IsAutoRefreshEnabled || _viewModel.IsWatchArmed))
        {
            await _viewModel.RefreshIfIdleAsync();
        }
    }

    private void UpdateAutoRefreshTimer()
    {
        bool armed = _viewModel.IsWatchArmed;
        bool run = IsLoaded && (armed || (_viewModel.IsAutoRefreshEnabled && WindowState != WindowState.Minimized));
        _autoRefreshTimer.Interval = TimeSpan.FromMilliseconds(armed ? 750 : 1500);
        if (run)
        {
            if (!_autoRefreshTimer.IsEnabled)
            {
                _autoRefreshTimer.Start();
            }
        }
        else
        {
            _autoRefreshTimer.Stop();
        }
    }

    private async void ViewModel_UpdateAvailable(object? sender, UpdateCheckResult result)
    {
        string remote = result.Remote is null ? "a newer version" : UpdateCheckPolicy.Format(result.Remote);
        string local = result.Local is null ? "this version" : UpdateCheckPolicy.Format(result.Local);

        ContentDialogResult answer = await _contentDialogService.ShowSimpleDialogAsync(
            new SimpleContentDialogCreateOptions
            {
                Title = "Update available",
                Content = $"HydraHook Manager {remote} is available. You are running {local}.",
                PrimaryButtonText = "Open release page",
                CloseButtonText = "Later"
            });

        if (answer == ContentDialogResult.Primary
            && result.ReleaseUrl is { } url
            && url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            _viewModel.OpenReleasePage(url);
        }
    }

    private void ViewModel_InspectModulesRequested(object? sender, ProcessInfo process)
    {
        LoadedModulesViewModel modules = new(process, _moduleScanner, path => _viewModel.EjectDllAsync(process, path));
        LoadedModulesWindow window = new(modules)
        {
            Owner = this
        };
        window.ShowDialog();
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5)
        {
            return;
        }

        if (_viewModel.RefreshCommand.CanExecute(null))
        {
            _viewModel.RefreshCommand.Execute(null);
        }

        e.Handled = true;
    }

    internal void OpenProfileOnLoad(string path)
    {
        _profileToOpen = path;
    }

    private async Task ShowDemoToolsPromptAsync()
    {
        ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
            new SimpleContentDialogCreateOptions
            {
                Title = "Get the HydraHook demo tools",
                Content = "Download the official signed x64 samples to use with Manager.",
                PrimaryButtonText = "Download demo tools",
                CloseButtonText = "Don’t show again"
            });
        if (result == ContentDialogResult.Primary)
        {
            RootNavigation.Navigate(typeof(ProfilesPage));
            await _profilesPage.DownloadDemoToolsAsync();
        }
        else
        {
            _viewModel.DismissDemoToolsPrompt();
        }
    }

    private async Task<ProcessInfo?> ChooseRunningTargetAsync(IReadOnlyList<ProcessInfo> matches)
    {
        System.Windows.Controls.ListBox picker = new()
        {
            MinWidth = 460,
            MinHeight = 200,
            MaxHeight = 320
        };
        foreach (ProcessInfo process in matches)
        {
            string window = string.IsNullOrWhiteSpace(process.WindowTitle) ? "no window" : process.WindowTitle;
            picker.Items.Add(new System.Windows.Controls.ListBoxItem
            {
                Content = $"{process.Name} ({process.Id}) — {window}",
                Tag = process
            });
        }

        if (picker.Items.Count > 0)
        {
            picker.SelectedIndex = 0;
        }

        ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
            new SimpleContentDialogCreateOptions
            {
                Title = "Choose a running instance",
                Content = picker,
                PrimaryButtonText = "Inject",
                CloseButtonText = "Cancel"
            });
        return result == ContentDialogResult.Primary && picker.SelectedItem is System.Windows.Controls.ListBoxItem item
            ? item.Tag as ProcessInfo
            : null;
    }
}
