using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HydraHookManager.Models;
using HydraHookManager.Services;
using Microsoft.Extensions.Logging;

namespace HydraHookManager.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly IProcessService _processService;
    private readonly IInjectorService _injectorService;
    private readonly ISettingsService _settingsService;
    private readonly IElevationService _elevationService;
    private readonly IUpdateCheckService _updateCheckService;
    private readonly INotificationService _notifications;
    private readonly IModuleScannerService _moduleScanner;
    private readonly IInjectionStateService _injectionState;
    private readonly IDllInspectorService _dllInspector;
    private readonly IEngineStateService _engineState;
    private readonly ILogger<MainWindowViewModel>? _logger;
    private readonly Dictionary<ProcessInstanceKey, ProcessInfo> _live = [];
    private readonly Dictionary<ProcessInstanceKey, ModuleScanResult> _scans = [];
    private readonly Dictionary<ProcessInstanceKey, long> _lastScanTicks = [];
    private readonly Dictionary<ProcessInstanceKey, ProcessInjectionMark> _marks = [];
    private readonly HashSet<ProcessInstanceKey> _collapsedKeys = [];
    private readonly object _ledgerLock = new();

    private List<ProcessInfo> _processes = [];
    private string _filter = "";
    private CancellationTokenSource? _refreshCts;
    private int _refreshVersion;
    private int _filterVersion;
    private bool _refreshInFlight;
    private bool _minimized;
    private CancellationTokenSource? _watchPoll;
    private CancellationTokenSource? _watchScan;
    private IReadOnlyList<ProcessInfo> _watchCandidates = [];
    private readonly Dictionary<ProcessInstanceKey, string?> _batchGraphics = [];
    private int? _selectedProcessId;
    private long? _selectedProcessCreationTime;
    private string? _selectedExePath;
    private string? _relaunchExePath;
    private long? _relaunchCreationTime;
    private bool _restoringSelection;
    private CancellationTokenSource? _scanCts;
    private int _scanVersion;
    private bool _scanInFlight;
    private bool _verificationPending;
    private bool _hasProcessSnapshot;
    private bool _suppressProfileApply;
    private int _armVersion;
    private WatchSessionState? _watchSession;
    private PendingWatchArm? _pendingArm;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(WatchSelectedProcessCommand))]
    private ProcessInfo? _selectedProcess;

    [ObservableProperty]
    private DllItem? _selectedDll;

    [ObservableProperty]
    private string _dllSelectionSummary = "Add DLLs to inject.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(DuplicateSelectedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ArmSelectedProfileWatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(InjectProfileIntoRunningTargetCommand))]
    private ProfileListItem? _selectedProfileItem;

    [ObservableProperty]
    private DllItem? _selectedProfileDll;

    [ObservableProperty]
    private string _selectedProfileTarget = "";

    [ObservableProperty]
    private WatchTrigger _selectedProfileTrigger = WatchTrigger.WaitForWindow;

    [ObservableProperty]
    private int _selectedProfileDelayMs;

    [ObservableProperty]
    private string _profileDllSelectionSummary = "Add DLLs to this profile.";

    [ObservableProperty]
    private bool _isWatchArmed;

    [ObservableProperty]
    private string _watchTarget = "";

    [ObservableProperty]
    private WatchTrigger _watchTrigger = WatchTrigger.WaitForWindow;

    [ObservableProperty]
    private int _watchDelayMs;

    [ObservableProperty]
    private string _watchStatusText = "";

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InjectCommand))]
    [NotifyCanExecuteChangedFor(nameof(EjectCommand))]
    [NotifyCanExecuteChangedFor(nameof(EjectDllCommand))]
    [NotifyCanExecuteChangedFor(nameof(ArmSelectedProfileWatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(InjectProfileIntoRunningTargetCommand))]
    private bool _isOperationRunning;

    [ObservableProperty]
    private string _sortKey;

    [ObservableProperty]
    private bool _sortDescending;

    [ObservableProperty]
    private bool _isTreeView;

    [ObservableProperty]
    private bool _showWindowedOnly;

    [ObservableProperty]
    private bool _showDirect3DOnly;

    [ObservableProperty]
    private bool _showInjectedOnly;

    [ObservableProperty]
    private bool _isAutoRefreshEnabled;

    [ObservableProperty]
    private int _visibleProcessCount;

    [ObservableProperty]
    private int _totalProcessCount;

    public MainWindowViewModel(
        IProcessService processService,
        IInjectorService injectorService,
        ISettingsService settingsService,
        IElevationService elevationService,
        IUpdateCheckService updateCheckService,
        INotificationService notifications,
        IModuleScannerService moduleScanner,
        IInjectionStateService injectionState,
        IDllInspectorService dllInspector,
        IEngineStateService engineState,
        ILogger<MainWindowViewModel>? logger = null)
    {
        _processService = processService;
        _injectorService = injectorService;
        _settingsService = settingsService;
        _elevationService = elevationService;
        _updateCheckService = updateCheckService;
        _notifications = notifications;
        _moduleScanner = moduleScanner;
        _injectionState = injectionState;
        _dllInspector = dllInspector;
        _engineState = engineState;
        _logger = logger;

        AppSettings settings = settingsService.Current;
        _sortKey = string.IsNullOrEmpty(settings.SortKey) ? ProcessListPolicy.KeyName : settings.SortKey;
        _sortDescending = settings.SortDescending;
        _isTreeView = settings.IsTreeView;
        _showWindowedOnly = settings.ShowWindowedOnly;
        _showDirect3DOnly = settings.ShowDirect3DOnly;
        _showInjectedOnly = settings.ShowInjectedOnly;
        _isAutoRefreshEnabled = settings.IsAutoRefreshEnabled;
        settings.Profiles ??= [];
        LoadDllEntries(DllItems, ConfiguredDlls(settings), OnDllItemPropertyChanged);
        _suppressProfileApply = true;
        try
        {
            LoadProfileList();
        }
        finally
        {
            _suppressProfileApply = false;
        }

        UpdateDllSelectionSummary();
        UpdateProfileDllSelectionSummary();
    }

    public IReadOnlyList<ProcessInfo> CurrentProcesses => _processes;

    public ObservableCollection<ProcessInfo> VisibleProcesses { get; } = [];

    public ObservableCollection<DllItem> DllItems { get; } = [];

    public AppSettings Settings => _settingsService.Current;

    public bool IsElevated => _elevationService.IsElevated;

    public bool CanRestartAsAdmin => !_elevationService.IsElevated;

    /// <summary>
    ///     Raised when the view should close because an elevated copy took over.
    /// </summary>
    public event EventHandler? ExitRequested;

    /// <summary>
    ///     Raised on the calling context when a newer release is available.
    /// </summary>
    public event EventHandler<UpdateCheckResult>? UpdateAvailable;

    /// <summary>
    ///     Raised when the view should open the loaded-modules inspector for a process.
    /// </summary>
    public event EventHandler<ProcessInfo>? InspectModulesRequested;

    /// <summary>
    ///     Raised when the view should open the watch configuration window.
    /// </summary>
    public event EventHandler<WatchConfigRequestedEventArgs>? WatchConfigRequested;

    partial void OnSelectedProcessChanged(ProcessInfo? value)
    {
        if (_restoringSelection)
        {
            return;
        }

        _selectedProcessId = value?.Id;
        _selectedProcessCreationTime = value?.CreationTime;
        _selectedExePath = value?.ExePath;
        _relaunchExePath = null;
        _relaunchCreationTime = null;
        RefreshDllSelectionState();
        UpdateDllSelectionSummary();
        if (value is not null)
        {
            StartModuleScan(forceAll: false, forceKey: value.InstanceKey);
        }
    }

    partial void OnIsTreeViewChanged(bool value)
    {
        _ = value;
        PublishView(sameSnapshot: true);
        SaveSettings();
    }

    partial void OnShowWindowedOnlyChanged(bool value)
    {
        _ = value;
        PublishView(sameSnapshot: true);
        SaveSettings();
    }

    partial void OnShowDirect3DOnlyChanged(bool value)
    {
        PublishView(sameSnapshot: true);
        SaveSettings();
        if (value)
        {
            StartModuleScan(forceAll: true, forceKey: null);
        }
    }

    partial void OnShowInjectedOnlyChanged(bool value)
    {
        PublishView(sameSnapshot: true);
        SaveSettings();
        if (value)
        {
            StartModuleScan(forceAll: true, forceKey: null);
        }
    }

    partial void OnIsAutoRefreshEnabledChanged(bool value)
    {
        _ = value;
        SaveSettings();
    }

    public void CancelPendingWork()
    {
        _refreshCts?.Cancel();
        CancelWatchPoll();
        _verificationPending = false;
        _scanCts?.Cancel();
    }

    public void SaveSettings() => SaveSettings(null);

    private bool SaveSettings(string? revokeOnConflict, bool followDemos = false)
    {
        AppSettings settings = _settingsService.Current;
        settings.Dlls = DllItems.Select(item => new DllEntrySetting { Path = item.Path, IsChecked = item.IsChecked }).ToList();
        settings.DllPaths = settings.Dlls.Select(entry => entry.Path).ToList();
        settings.SortKey = SortKey;
        settings.SortDescending = SortDescending;
        settings.IsTreeView = IsTreeView;
        settings.ShowWindowedOnly = ShowWindowedOnly;
        settings.ShowDirect3DOnly = ShowDirect3DOnly;
        settings.ShowInjectedOnly = ShowInjectedOnly;
        settings.IsAutoRefreshEnabled = IsAutoRefreshEnabled;
        settings.ActiveProfileName = string.IsNullOrWhiteSpace(ActiveProfileName) ? null : ActiveProfileName;
        if (!_settingsService.Save())
        {
            if (revokeOnConflict is not null && _settingsService.RevokeConsent(revokeOnConflict, followDemos))
            {
                _notifications.Show("Settings", "Permission withdrawn. Other changes could not be saved. Reopen Manager to refresh.",
                    NotificationSeverity.Warning);
                return true;
            }

            _notifications.Show(
                "Settings",
                "Could not save settings. Remember auto-load and other changes may return after restart.",
                NotificationSeverity.Warning);
            return false;
        }

        return true;
    }

    [RelayCommand]
    public Task RefreshAsync()
    {
        return RunRefreshAsync(userInitiated: true);
    }

    /// <summary>
    ///     Refreshes when no refresh is running. A background tick never cancels a refresh that is already in flight.
    /// </summary>
    public Task RefreshIfIdleAsync()
    {
        if (_refreshInFlight)
        {
            return Task.CompletedTask;
        }

        return _minimized ? PollWatchAsync() : RunRefreshAsync(userInitiated: false);
    }

    internal void SetMinimized(bool minimized)
    {
        _minimized = minimized;
        if (minimized)
        {
            _scanCts?.Cancel();
        }
        else
        {
            CancelWatchPoll();
            // The window requests a new snapshot on restore only for automatic refresh or a watch.
            if (_verificationPending && !IsAutoRefreshEnabled && !IsWatchArmed)
            {
                StartModuleScan(forceAll: true, forceKey: null);
            }
        }
    }

    private void CancelWatchPoll()
    {
        _watchPoll?.Cancel();
        _watchScan?.Cancel();
        _batchGraphics.Clear();
        _watchCandidates = [];
    }

    private async Task PollWatchAsync()
    {
        if (_watchSession is not { } session || _watchPoll is not null)
        {
            return;
        }

        using CancellationTokenSource poll = new();
        _watchPoll = poll;
        try
        {
            var candidates = await _processService.GetWatchCandidatesAsync(session.Config, poll.Token);
            poll.Token.ThrowIfCancellationRequested();
            // Keep the full process list, icons and ledger untouched until restore.
            // Only Direct3D readiness and managed recovery need module observations.
            foreach (var key in session.ManagedInstances.Keys)
            {
                if (!candidates.Any(row => row.Id == key.Id && (row.CreationTime is null || row.InstanceKey == key)))
                {
                    _scans.Remove(key);
                    _lastScanTicks.Remove(key);
                }
            }

            // The timer can enumerate again while a previous module scan is awaiting
            // another process. Keep a single scan batch and evaluate only the latest rows.
            _watchCandidates = candidates;
            if (_watchScan is not null)
            {
                // Enumeration replaces rows even when an earlier scan in this batch
                // already established readiness for the same PID and creation time.
                foreach (var row in candidates)
                {
                    if (_batchGraphics.TryGetValue(row.InstanceKey, out var graphics))
                        row.GraphicsApi = graphics;
                }

                ConsiderAutoInject(candidates, inspectionPending: true);
                return;
            }

            _watchPoll = null;
            _watchScan = poll;
            Task inspection = ScanWatchCandidatesAsync(candidates, session, poll.Token);
            if (!inspection.IsCompleted)
            {
                ConsiderAutoInject(candidates, inspectionPending: true);
            }

            await inspection;
            poll.Token.ThrowIfCancellationRequested();
            ConsiderAutoInject(_watchCandidates);
        }
        catch (OperationCanceledException) when (poll.IsCancellationRequested)
        {
            // Restored, disarmed or superseded by a full refresh.
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Minimized watch refresh failed");
        }
        finally
        {
            if (_watchPoll == poll)
                _watchPoll = null;
            if (_watchScan == poll)
            {
                _batchGraphics.Clear();
                _watchScan = null;
            }
        }
    }

    private async Task ScanWatchCandidatesAsync(IReadOnlyList<ProcessInfo> candidates, WatchSessionState session,
        CancellationToken token)
    {
        var pending = WatchPolicy.FindScanTargetsForWatch(candidates, session);
        foreach (ProcessInfo process in candidates)
        {
            var key = process.InstanceKey;
            bool managed = session.ManagedInstances.ContainsKey(key);
            if (!pending.Contains(process) && !(managed &&
                (!_lastScanTicks.TryGetValue(key, out long last) ||
                 Environment.TickCount64 - last >= ModuleInspectionPolicy.MonitorThrottleTicks)))
            {
                continue;
            }

            long started = Environment.TickCount64;
            var scan = await _moduleScanner.ScanProcessAsync(process.Id, process.CreationTime, token);
            token.ThrowIfCancellationRequested();
            var current = _watchCandidates.FirstOrDefault(row => row.InstanceKey == key);
            // A newer operation can supersede this row while its scan is outstanding.
            if (current is null || _batchGraphics.ContainsKey(key))
            {
                continue;
            }

            // Pending launches retain only their delay in WatchSessionState. Their
            // module inventories must never be used to reconcile the ledger.
            if (managed)
            {
                _scans[key] = scan with { ObservedTicks = started };
                _lastScanTicks[key] = Environment.TickCount64;
            }

            current.GraphicsApi = scan.AccessState == ProcessAccessState.Accessible ? scan.GraphicsApi : null;
            if (pending.Contains(process))
            {
                _batchGraphics[key] = current.GraphicsApi;
                ResetDelayOnUnload(session, key, scan);
            }
        }
    }

    public async Task SetFilterAsync(string? text)
    {
        string filter = text?.Trim() ?? "";
        _filter = filter;
        IReadOnlyList<ProcessInfo> snapshot = _processes;
        ProcessFilterOptions options = CurrentFilter(filter);
        string sortKey = SortKey;
        bool descending = SortDescending;
        bool treeMode = IsTreeView;
        HashSet<ProcessInstanceKey> collapsed = [.. _collapsedKeys];
        int version = ++_filterVersion;

        try
        {
            List<ProcessViewRow> rows = await Task.Run(() => ProcessListPolicy.BuildView(snapshot, options, sortKey, descending, treeMode, collapsed));
            if (version != _filterVersion || !ReferenceEquals(snapshot, _processes))
            {
                return;
            }

            ApplyView(rows, sameSnapshot: true);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Applying the process filter failed");
        }
    }

    public void SortBy(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        if (key == SortKey)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortKey = key;
            SortDescending = false;
        }

        PublishView(sameSnapshot: true);
        SaveSettings();
    }

    [RelayCommand]
    private void ToggleWindowedOnly()
    {
        ShowWindowedOnly = !ShowWindowedOnly;
    }

    [RelayCommand]
    private void ToggleDirect3DOnly()
    {
        ShowDirect3DOnly = !ShowDirect3DOnly;
    }

    [RelayCommand]
    private void ToggleInjectedOnly()
    {
        ShowInjectedOnly = !ShowInjectedOnly;
    }

    [RelayCommand]
    private void ToggleTreeView()
    {
        IsTreeView = !IsTreeView;
    }

    [RelayCommand]
    private void ToggleAutoRefresh()
    {
        IsAutoRefreshEnabled = !IsAutoRefreshEnabled;
    }

    [RelayCommand]
    private void ToggleExpand(ProcessInfo? process)
    {
        if (process is null || !process.HasChildren)
        {
            return;
        }

        ProcessInstanceKey key = process.InstanceKey;
        if (!_collapsedKeys.Add(key))
        {
            _collapsedKeys.Remove(key);
        }

        PublishView(sameSnapshot: true);
    }

    /// <summary>
    ///     Adds DLL paths that are not in the list yet and returns how many were added.
    /// </summary>
    public int AddDlls(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || Contains(path))
            {
                continue;
            }

            AddDllItem(DllItems, path, isChecked: true, OnDllItemPropertyChanged);
            added++;
        }

        if (added > 0)
        {
            SaveSettings();
            ApplyLedgerAndMarks();
            RefreshDllSelectionState();
            UpdateDllSelectionSummary();
            if (ShowInjectedOnly)
            {
                PublishView(sameSnapshot: true);
            }
        }

        return added;
    }

    [RelayCommand]
    public void RemoveSelectedDll()
    {
        if (SelectedDll is { } selected && DllItems.Remove(selected))
        {
            selected.PropertyChanged -= OnDllItemPropertyChanged;
            SelectedDll = null;
            SaveSettings();
            ApplyLedgerAndMarks();
            RefreshDllSelectionState();
            UpdateDllSelectionSummary();
            if (ShowInjectedOnly)
            {
                PublishView(sameSnapshot: true);
            }
        }
    }

    public void ArmWatch(WatchConfig? config)
    {
        WatchConfig source = NormalizeWatch(config ?? new WatchConfig
        {
            Target = WatchTarget,
            Trigger = WatchTrigger,
            DelayMs = WatchDelayMs
        });
        if (string.IsNullOrWhiteSpace(source.Target))
        {
            _notifications.Show("Watch", "Choose an executable to watch.", NotificationSeverity.Warning);
            return;
        }

        string[] dlls = [.. DllItems.Where(item => item.IsChecked).Select(item => item.Path)];
        if (dlls.Length == 0)
        {
            _notifications.Show("Watch", "Check at least one DLL.", NotificationSeverity.Warning);
            return;
        }

        QueueArm(source, dlls, profileName: null);
        _ = RunRefreshAsync(userInitiated: true);
    }

    [RelayCommand]
    public void DisarmWatch()
    {
        string? name = _watchSession?.ProfileName ?? _pendingArm?.ProfileName;
        if (name is not null && FindProfile(name) is { RememberAutoLoad: true } profile)
        {
            ClearRememberedAutoLoad(profile);
        }

        StopWatch();
        SaveSettings(name);
    }

    private void StopWatch()
    {
        CancelWatchPoll();
        _armVersion++;
        _pendingArm = null;
        _watchSession = null;
        IsWatchArmed = false;
        WatchStatusText = "";
        RefreshProfileWatchState();
    }

    [RelayCommand]
    private void ConfigureWatch()
    {
        if (_watchSession?.ProfileName is string profileName)
        {
            SelectProfileByName(profileName);
            NavigateToProfilesRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        ConfigureManualWatch();
    }

    [RelayCommand]
    private void ConfigureManualWatch()
    {
        WatchConfigRequested?.Invoke(this, new WatchConfigRequestedEventArgs(
            string.IsNullOrWhiteSpace(WatchTarget) ? null : WatchTarget));
    }

    [RelayCommand(CanExecute = nameof(CanWatchSelectedProcess))]
    private void WatchSelectedProcess()
    {
        if (SelectedProcess is not ProcessInfo selected)
        {
            _notifications.Show("Select process", "Please select a process from the list.", NotificationSeverity.Warning);
            return;
        }

        string target = string.IsNullOrWhiteSpace(selected.ExePath) ? selected.Name : selected.ExePath;
        WatchConfigRequested?.Invoke(this, new WatchConfigRequestedEventArgs(target));
    }

    [RelayCommand(CanExecute = nameof(CanRunInjector))]
    public Task InjectAsync()
    {
        return RunInjectorAsync(eject: false);
    }

    [RelayCommand(CanExecute = nameof(CanRunInjector))]
    public Task EjectAsync()
    {
        return RunInjectorAsync(eject: true);
    }

    [RelayCommand(CanExecute = nameof(CanRunInjector))]
    private Task EjectDll(string? dllPath)
    {
        return EjectDllAsync(SelectedProcess, dllPath);
    }

    public Task<bool> EjectDllAsync(ProcessInfo? process, string? dllPath)
    {
        if (IsOperationRunning)
        {
            _notifications.Show("Operation running", "Wait for the current injector operation to finish.", NotificationSeverity.Warning);
            return Task.FromResult(false);
        }

        if (process is null || string.IsNullOrWhiteSpace(dllPath))
        {
            _notifications.Show("Select process", "Please select a process from the list.", NotificationSeverity.Warning);
            return Task.FromResult(false);
        }

        return EjectSpecificAsync(process, dllPath);
    }

    [RelayCommand]
    private void InspectModules()
    {
        if (SelectedProcess is not ProcessInfo selected)
        {
            _notifications.Show("Select process", "Please select a process from the list.", NotificationSeverity.Warning);
            return;
        }

        InspectModulesRequested?.Invoke(this, selected);
    }

    [RelayCommand]
    private void BringWindowToFront()
    {
        if (SelectedProcess is not ProcessInfo selected)
        {
            _notifications.Show("Select process", "Please select a process from the list.", NotificationSeverity.Warning);
            return;
        }

        if (!_processService.TryBringWindowToFront(selected.Id))
        {
            _notifications.Show("Window", "Could not bring that process window to the front.", NotificationSeverity.Warning);
        }
    }

    [RelayCommand]
    private void OpenFileLocation()
    {
        if (SelectedProcess is not ProcessInfo selected || string.IsNullOrWhiteSpace(selected.ExePath))
        {
            _notifications.Show("File location", "This process has no executable path.", NotificationSeverity.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{selected.ExePath}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not open the file location for {Path}", selected.ExePath);
            _notifications.Show("File location", "Could not open the executable location.", NotificationSeverity.Warning);
        }
    }

    [RelayCommand]
    private void CopyPid()
    {
        if (SelectedProcess is not ProcessInfo selected)
        {
            _notifications.Show("Copy", "Please select a process from the list.", NotificationSeverity.Warning);
            return;
        }

        CopyText(selected.Id.ToString(CultureInfo.InvariantCulture));
    }

    [RelayCommand]
    private void CopyPath()
    {
        if (SelectedProcess is not ProcessInfo selected || string.IsNullOrWhiteSpace(selected.ExePath))
        {
            _notifications.Show("Copy", "This process has no executable path.", NotificationSeverity.Warning);
            return;
        }

        CopyText(selected.ExePath);
    }

    [RelayCommand]
    public void RestartAsAdmin()
    {
        if (_elevationService.IsElevated)
        {
            return;
        }

        if (_elevationService.TryStartElevatedCopy())
        {
            SaveSettings();
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _notifications.Show("Restart as Admin", "The elevated restart was cancelled or failed.", NotificationSeverity.Warning);
        }
    }

    [RelayCommand]
    public Task CheckForUpdates()
    {
        return CheckForUpdatesAsync(manual: true);
    }

    public async Task CheckForUpdatesAsync(bool manual)
    {
        try
        {
            UpdateCheckResult result = await _updateCheckService.CheckAsync(force: manual);
            switch (result.Outcome)
            {
                case UpdateCheckOutcome.UpdateAvailable:
                    UpdateAvailable?.Invoke(this, result);
                    break;
                case UpdateCheckOutcome.UpToDate when manual:
                    _notifications.Show("Up to date", "You are running the latest release.", NotificationSeverity.Success, TimeSpan.FromSeconds(4));
                    break;
                case UpdateCheckOutcome.Failed when manual:
                    _notifications.Show("Update check", "Could not reach GitHub to check for updates.", NotificationSeverity.Warning);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Update check failed unexpectedly");
        }
    }

    [RelayCommand]
    public void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDirectory}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not open the log folder");
        }
    }

    public void OpenReleasePage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger?.LogWarning(ex, "Could not open the release page {Url}", url);
            _notifications.Show("Update", $"Could not open the release page: {url}", NotificationSeverity.Warning);
        }
    }

    private async Task RunRefreshAsync(bool userInitiated)
    {
        CancelWatchPoll();
        CancellationTokenSource refreshCts;
        if (userInitiated)
        {
            CancellationTokenSource next = new();
            CancellationTokenSource? previous = Interlocked.Exchange(ref _refreshCts, next);
            previous?.Cancel();
            refreshCts = next;
        }
        else
        {
            if (_refreshInFlight)
            {
                return;
            }

            if (_refreshCts is not { IsCancellationRequested: false } existing)
            {
                _refreshCts = new CancellationTokenSource();
                existing = _refreshCts;
            }

            refreshCts = existing;
        }

        CancellationToken token = refreshCts.Token;
        int version = Interlocked.Increment(ref _refreshVersion);
        _refreshInFlight = true;
        IsRefreshing = true;

        try
        {
            IReadOnlyList<ProcessInfo> processes = await _processService.GetProcessesAsync(token);
            token.ThrowIfCancellationRequested();
            if (version != _refreshVersion)
            {
                return;
            }

            Reconcile(processes);
            UpdateTrackedSelection();
            _hasProcessSnapshot = true;
            if (userInitiated)
            {
                RefreshDllInspections();
            }

            ApplyLedgerAndMarks();
            PublishView(sameSnapshot: false);
            StartModuleScan(forceAll: userInitiated, forceKey: null);
            ConsiderAutoInject(inspectionPending: _scanInFlight);
            if (version == _refreshVersion)
            {
                TryCompletePendingArm();
            }

            _ = PopulateIconsAsync(_processes, token);
        }
        catch (OperationCanceledException)
        {
            if (version == _refreshVersion)
            {
                FailPendingArm();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Process refresh failed");
            if (version == _refreshVersion && userInitiated)
            {
                _notifications.Show("Process list", ex.Message, NotificationSeverity.Error);
            }

            if (version == _refreshVersion)
            {
                FailPendingArm();
            }
        }
        finally
        {
            if (version == _refreshVersion)
            {
                _refreshInFlight = false;
                IsRefreshing = false;
            }
        }
    }

    private bool CanRunInjector()
    {
        return !IsOperationRunning;
    }

    private async Task RunInjectorAsync(bool eject)
    {
        ProcessInfo? selected = SelectedProcess;
        if (selected is null)
        {
            _notifications.Show("Select process", "Please select a process from the list.", NotificationSeverity.Warning);
            return;
        }

        // Guard against PID reuse between the last refresh and this click.
        // Unreadable creation times (e.g. protected processes) are allowed through so the injector can report the real error.
        if (RejectStaleSelection(selected))
        {
            return;
        }

        RefreshDllInspections();
        DllOperationSelection selection = DllSelectionPolicy.ResolveForOperation(
            DllItems,
            DllSelectionPolicy.ParseProcessArchitecture(selected.Architecture),
            eject);
        if (selection.BlockingReason is not null)
        {
            string title = DllItems.Count == 0 ? "Add DLLs" : "DLLs";
            _notifications.Show(title, selection.BlockingReason, NotificationSeverity.Warning);
            return;
        }

        string verb = eject ? "Ejection" : "Injection";
        IsOperationRunning = true;
        try
        {
            bool is64Bit = ProcessListPolicy.Is64Bit(selected);
            string[] dlls = [.. selection.Paths];
            List<string> rehooked = [];
            List<string> injectPaths = [.. dlls];
            if (!eject)
            {
                injectPaths.Clear();
                PartitionRehook(selected, dlls, rehooked, injectPaths);
            }

            InjectResult result;
            if (!eject && injectPaths.Count == 0)
            {
                result = new InjectResult(rehooked.Count > 0, rehooked.Count > 0 ? $"Rehooked {rehooked.Count} loaded HydraHook DLL(s)." : "", rehooked.Count > 0 ? "" : "The loaded DLL could not be rehooked.");
            }
            else
            {
                result = eject
                    ? await _injectorService.EjectAsync(selected.Id, is64Bit, dlls)
                    : await _injectorService.InjectAsync(selected.Id, is64Bit, injectPaths);
            }

            string message = BuildMessage(result);
            if (rehooked.Count > 0 && injectPaths.Count > 0)
            {
                message = $"Rehooked {rehooked.Count} loaded HydraHook DLL(s)." + Environment.NewLine + Environment.NewLine + message;
            }
            if (selection.SkippedCount > 0)
            {
                message += Environment.NewLine + Environment.NewLine + selection.SkippedNote();
            }

            if (eject)
            {
                await FinishEjectAsync(selected, dlls, result, message);
                return;
            }

            if (result.Success)
            {
                RememberInjection(selected, dlls, eject: false);
                StartModuleScan(forceAll: false, forceKey: selected.InstanceKey);
                _notifications.Show($"{verb} successful", message, NotificationSeverity.Success, TimeSpan.FromSeconds(4));
            }
            else
            {
                if (!_elevationService.IsElevated && LooksLikeAccessProblem(message))
                {
                    message += "\n\nThe target process may require administrator rights. Use \"Restart as Admin\" and try again.";
                }

                _notifications.Show($"{verb} failed", message, NotificationSeverity.Error, TimeSpan.FromSeconds(8));
            }
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    internal static string BuildMessage(InjectResult result)
    {
        if (!string.IsNullOrEmpty(result.Output) && !string.IsNullOrEmpty(result.Error))
        {
            return result.Output + "\n" + result.Error;
        }

        string text = string.IsNullOrEmpty(result.Output) ? result.Error : result.Output;
        return string.IsNullOrEmpty(text) ? (result.Success ? "Done." : "The injector reported an error without details.") : text;
    }

    internal static bool LooksLikeAccessProblem(string message)
    {
        return message.Contains("access", StringComparison.OrdinalIgnoreCase)
               || message.Contains("denied", StringComparison.OrdinalIgnoreCase)
               || message.Contains("privilege", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(IEnumerable<DllItem> items, string path)
    {
        return items.Any(existing => string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    private bool Contains(string path)
    {
        return Contains(DllItems, path);
    }

    private static IReadOnlyList<DllEntrySetting> ConfiguredDlls(AppSettings settings)
    {
        if (settings.Dlls is not null)
        {
            return settings.Dlls;
        }

        return settings.DllPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => new DllEntrySetting { Path = path, IsChecked = true })
            .ToList();
    }

    private void AddDllItem(ObservableCollection<DllItem> items, string path, bool isChecked, PropertyChangedEventHandler handler)
    {
        DllItem item = new(path, isChecked);
        ApplyInspection(item);
        item.PropertyChanged += handler;
        items.Add(item);
    }

    private void OnDllItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DllItem.IsChecked))
        {
            return;
        }

        SaveSettings();
        UpdateDllSelectionSummary();
    }

    private void RefreshDllInspections()
    {
        RefreshDllInspections(DllItems);
        RefreshDllSelectionState();
        UpdateDllSelectionSummary();
    }

    private void RefreshDllInspections(IEnumerable<DllItem> items)
    {
        foreach (DllItem item in items)
        {
            ApplyInspection(item);
        }
    }

    private void ApplyInspection(DllItem item)
    {
        DllInspectionResult result = _dllInspector.Inspect(item.Path);
        item.FileStatus = result.Status;
        item.Architecture = result.Architecture;
    }

    private void RefreshDllSelectionState()
    {
        IReadOnlyList<LoadedModuleInfo>? modules = null;
        if (SelectedProcess is ProcessInfo selected
            && _scans.TryGetValue(selected.InstanceKey, out ModuleScanResult? scan)
            && scan.AccessState == ProcessAccessState.Accessible)
        {
            modules = scan.Modules;
        }

        DllSelectionPolicy.RefreshSelectionState(DllItems, SelectedProcess, modules);
    }

    private void UpdateDllSelectionSummary()
    {
        if (DllItems.Count == 0)
        {
            DllSelectionSummary = "Add DLLs to inject.";
            return;
        }

        int checkedCount = DllItems.Count(item => item.IsChecked);
        if (SelectedProcess is not ProcessInfo selected)
        {
            DllSelectionSummary = $"{checkedCount} checked.";
            return;
        }

        DllOperationSelection selection = DllSelectionPolicy.ResolveForOperation(
            DllItems,
            DllSelectionPolicy.ParseProcessArchitecture(selected.Architecture),
            eject: false);
        string target = DllSelectionPolicy.ParseProcessArchitecture(selected.Architecture) is null
            ? "the selected process"
            : $"this {selected.Architecture} process";
        DllSelectionSummary = $"{selection.Paths.Count} of {checkedCount} checked match {target}.";
    }

    private void Reconcile(IReadOnlyList<ProcessInfo> snapshot)
    {
        List<ProcessInfo> next = new(snapshot.Count);
        HashSet<ProcessInstanceKey> seen = new(snapshot.Count);
        foreach (ProcessInfo incoming in snapshot)
        {
            ProcessInstanceKey key = incoming.InstanceKey;
            if (!seen.Add(key))
            {
                continue;
            }

            if (incoming.CreationTime is null)
            {
                _live.Remove(key);
                next.Add(incoming);
                continue;
            }

            if (_live.TryGetValue(key, out ProcessInfo? existing))
            {
                existing.UpdateFrom(incoming);
                next.Add(existing);
            }
            else
            {
                _live[key] = incoming;
                next.Add(incoming);
            }
        }

        List<ProcessInstanceKey> stale = [];
        foreach (ProcessInstanceKey key in _live.Keys)
        {
            if (!seen.Contains(key))
            {
                stale.Add(key);
            }
        }

        foreach (ProcessInstanceKey key in stale)
        {
            _live.Remove(key);
        }

        _processes = next;
    }

    private void UpdateTrackedSelection()
    {
        if (_selectedProcessId is int selectedId)
        {
            ProcessInfo? sameInstance = null;
            foreach (ProcessInfo process in _processes)
            {
                if (process.Id == selectedId && process.CreationTime == _selectedProcessCreationTime)
                {
                    sameInstance = process;
                    break;
                }
            }

            if (sameInstance is null || !IsSelectionStillValid(selectedId, _selectedProcessCreationTime))
            {
                ArmRelaunchTracking();
                _selectedProcessId = null;
                _selectedProcessCreationTime = null;
            }
        }

        if (string.IsNullOrWhiteSpace(_relaunchExePath))
        {
            return;
        }

        ProcessInfo? relaunched = ProcessListPolicy.FindRelaunchedInstance(_processes, _relaunchExePath, _relaunchCreationTime);
        if (relaunched?.CreationTime is not long relaunchCreated)
        {
            return;
        }

        if (!IsSelectionStillValid(relaunched.Id, relaunchCreated))
        {
            return;
        }

        _selectedProcessId = relaunched.Id;
        _selectedProcessCreationTime = relaunchCreated;
        _selectedExePath = relaunched.ExePath;
        _relaunchExePath = null;
        _relaunchCreationTime = null;
    }

    private void PublishView(bool sameSnapshot)
    {
        _filterVersion++;
        List<ProcessViewRow> rows = ProcessListPolicy.BuildView(
            _processes,
            CurrentFilter(_filter),
            SortKey,
            SortDescending,
            IsTreeView,
            _collapsedKeys);
        ApplyView(rows, sameSnapshot);
    }

    private void ApplyView(List<ProcessViewRow> rows, bool sameSnapshot)
    {
        foreach (ProcessViewRow row in rows)
        {
            ProcessInfo process = row.Process;
            process.Depth = row.Depth;
            process.HasChildren = row.HasChildren;
            process.IsExpanded = row.IsExpanded;
            process.IsContextOnly = row.IsContextOnly;
        }

        _restoringSelection = true;
        try
        {
            SyncVisible(rows);
            VisibleProcessCount = rows.Count;
            TotalProcessCount = _processes.Count;
            RestoreSelection(sameSnapshot);
        }
        finally
        {
            _restoringSelection = false;
        }

        RefreshDllSelectionState();
        UpdateDllSelectionSummary();
    }

    private void SyncVisible(List<ProcessViewRow> rows)
    {
        for (int index = 0; index < rows.Count; index++)
        {
            ProcessInfo desired = rows[index].Process;
            if (index < VisibleProcesses.Count && ReferenceEquals(VisibleProcesses[index], desired))
            {
                continue;
            }

            int existing = -1;
            for (int scan = index + 1; scan < VisibleProcesses.Count; scan++)
            {
                if (ReferenceEquals(VisibleProcesses[scan], desired))
                {
                    existing = scan;
                    break;
                }
            }

            if (existing >= 0)
            {
                VisibleProcesses.Move(existing, index);
            }
            else
            {
                VisibleProcesses.Insert(index, desired);
            }
        }

        while (VisibleProcesses.Count > rows.Count)
        {
            VisibleProcesses.RemoveAt(VisibleProcesses.Count - 1);
        }
    }

    private void RestoreSelection(bool sameSnapshot)
    {
        int? selectedId = _selectedProcessId;
        long? selectedCreationTime = _selectedProcessCreationTime;
        ProcessInfo? match = null;

        if (selectedId is int id)
        {
            if (!sameSnapshot && !IsSelectionStillValid(id, selectedCreationTime))
            {
                ArmRelaunchTracking();
                _selectedProcessId = null;
                _selectedProcessCreationTime = null;
            }
            else
            {
                foreach (ProcessInfo process in VisibleProcesses)
                {
                    if (process.Id == id)
                    {
                        match = process;
                        break;
                    }
                }
            }
        }

        if (!ReferenceEquals(SelectedProcess, match))
        {
            SelectedProcess = match;
        }
    }

    private void ArmRelaunchTracking()
    {
        // A null baseline would match any already-running copy of the same executable.
        if (string.IsNullOrWhiteSpace(_selectedExePath) || _selectedProcessCreationTime is null)
        {
            return;
        }

        _relaunchExePath = _selectedExePath;
        _relaunchCreationTime = _selectedProcessCreationTime;
    }

    private bool IsSelectionStillValid(int processId, long? expectedCreationTime)
    {
        ProcessInfo? candidate = _processes.FirstOrDefault(process => process.Id == processId);
        long? live = _processService.TryGetProcessCreationTime(processId, out long creationTime) ? creationTime : null;
        return ProcessListPolicy.IsSameInstance(candidate, expectedCreationTime, live);
    }

    private ProcessFilterOptions CurrentFilter(string? text)
    {
        return new ProcessFilterOptions(text, ShowWindowedOnly, ShowDirect3DOnly, ShowInjectedOnly);
    }

    private bool RejectStaleSelection(ProcessInfo selected)
    {
        if (selected.CreationTime is long expectedCreationTime
            && _processService.TryGetProcessCreationTime(selected.Id, out long liveCreationTime)
            && liveCreationTime != expectedCreationTime)
        {
            _notifications.Show("Process changed", "The selected process is no longer running. The list was refreshed.", NotificationSeverity.Warning);
            SelectedProcess = null;
            _ = RefreshAsync();
            return true;
        }

        return false;
    }

    private async Task<bool> EjectSpecificAsync(ProcessInfo selected, string dllPath)
    {
        if (RejectStaleSelection(selected))
        {
            return false;
        }

        IsOperationRunning = true;
        try
        {
            InjectResult result = await _injectorService.EjectAsync(selected.Id, ProcessListPolicy.Is64Bit(selected), [dllPath]);
            return await FinishEjectAsync(selected, [dllPath], result, BuildMessage(result));
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    private async Task<bool> FinishEjectAsync(ProcessInfo selected, IReadOnlyList<string> dlls, InjectResult result, string message)
    {
        IReadOnlyList<string> unloaded = result.Success ? dlls : await DllsConfirmedUnloadedAsync(selected, dlls);
        if (unloaded.Count > 0)
        {
            RememberInjection(selected, unloaded, eject: true);
            StartModuleScan(forceAll: false, forceKey: selected.InstanceKey);
        }

        int requested = ModulePathCount(dlls);
        if (result.Success || (requested > 0 && unloaded.Count == requested))
        {
            if (!result.Success)
            {
                message = unloaded.Count == 1
                    ? "The DLL is no longer loaded in the process."
                    : "The DLLs are no longer loaded in the process.";
            }

            _notifications.Show("Ejection successful", message, NotificationSeverity.Success, TimeSpan.FromSeconds(4));
            return true;
        }

        if (!_elevationService.IsElevated && LooksLikeAccessProblem(message))
        {
            message += "\n\nThe target process may require administrator rights. Use \"Restart as Admin\" and try again.";
        }

        _notifications.Show("Ejection failed", message, NotificationSeverity.Error, TimeSpan.FromSeconds(8));
        return false;
    }

    private async Task<IReadOnlyList<string>> DllsConfirmedUnloadedAsync(ProcessInfo selected, IReadOnlyList<string> dlls)
    {
        try
        {
            ModuleScanResult scan = await _moduleScanner.ScanProcessAsync(selected.Id, selected.CreationTime);
            return ModuleInspectionPolicy.DllsConfirmedUnloaded(scan, dlls);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not confirm whether eject removed the DLL from PID {ProcessId}", selected.Id);
            return [];
        }
    }

    private static int ModulePathCount(IReadOnlyList<string> dlls)
    {
        int count = 0;
        foreach (string dll in dlls)
        {
            if (ModuleInspectionPolicy.CanonicalModulePath(dll).Length > 0)
            {
                count++;
            }
        }

        return count;
    }

    private static void ResetDelayOnUnload(WatchSessionState? session, ProcessInstanceKey key, ModuleScanResult scan)
    {
        // Invalidate the reservation on observation, even while a final check is in flight.
        if (session?.Config.Trigger == WatchTrigger.WaitForDirect3D &&
            scan.AccessState == ProcessAccessState.Accessible && !WatchPolicy.HasDirect3DRuntime(scan.GraphicsApi))
        {
            session.ReadySinceTicks.Remove(key);
        }
    }

    private void InvalidateModuleObservation(ProcessInstanceKey key)
    {
        _scans.Remove(key);
        _lastScanTicks.Remove(key);
        // Supersede only this instance's outstanding result. Other processes still
        // need their observations for recovery when the batch completes.
        if (_watchScan is not null)
        {
            _batchGraphics[key] = null;
            if (_watchCandidates.FirstOrDefault(row => row.InstanceKey == key) is { } current)
                current.GraphicsApi = null;
        }
    }

    private void RememberInjection(ProcessInfo selected, IReadOnlyList<string> dlls, bool eject)
    {
        lock (_ledgerLock)
        {
            InvalidateModuleObservation(selected.InstanceKey);
            bool changed = eject
                ? InjectionLedgerPolicy.RecordEject(_injectionState.Current.Entries, selected.Id, selected.CreationTime, dlls)
                : InjectionLedgerPolicy.RecordInject(_injectionState.Current.Entries, selected.Id, selected.CreationTime, selected.ExePath, dlls);
            if (changed)
            {
                _injectionState.Save();
            }
        }

        if (eject && _watchSession is WatchSessionState session)
        {
            WatchPolicy.RememberUserEject(session, selected, dlls);
        }
    }

    private void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not copy to the clipboard");
            _notifications.Show("Copy", "Could not copy to the clipboard.", NotificationSeverity.Warning);
        }
    }

    private void StartModuleScan(bool forceAll, ProcessInstanceKey? forceKey)
    {
        bool forced = forceAll || forceKey is not null;
        if (_minimized)
        {
            _verificationPending |= forced;
            return;
        }

        if (!forced && _scanInFlight && _scanCts is { IsCancellationRequested: false })
        {
            return;
        }

        // Preserve forced verification until a scan actually publishes its results.
        forceAll |= _verificationPending;
        _verificationPending |= forced;
        _scanCts?.Cancel();
        CancellationTokenSource scanCts = new();
        _scanCts = scanCts;
        int version = Interlocked.Increment(ref _scanVersion);
        _scanInFlight = true;
        _ = ScanModulesAsync(scanCts.Token, version, forceAll, forceKey);
    }

    private async Task ScanModulesAsync(CancellationToken token, int version, bool forceAll, ProcessInstanceKey? forceKey)
    {
        try
        {
            List<ProcessInfo> targets;
            lock (_ledgerLock)
            {
                HashSet<ProcessInstanceKey> tracked = [];
                foreach (InjectionLedgerEntry entry in _injectionState.Current.Entries)
                {
                    tracked.Add(new ProcessInstanceKey(entry.ProcessId, entry.CreationTime));
                }

                ProcessInstanceKey? selected = _selectedProcessId is int selectedId
                    ? new ProcessInstanceKey(selectedId, _selectedProcessCreationTime)
                    : null;
                HashSet<ProcessInstanceKey> watchKeys = [];
                foreach (ProcessInfo process in WatchPolicy.FindScanTargetsForWatch(_processes, _watchSession))
                {
                    watchKeys.Add(process.InstanceKey);
                }

                HashSet<ProcessInstanceKey> monitorKeys = [];
                if (_watchSession is not null)
                {
                    foreach (ProcessInstanceKey key in _watchSession.ManagedInstances.Keys)
                    {
                        monitorKeys.Add(key);
                    }
                }

                targets = ModuleInspectionPolicy.SelectScanTargets(
                    _processes,
                    selected,
                    tracked,
                    ShowDirect3DOnly,
                    _elevationService.IsElevated,
                    _lastScanTicks,
                    Environment.TickCount64,
                    ModuleInspectionPolicy.DefaultThrottleTicks,
                    forceAll,
                    forceKey,
                    watchKeys,
                    monitorKeys);
            }

            List<(ProcessInstanceKey Key, ModuleScanResult Result)> results = [];
            var session = _watchSession;
            foreach (ProcessInfo process in targets)
            {
                token.ThrowIfCancellationRequested();
                long started = Environment.TickCount64;
                ModuleScanResult result = await _moduleScanner.ScanProcessAsync(process.Id, process.CreationTime, token);
                if (token.IsCancellationRequested || version != _scanVersion)
                    return;

                // Another target may block publication while the final check completes.
                if (ReferenceEquals(session, _watchSession))
                    ResetDelayOnUnload(session, process.InstanceKey, result);
                results.Add((process.InstanceKey, result with { ObservedTicks = started }));
            }

            if (token.IsCancellationRequested || version != _scanVersion)
            {
                return;
            }

            _verificationPending = false;
            ApplyScanResults(results);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Module scan failed");
        }
        finally
        {
            if (version == _scanVersion)
            {
                _scanInFlight = false;
            }
        }
    }

    private void ApplyScanResults(List<(ProcessInstanceKey Key, ModuleScanResult Result)> results)
    {
        if (results.Count == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        foreach ((ProcessInstanceKey key, ModuleScanResult result) in results)
        {
            _scans[key] = result;
            _lastScanTicks[key] = now;
        }

        ApplyLedgerAndMarks();
        if (ShowDirect3DOnly || ShowInjectedOnly || SortKey == ProcessListPolicy.KeyGraphicsApi)
        {
            PublishView(sameSnapshot: true);
        }

        ConsiderAutoInject();
    }

    private void ApplyLedgerAndMarks()
    {
        if (!_hasProcessSnapshot)
        {
            return;
        }

        bool changed;
        lock (_ledgerLock)
        {
            changed = InjectionLedgerPolicy.PruneAndReconcile(
                _injectionState.Current.Entries,
                _processes,
                _scans,
                DllItems.Select(item => item.Path).ToList(),
                _marks);
        }

        if (changed)
        {
            _injectionState.Save();
        }

        HashSet<ProcessInstanceKey> seen = [];
        foreach (ProcessInfo process in _processes)
        {
            seen.Add(process.InstanceKey);
            if (_scans.TryGetValue(process.InstanceKey, out ModuleScanResult? scan))
            {
                if (scan.AccessState == ProcessAccessState.Accessible)
                {
                    process.GraphicsApi = scan.GraphicsApi;
                }

                if (scan.AccessState != ProcessAccessState.Unknown)
                {
                    process.AccessState = scan.AccessState;
                }
            }

            if (_marks.TryGetValue(process.InstanceKey, out ProcessInjectionMark mark))
            {
                process.InjectionState = mark.State;
                process.InjectedDlls = mark.DllPaths;
                process.InjectionDetail = mark.StatusDetail;
            }
            else
            {
                process.InjectionState = InjectionBadgeState.None;
                process.InjectedDlls = [];
                process.InjectionDetail = null;
            }
        }

        List<ProcessInstanceKey> stale = [];
        foreach (ProcessInstanceKey key in _scans.Keys)
        {
            if (!seen.Contains(key))
            {
                stale.Add(key);
            }
        }

        foreach (ProcessInstanceKey key in stale)
        {
            _scans.Remove(key);
            _lastScanTicks.Remove(key);
        }

        RefreshDllSelectionState();
    }

    private bool CanWatchSelectedProcess()
    {
        return SelectedProcess is not null;
    }

    private static void ClearDllItems(ObservableCollection<DllItem> items, PropertyChangedEventHandler handler)
    {
        foreach (DllItem item in items.ToList())
        {
            item.PropertyChanged -= handler;
            items.Remove(item);
        }
    }

    private void LoadDllEntries(
        ObservableCollection<DllItem> items,
        IReadOnlyList<DllEntrySetting> entries,
        PropertyChangedEventHandler handler)
    {
        foreach (DllEntrySetting entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path) || Contains(items, entry.Path))
            {
                continue;
            }

            AddDllItem(items, entry.Path, entry.IsChecked, handler);
        }
    }

    private InjectionProfile? FindProfile(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return (Settings.Profiles ?? []).FirstOrDefault(profile =>
            string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static List<DllEntrySetting> CurrentDllEntries(IEnumerable<DllItem> items)
    {
        return items.Select(item => new DllEntrySetting { Path = item.Path, IsChecked = item.IsChecked }).ToList();
    }

    private WatchConfig? CaptureWatchConfig()
    {
        if (string.IsNullOrWhiteSpace(WatchTarget))
        {
            return null;
        }

        return new WatchConfig
        {
            Target = WatchTarget.Trim(),
            Trigger = WatchTrigger,
            DelayMs = WatchPolicy.ClampDelayMs(WatchDelayMs)
        };
    }

    private void ApplyWatchFields(WatchConfig? watch)
    {
        if (watch is null || string.IsNullOrWhiteSpace(watch.Target))
        {
            WatchTarget = "";
            WatchTrigger = WatchTrigger.WaitForWindow;
            WatchDelayMs = 0;
            return;
        }

        WatchTarget = watch.Target.Trim();
        WatchTrigger = Enum.IsDefined(watch.Trigger) ? watch.Trigger : WatchTrigger.WaitForWindow;
        WatchDelayMs = WatchPolicy.ClampDelayMs(watch.DelayMs);
    }

    private static WatchConfig NormalizeWatch(WatchConfig source)
    {
        return new WatchConfig
        {
            Target = source.Target?.Trim() ?? "",
            Trigger = Enum.IsDefined(source.Trigger) ? source.Trigger : WatchTrigger.WaitForWindow,
            DelayMs = WatchPolicy.ClampDelayMs(source.DelayMs)
        };
    }

    private void QueueArm(WatchConfig config, IReadOnlyList<string> dlls, string? profileName,
        IReadOnlyList<ProcessInfo>? baseline = null)
    {
        StopWatch();
        WatchConfig source = NormalizeWatch(config);
        if (profileName is null)
        {
            ApplyWatchFields(source);
        }

        _pendingArm = new PendingWatchArm(source, [.. dlls], profileName, baseline);
        RefreshProfileWatchState();
    }

    private void TryCompletePendingArm()
    {
        if (_pendingArm is not PendingWatchArm pending || !_hasProcessSnapshot)
        {
            return;
        }

        _pendingArm = null;
        CompleteArm(pending);
    }

    private void FailPendingArm()
    {
        _pendingArm = null;
        RefreshProfileWatchState();
    }

    private void CompleteArm(PendingWatchArm pending)
    {
        WatchConfig armed = NormalizeWatch(pending.Config);
        _watchSession = new WatchSessionState(armed)
        {
            ProfileName = pending.ProfileName,
            ArmedDlls = pending.Dlls
        };
        WatchPolicy.SeedExistingProcesses(pending.Baseline ?? _processes, _watchSession);
        IsWatchArmed = true;
        WatchStatusText = DescribeArmedWatch();
        RefreshProfileWatchState();
        SaveSettings();
        if (pending.Baseline is not null)
        {
            ConsiderAutoInject();
        }

        if (armed.Trigger == WatchTrigger.WaitForDirect3D)
        {
            StartModuleScan(forceAll: true, forceKey: null);
        }
    }

    private string DescribeArmedWatch()
    {
        if (_watchSession is null)
        {
            return "";
        }

        WatchConfig config = _watchSession.Config;
        string when = config.Trigger switch
        {
            WatchTrigger.OnLaunch => "on launch",
            WatchTrigger.WaitForDirect3D => "when Direct3D loads",
            _ => "when a window opens"
        };
        string delay = config.DelayMs > 0 ? $" after {config.DelayMs} ms" : "";
        string name = config.Target.Contains('\\') || config.Target.Contains('/')
            ? Path.GetFileName(config.Target)
            : config.Target;
        return $"Watching {name} {when}{delay}.";
    }

    private void ConsiderAutoInject(IReadOnlyList<ProcessInfo>? candidates = null, bool inspectionPending = false)
    {
        WatchSessionState? session = _watchSession;
        if (session is null || IsOperationRunning)
        {
            return;
        }

        ProcessInfo? ready = WatchPolicy.EvaluateTick(candidates ?? _processes, session, Environment.TickCount64, inspectionPending);
        if (ready is null)
        {
            if (!inspectionPending)
                ConsiderRecovery(candidates ?? _processes);
            return;
        }

        session.HandledInstances.Add(ready.InstanceKey);
        _ = AutoInjectAsync(ready, session);
    }

    private void ConsiderRecovery(IReadOnlyList<ProcessInfo> candidates)
    {
        WatchSessionState? session = _watchSession;
        if (session is null || IsOperationRunning)
        {
            return;
        }

        WatchRecoveryRequest? request = WatchPolicy.EvaluateRecoveryTick(candidates, _scans, session, Environment.TickCount64);
        if (request is null)
        {
            return;
        }

        _ = RecoverAsync(request.Value, session);
    }

    private async Task AutoInjectAsync(ProcessInfo process, WatchSessionState session)
    {
        if (!ReferenceEquals(_watchSession, session))
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            IReadOnlyList<string> dlls = session.ArmedDlls.Count > 0
                ? session.ArmedDlls
                : [.. DllItems.Where(item => item.IsChecked).Select(item => item.Path)];
            await InjectConfiguredDllsAsync(process, dlls, session, automatic: true);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Watch auto-inject failed");
            ReportWatch(
                session,
                $"Injection into {process.Name} ({process.Id}) failed. Still watching.",
                ex.Message,
                NotificationSeverity.Error,
                TimeSpan.FromSeconds(8));
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    private void PartitionRehook(ProcessInfo selected, IReadOnlyList<string> dlls, List<string> rehooked, List<string> injectPaths)
    {
        if (!_scans.TryGetValue(selected.InstanceKey, out ModuleScanResult? scan)
            || scan.AccessState != ProcessAccessState.Accessible)
        {
            injectPaths.AddRange(dlls);
            return;
        }

        foreach (string dll in dlls)
        {
            if (TryFindRehookModule(scan, dll, out nuint moduleBase) && _engineState.TrySignalRehook(selected.Id, moduleBase))
            {
                rehooked.Add(dll);
                continue;
            }

            injectPaths.Add(dll);
        }
    }

    private static bool TryFindRehookModule(ModuleScanResult scan, string path, out nuint moduleBase)
    {
        moduleBase = 0;
        if (scan.EngineStates is null)
        {
            return false;
        }

        LoadedModuleInfo? match = ModuleInspectionPolicy.FindMatchingModule(scan.Modules, path);
        if (match is not LoadedModuleInfo module)
        {
            return false;
        }

        if (!scan.EngineStates.TryGetValue(module.BaseAddress, out EngineStatusSnapshot status)
            || !EngineLiveStatePolicy.CanRehook(status))
        {
            return false;
        }

        moduleBase = module.BaseAddress;
        return true;
    }

    private async Task RecoverAsync(WatchRecoveryRequest request, WatchSessionState session)
    {
        if (!ReferenceEquals(_watchSession, session))
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            ProcessInfo process = request.Process;
            if (request.Kind == WatchRecoveryKind.ConflictingCopy)
            {
                string conflict = ConflictingCopyMessage(request.DllPath);
                ReportWatch(session, conflict, conflict, NotificationSeverity.Warning);
                return;
            }

            string name = Path.GetFileName(request.DllPath);
            if (process.CreationTime is long expected
                && _processService.TryGetProcessCreationTime(process.Id, out long live)
                && live != expected)
            {
                ReportWatch(session, $"{process.Name} exited before recovery. Still watching.", null, NotificationSeverity.Warning);
                return;
            }

            bool ok;
            if (request.Kind == WatchRecoveryKind.Rehook)
            {
                ok = _engineState.TrySignalRehook(process.Id, request.ModuleBase);
            }
            else
            {
                InjectResult result = await _injectorService.InjectAsync(
                    process.Id,
                    ProcessListPolicy.Is64Bit(process),
                    [request.DllPath]);
                ok = result.Success;
            }

            string verb = request.Kind == WatchRecoveryKind.Rehook ? "Rehooked" : "Re-injected";
            if (ok)
            {
                if (request.Kind == WatchRecoveryKind.Reinject)
                {
                    RememberInjection(process, [request.DllPath], eject: false);
                }
                else
                {
                    InvalidateModuleObservation(process.InstanceKey);
                }

                StartModuleScan(forceAll: false, forceKey: process.InstanceKey);
                ReportWatch(
                    session,
                    $"{verb} {name} in {process.Name} (attempt {request.Attempt}/{request.MaxAttempts}). Still watching.",
                    $"{verb} {name} in {process.Name} (attempt {request.Attempt}/{request.MaxAttempts}). Still watching.",
                    NotificationSeverity.Success,
                    TimeSpan.FromSeconds(4));
            }
            else
            {
                ReportWatch(
                    session,
                    $"Could not recover {name} in {process.Name} (attempt {request.Attempt}/{request.MaxAttempts}). Still watching.",
                    $"Could not recover {name} in {process.Name}.",
                    NotificationSeverity.Warning,
                    TimeSpan.FromSeconds(6));
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Watch recovery failed");
            ReportWatch(
                session,
                $"Could not recover {Path.GetFileName(request.DllPath)} in {request.Process.Name}. Still watching.",
                ex.Message,
                NotificationSeverity.Error,
                TimeSpan.FromSeconds(8));
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    private void ReportWatch(WatchSessionState session, string status, string? notification, NotificationSeverity severity, TimeSpan? timeout = null)
    {
        if (!ReferenceEquals(_watchSession, session))
        {
            return;
        }

        WatchStatusText = status;
        if (notification is not null)
        {
            _notifications.Show("Watch", notification, severity, timeout);
        }
    }

    internal static string ConflictingCopyMessage(string path)
    {
        return $"A different copy of {Path.GetFileName(path)} is already loaded. Eject it before loading this copy.";
    }

    private async Task InjectConfiguredDllsAsync(
        ProcessInfo process,
        IReadOnlyList<string> dllPaths,
        WatchSessionState? session,
        bool automatic)
    {
        void Report(string status, string? notification, NotificationSeverity severity, TimeSpan? timeout = null)
        {
            if (session is not null)
            {
                ReportWatch(session, status, notification, severity, timeout);
                return;
            }

            _notifications.Show(automatic ? "Watch" : "Profile", notification ?? status, severity, timeout);
        }

        if (automatic && session is not null && !ReferenceEquals(_watchSession, session))
        {
            return;
        }

        List<DllItem> items = [];
        foreach (string path in dllPaths)
        {
            DllItem item = new(path, isChecked: true);
            ApplyInspection(item);
            items.Add(item);
        }

        DllOperationSelection selection = DllSelectionPolicy.ResolveForOperation(
            items,
            DllSelectionPolicy.ParseProcessArchitecture(process.Architecture),
            eject: false);
        if (selection.BlockingReason is not null)
        {
            string extra = automatic ? " This launch was skipped. Still watching." : "";
            Report(selection.BlockingReason + extra, selection.BlockingReason + extra, NotificationSeverity.Warning);
            return;
        }

        if (process.CreationTime is long expected
            && _processService.TryGetProcessCreationTime(process.Id, out long live)
            && live != expected)
        {
            string left = $"{process.Name} exited before injection.";
            Report(automatic ? left + " Still watching." : left, left, NotificationSeverity.Warning);
            return;
        }

        var key = process.InstanceKey;
        long? reservedSince = session is not null && session.ReadySinceTicks.TryGetValue(key, out long since)
            ? since : null;
        ModuleScanResult scan = await _moduleScanner.ScanProcessAsync(process.Id, process.CreationTime);
        if (automatic && session is not null && !ReferenceEquals(_watchSession, session))
        {
            return;
        }

        // A concurrent scan can invalidate the original delay even if Direct3D
        // has returned by the time this final check completes.
        if (automatic && session?.Config.Trigger == WatchTrigger.WaitForDirect3D &&
            (reservedSince is null || !session.ReadySinceTicks.TryGetValue(key, out long currentSince) ||
             currentSince != reservedSince || scan.AccessState != ProcessAccessState.Accessible ||
             !WatchPolicy.HasDirect3DRuntime(scan.GraphicsApi)))
        {
            session.HandledInstances.Remove(key);
            session.ReadySinceTicks.Remove(key);
            process.GraphicsApi = null;
            InvalidateModuleObservation(key);
            return;
        }

        if (scan.AccessState != ProcessAccessState.Accessible)
        {
            Report("Could not verify the running process. Refresh and try again.",
                "Could not verify the running process. Refresh and try again.",
                NotificationSeverity.Warning);
            return;
        }

        foreach (string dll in selection.Paths)
        {
            if (WatchPolicy.HasDifferentCopy(scan.Modules, dll))
            {
                string conflict = ConflictingCopyMessage(dll);
                Report(automatic ? conflict + " Still watching." : conflict, conflict, NotificationSeverity.Warning);
                return;
            }
        }

        List<string> rehooked = [];
        List<string> injectPaths = [];
        List<string> already = [];
        List<string> stopped = [];
        foreach (string dll in selection.Paths)
        {
            if (TryFindRehookModule(scan, dll, out nuint moduleBase) && _engineState.TrySignalRehook(process.Id, moduleBase))
            {
                rehooked.Add(dll);
                continue;
            }

            LoadedModuleInfo? loaded = ModuleInspectionPolicy.FindMatchingModule(scan.Modules, dll);
            if (loaded is LoadedModuleInfo mapped)
            {
                bool engineStopped = scan.EngineStates?.TryGetValue(mapped.BaseAddress, out EngineStatusSnapshot status) == true
                    && status.IsStoppedLike;
                if (engineStopped)
                {
                    stopped.Add(dll);
                }
                else
                {
                    already.Add(dll);
                }

                continue;
            }

            injectPaths.Add(dll);
        }

        if (rehooked.Count > 0)
        {
            RememberInjection(process, rehooked, eject: false);
        }

        if (stopped.Count > 0 && injectPaths.Count == 0 && rehooked.Count == 0 && already.Count == 0)
        {
            string name = Path.GetFileName(stopped[0]);
            string message = $"{name} is mapped but its engine has stopped. Eject it before reloading.";
            Report(automatic ? message + " Still watching." : message, message, NotificationSeverity.Warning);
            return;
        }

        InjectResult? result = null;
        if (injectPaths.Count > 0)
        {
            result = await _injectorService.InjectAsync(process.Id, ProcessListPolicy.Is64Bit(process), injectPaths);
            if (result is { Success: true })
            {
                RememberInjection(process, injectPaths, eject: false);
            }

            if (automatic && session is not null && !ReferenceEquals(_watchSession, session))
            {
                return;
            }
        }

        List<string> managed = [.. already, .. rehooked];
        if (result is { Success: true })
        {
            managed.AddRange(injectPaths);
        }

        bool ok = injectPaths.Count == 0
            ? rehooked.Count > 0 || already.Count > 0
            : result is { Success: true };
        string messageText;
        if (result is not null)
        {
            messageText = BuildMessage(result);
            if (rehooked.Count > 0)
            {
                messageText = $"Rehooked {rehooked.Count} loaded HydraHook DLL(s)." + Environment.NewLine + Environment.NewLine + messageText;
            }

            if (selection.SkippedCount > 0)
            {
                messageText += Environment.NewLine + Environment.NewLine + selection.SkippedNote();
            }
        }
        else if (rehooked.Count > 0)
        {
            messageText = already.Count > 0
                ? $"Rehooked {rehooked.Count} loaded HydraHook DLL(s). The others are already loaded."
                : $"Rehooked {rehooked.Count} loaded HydraHook DLL(s).";
        }
        else
        {
            messageText = already.Count == 1
                ? $"{Path.GetFileName(already[0])} is already loaded."
                : "The configured DLLs are already loaded.";
        }

        string? stoppedNote = null;
        if (stopped.Count > 0)
        {
            stoppedNote = stopped.Count == 1
                ? $"{Path.GetFileName(stopped[0])} is mapped but its engine has stopped. Eject it before reloading."
                : $"{stopped.Count} mapped DLLs have a stopped engine. Eject them before reloading.";
            messageText += Environment.NewLine + Environment.NewLine + stoppedNote;
        }

        if (session is not null && managed.Count > 0)
        {
            session.HandledInstances.Add(process.InstanceKey);
            if (already.Count > 0)
            {
                InvalidateModuleObservation(process.InstanceKey);
            }

            WatchPolicy.RememberManagedInjection(session, process, managed);
        }

        if (ok)
        {
            StartModuleScan(forceAll: false, forceKey: process.InstanceKey);
            string status = automatic
                ? $"Injected into {process.Name} ({process.Id}). Still watching."
                : messageText;
            string notification = automatic && stoppedNote is not null
                ? status + Environment.NewLine + Environment.NewLine + stoppedNote
                : automatic ? status : messageText;
            Report(status, notification, NotificationSeverity.Success, TimeSpan.FromSeconds(4));
            return;
        }

        if (result is { Success: false })
        {
            if (!_elevationService.IsElevated && LooksLikeAccessProblem(messageText))
            {
                messageText += "\n\nThe target process may require administrator rights. Use \"Restart as Admin\" and try again.";
            }

            string status = automatic
                ? $"Injection into {process.Name} ({process.Id}) failed. Still watching."
                : messageText;
            Report(status, messageText, NotificationSeverity.Error, TimeSpan.FromSeconds(8));
        }
    }

    private async Task PopulateIconsAsync(IReadOnlyList<ProcessInfo> processes, CancellationToken cancellationToken)
    {
        try
        {
            await _processService.PopulateMissingIconsAsync(processes, cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException
                                       || (ex is AggregateException aggregate && aggregate.InnerExceptions.All(inner => inner is OperationCanceledException)))
        {
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Populating process icons failed");
        }
    }
}

/// <summary>
///     Asks the view to show the watch window, optionally with an executable already filled in.
/// </summary>
public sealed class WatchConfigRequestedEventArgs : EventArgs
{
    public WatchConfigRequestedEventArgs(string? suggestedTarget)
    {
        SuggestedTarget = suggestedTarget;
    }

    public string? SuggestedTarget { get; }
}

internal sealed record PendingWatchArm(WatchConfig Config, IReadOnlyList<string> Dlls, string? ProfileName,
    IReadOnlyList<ProcessInfo>? Baseline);
