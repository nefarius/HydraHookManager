using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using HydraHookManager.Models;
using HydraHookManager.Services;

namespace HydraHookManager.ViewModels;

public sealed partial class MainWindowViewModel
{
    public IReadOnlyList<WatchTriggerChoice> WatchTriggers { get; } =
    [
        new(WatchTrigger.OnLaunch, "On launch"),
        new(WatchTrigger.WaitForWindow, "Wait for window"),
        new(WatchTrigger.WaitForDirect3D, "Wait for Direct3D")
    ];

    public ObservableCollection<ProfileListItem> ProfileItems { get; } = [];

    public ObservableCollection<DllItem> ProfileDllItems { get; } = [];

    public bool HasProfiles => ProfileItems.Count > 0;

    public bool HasSelectedProfile => SelectedProfileItem is not null;

    public bool IsSelectedProfileWatched => IsProfileArmed(SelectedProfileItem?.Name);

    public IReadOnlyList<string> ProfileNames => [.. ProfileItems.Select(item => item.Name)];

    public string? ActiveProfileName
    {
        get => SelectedProfileItem?.Name;
        set => SelectProfileByName(value);
    }

    public bool SelectedProfileFollowSignedDemos
    {
        get => SelectedProfileItem?.Profile.FollowSignedDemos ?? false;
        set
        {
            if (SelectedProfileItem?.Profile is not { } profile || value == profile.FollowSignedDemos)
            {
                return;
            }

            profile.FollowSignedDemos = value;
            if (!SaveSettings(value ? null : profile.Name, followDemos: true))
                profile.FollowSignedDemos = !value;
            OnPropertyChanged();
        }
    }

    public bool SelectedProfileRememberAutoLoad
    {
        get => SelectedProfileItem?.Profile.RememberAutoLoad ?? false;
        set => SetSelectedProfileRememberAutoLoad(value);
    }

    /// <summary>
    ///     Raised when the view should show the Profiles page, such as after importing a profile.
    /// </summary>
    public event EventHandler? NavigateToProfilesRequested;

    /// <summary>
    ///     Optional picker used when more than one running process matches the profile target.
    /// </summary>
    internal Func<IReadOnlyList<ProcessInfo>, Task<ProcessInfo?>>? ChooseRunningTargetAsync { get; set; }

    internal void DismissDemoToolsPrompt()
    {
        Settings.DismissedDemoToolsPrompt = true;
        SaveSettings();
    }

    private static IEnumerable<DllEntrySetting> FollowedDemos(InjectionProfile profile) =>
        profile.FollowSignedDemos
            ? profile.Dlls.Where(entry => DemoToolsService.Tools.Values.Contains(
                Path.GetFileName(entry.Path), StringComparer.OrdinalIgnoreCase))
            : [];

    internal bool HasFollowedDemos => Settings.Profiles.SelectMany(FollowedDemos).Any();

    internal bool NeedsDemoDownload(string digest)
    {
        if (Settings.DemoToolsDigest != digest || Settings.CachedDemoDirectory is not string directory ||
            Settings.CachedDemoFiles is not { } available || !Directory.Exists(directory))
        {
            return true;
        }

        foreach (InjectionProfile profile in Settings.Profiles.Where(p => p.FollowSignedDemos))
        {
            var entries = FollowedDemos(profile).ToList();
            var names = entries.Select(entry => Path.GetFileName(entry.Path)).ToList();
            // The same archive cannot resolve a duplicate or supply an absent optional tool.
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count ||
                !names.All(name => available.Contains(name, StringComparer.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (entries.Any(entry => !File.Exists(entry.Path) || !ModuleInspectionPolicy.SameModulePath(
                    entry.Path, Path.Combine(directory, Path.GetFileName(entry.Path)))))
            {
                return true;
            }
        }

        return false;
    }

    private int _rememberPreferenceVersion;

    internal async Task RefreshDemosAndRestoreWatchAsync(Func<Task> refresh)
    {
        var remembered = Settings.Profiles.FirstOrDefault(p => p.RememberAutoLoad);
        if (remembered is not null && !FollowedDemos(remembered).Any() && HasFollowedDemos)
        {
            await RestoreRememberedWatchAsync();
            await refresh();
            return;
        }

        int initialVersion = _armVersion;
        int preferenceVersion = _rememberPreferenceVersion;
        IReadOnlyList<ProcessInfo>? baseline = null;
        if (remembered is not null && FollowedDemos(remembered).Any())
        {
            try
            {
                baseline = await _processService.GetProcessesAsync();
            }
            catch (Exception ex)
            {
                // A failed baseline must never classify existing instances as new.
                _notifications.Show("Watch", $"Will skip launches during refresh. {ex.Message}", NotificationSeverity.Warning);
            }
        }

        await refresh();
        if (remembered is not null && remembered.RememberAutoLoad && Settings.Profiles.Contains(remembered)
            && preferenceVersion == _rememberPreferenceVersion && initialVersion == _armVersion
            && _pendingArm is null && _watchSession is null)
        {
            await RestoreRememberedWatchAsync(baseline);
        }
    }

    // Edits change membership or replace entire DLL lists. Keep the original objects
    // for the bound editor and defer all UI and watch changes until commit.
    private bool SaveProfileChanges(Action edit)
    {
        var previous = (Settings.DemoToolsPath, Settings.DismissedDemoToolsPrompt, Settings.DemoToolsDigest,
            Settings.CachedDemoDirectory, Settings.CachedDemoFiles, Settings.ActiveProfileName);
        var original = Settings.Profiles.Select(p => (Profile: p, p.Dlls)).ToArray();
        if (_settingsService.Save(edit))
        {
            return true;
        }

        (Settings.DemoToolsPath, Settings.DismissedDemoToolsPrompt, Settings.DemoToolsDigest,
            Settings.CachedDemoDirectory, Settings.CachedDemoFiles, Settings.ActiveProfileName) = previous;
        Settings.Profiles.Clear();
        foreach (var (profile, dlls) in original)
        {
            Settings.Profiles.Add(profile);
            profile.Dlls = dlls;
        }

        _notifications.Show("Settings", "Settings changed or could not be saved. Reopen Manager to retry.",
            NotificationSeverity.Warning);
        return false;
    }

    internal bool RegisterDemoTools(string directory, string? digest = null, bool automatic = false)
    {
        if (automatic && !Settings.Profiles.Any(p => !IsProfileArmed(p.Name) && FollowedDemos(p).Any()))
        {
            return false;
        }

        List<InjectionProfile> changed = [];
        List<string> skipped = [];
        if (!SaveProfileChanges(() =>
            {
                if (!automatic)
                {
                    RegisterManualDownload(directory, changed);
                }

                ApplyFollowedDemos(directory, digest, automatic, changed, skipped);
            }))
        {
            return false;
        }

        foreach (string name in skipped)
        {
            _notifications.Show("Demo tools", $"Kept the previous paths for {name}. Check for missing or duplicate tools.",
                NotificationSeverity.Warning);
        }

        foreach (var profile in changed)
        {
            if (IsProfileArmed(profile.Name))
            {
                StopWatch();
                _notifications.Show("Demo tools", $"Stopped the watch for {profile.Name}. Re-arm it to use the update.",
                    NotificationSeverity.Warning);
            }

            if (!ProfileItems.Any(item => item.Profile == profile))
            {
                AddProfileItem(profile);
                if (SelectedProfileItem is null)
                {
                    SelectProfileByName(profile.Name);
                }
            }
            else
            {
                if (SelectedProfileItem?.Profile == profile)
                {
                    LoadProfileEditor(profile);
                }

                RefreshProfileItem(profile);
            }
        }

        bool hasLocksmith = File.Exists(Path.Combine(directory, DemoToolsService.Tools["locksmith"]));
        _notifications.Show("Demo tools", hasLocksmith
            ? "Installed the demo tools, including Locksmith."
            : "Installed the demo tools. This HydraHook release does not include Locksmith yet.",
            NotificationSeverity.Success);
        return true;
    }

    private void RegisterManualDownload(string directory, List<InjectionProfile> changed)
    {
        string? previousDirectory = Settings.DemoToolsPath;
        Settings.DemoToolsPath = directory;
        Settings.DismissedDemoToolsPrompt = true;

        const string profileName = "Demo tools";
        InjectionProfile? existing = FindProfile(profileName);
        if (existing is null)
        {
            existing = new InjectionProfile { Name = profileName, Dlls = InstalledDemoEntries(directory) };
            Settings.Profiles.Add(existing);
            changed.Add(existing);
        }
        else if (!existing.FollowSignedDemos && !existing.RememberAutoLoad && previousDirectory is not null && existing.Dlls.All(entry =>
                     ModuleInspectionPolicy.SameModulePath(entry.Path, Path.Combine(previousDirectory, Path.GetFileName(entry.Path)))))
        {
            var checkedTools = existing.Dlls.Where(entry => entry.IsChecked)
                .Select(entry => Path.GetFileName(entry.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            existing.Dlls = InstalledDemoEntries(directory);
            foreach (DllEntrySetting entry in existing.Dlls)
            {
                entry.IsChecked = checkedTools.Contains(Path.GetFileName(entry.Path));
            }

            changed.Add(existing);
        }
    }

    private void ApplyFollowedDemos(string directory, string? digest, bool automatic,
        List<InjectionProfile> changed, List<string> skipped)
    {
        Settings.DemoToolsDigest = digest;
        Settings.CachedDemoDirectory = directory;
        Settings.CachedDemoFiles = DemoToolsService.Tools.Values
            .Where(name => File.Exists(Path.Combine(directory, name))).ToArray();

        foreach (InjectionProfile profile in Settings.Profiles.Where(p => p.FollowSignedDemos))
        {
            var entries = FollowedDemos(profile).ToList();
            var paths = entries.Select(entry => Path.Combine(directory, Path.GetFileName(entry.Path))).ToList();
            if (entries.Count == 0 || (automatic && IsProfileArmed(profile.Name)))
            {
                continue;
            }

            // Never merge duplicate rows or partially update a profile across releases.
            if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count || !paths.All(File.Exists))
            {
                skipped.Add(profile.Name);
                continue;
            }

            profile.Dlls = profile.Dlls.Select(entry => entries.Contains(entry)
                ? new DllEntrySetting { Path = Path.Combine(directory, Path.GetFileName(entry.Path)), IsChecked = entry.IsChecked }
                : entry).ToList();
            changed.Add(profile);
        }
    }

    private static List<DllEntrySetting> InstalledDemoEntries(string directory) =>
        DemoToolsService.Tools.Values.Select(name => Path.Combine(directory, name)).Where(File.Exists)
            .Select(path => new DllEntrySetting { Path = path, IsChecked = false }).ToList();

    internal void ImportPortableProfile(PortableProfile portable)
    {
        string name = portable.Name.Trim();
        if (FindProfile(name) is not null)
        {
            _notifications.Show("Import profile", $"A profile named “{name}” already exists.", NotificationSeverity.Warning);
            return;
        }

        List<DllEntrySetting> entries = [];
        foreach (string tool in portable.Tools)
        {
            string file = DemoToolsService.Tools[tool];
            string? directory = Settings.DemoToolsPath;
            string path = directory is null ? "" : Path.Combine(directory, file);
            if (!Path.IsPathFullyQualified(path)
                || _dllInspector.Inspect(path) is not { Status: DllFileStatus.Ok, Architecture: DllArchitecture.X64 })
            {
                _notifications.Show("Import profile", $"{file} is unavailable. Download demo tools first.",
                    NotificationSeverity.Warning);
                return;
            }

            entries.Add(new DllEntrySetting { Path = path });
        }

        InjectionProfile profile = new()
        {
            Name = name,
            Dlls = entries,
            Watch = portable.Watch is WatchConfig watch
                ? new WatchConfig
                {
                    Target = watch.Target,
                    Trigger = watch.Trigger,
                    DelayMs = WatchPolicy.ClampDelayMs(watch.DelayMs)
                }
                : null
        };
        if (!SaveProfileChanges(() =>
            {
                Settings.Profiles.Add(profile);
                Settings.ActiveProfileName = name;
            }))
        {
            return;
        }

        StopWatch();
        AddProfileItem(profile);
        SelectProfileByName(name);
        _notifications.Show("Import profile", $"Imported “{name}”.", NotificationSeverity.Success);
        NavigateToProfilesRequested?.Invoke(this, EventArgs.Empty);
    }

    public bool ExportSelectedProfile(string path)
    {
        InjectionProfile? profile = SelectedProfileItem?.Profile;
        if (profile is null)
        {
            _notifications.Show("Export profile", "Select a profile to export.", NotificationSeverity.Warning);
            return false;
        }

        if (!PortableProfile.TryCreate(profile, out PortableProfile? portable, out string? error) || portable is null)
        {
            _notifications.Show("Export profile", error ?? "Could not export this profile.", NotificationSeverity.Warning);
            return false;
        }

        try
        {
            PortableProfile.Write(path, portable);
            _notifications.Show("Export profile", $"Exported “{portable.Name}”.", NotificationSeverity.Success);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _notifications.Show("Export profile", ex.Message, NotificationSeverity.Error);
            return false;
        }
    }

    public void CreateProfile(string? name)
    {
        string trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            _notifications.Show("Profile", "Enter a profile name.", NotificationSeverity.Warning);
            return;
        }

        string unique = ProfilePolicy.UniqueName(Settings.Profiles, trimmed);
        InjectionProfile profile = new() { Name = unique };
        Settings.Profiles.Add(profile);
        AddProfileItem(profile);
        SelectProfileByName(unique);
        SaveSettings();
    }

    public void RenameSelectedProfile(string? name)
    {
        ProfileListItem? item = SelectedProfileItem;
        if (item is null)
        {
            _notifications.Show("Profile", "Select a profile to rename.", NotificationSeverity.Warning);
            return;
        }

        string trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            _notifications.Show("Profile", "Enter a profile name.", NotificationSeverity.Warning);
            return;
        }

        if (!string.Equals(item.Name, trimmed, StringComparison.OrdinalIgnoreCase)
            && FindProfile(trimmed) is not null)
        {
            _notifications.Show("Profile", $"A profile named “{trimmed}” already exists.", NotificationSeverity.Warning);
            return;
        }

        if (IsOperationRunning)
        {
            _notifications.Show("Profile", "Wait for the current operation to finish before renaming.", NotificationSeverity.Warning);
            return;
        }

        string oldName = item.Name;
        if (!SaveProfileChanges(() =>
            {
                item.Profile.Name = trimmed;
                Settings.ActiveProfileName = trimmed;
            }))
        {
            item.Profile.Name = oldName;
            return;
        }

        item.Refresh();
        if (_watchSession is WatchSessionState session
            && string.Equals(session.ProfileName, oldName, StringComparison.OrdinalIgnoreCase))
        {
            _watchSession = new WatchSessionState(session.Config)
            {
                ProfileName = trimmed,
                ArmedDlls = session.ArmedDlls
            };
            foreach (ProcessInstanceKey key in session.HandledInstances)
            {
                _watchSession.HandledInstances.Add(key);
            }

            foreach ((ProcessInstanceKey key, long ticks) in session.ReadySinceTicks)
            {
                _watchSession.ReadySinceTicks[key] = ticks;
            }

            foreach ((ProcessInstanceKey key, WatchManagedInstance managed) in session.ManagedInstances)
            {
                _watchSession.ManagedInstances[key] = managed;
            }
        }

        if (_pendingArm is PendingWatchArm pending
            && string.Equals(pending.ProfileName, oldName, StringComparison.OrdinalIgnoreCase))
        {
            _pendingArm = pending with { ProfileName = trimmed };
        }

        OnPropertyChanged(nameof(ActiveProfileName));
        OnPropertyChanged(nameof(ProfileNames));
    }

    [RelayCommand(CanExecute = nameof(CanDeleteSelectedProfile))]
    public void DuplicateSelectedProfile()
    {
        InjectionProfile? source = SelectedProfileItem?.Profile;
        if (source is null)
        {
            _notifications.Show("Profile", "Select a profile to duplicate.", NotificationSeverity.Warning);
            return;
        }

        string name = ProfilePolicy.UniqueName(Settings.Profiles, source.Name + " copy");
        InjectionProfile copy = new()
        {
            Name = name,
            Dlls = source.Dlls.Select(entry => new DllEntrySetting { Path = entry.Path, IsChecked = entry.IsChecked }).ToList(),
            Watch = source.Watch is WatchConfig watch
                ? new WatchConfig { Target = watch.Target, Trigger = watch.Trigger, DelayMs = watch.DelayMs }
                : null
        };
        Settings.Profiles.Add(copy);
        AddProfileItem(copy);
        SelectProfileByName(name);
        SaveSettings();
    }

    [RelayCommand(CanExecute = nameof(CanDeleteSelectedProfile))]
    public void DeleteSelectedProfile()
    {
        ProfileListItem? item = SelectedProfileItem;
        if (item is null)
        {
            _notifications.Show("Profile", "Select a profile to delete.", NotificationSeverity.Warning);
            return;
        }

        if (IsProfileArmed(item.Name))
        {
            StopWatch();
        }

        var profile = item.Profile;
        if (!SaveProfileChanges(() =>
            {
                Settings.Profiles.Remove(profile);
                Settings.ActiveProfileName = Settings.Profiles.FirstOrDefault()?.Name;
            }))
        {
            // Keep the row for retry. A stale window may still withdraw its own
            // grants without deleting another window's newer profile edits.
            if (profile.RememberAutoLoad && _settingsService.RevokeConsent(profile.Name))
                ClearRememberedAutoLoad(profile);
            if (profile.FollowSignedDemos && _settingsService.RevokeConsent(profile.Name, followDemos: true))
            {
                profile.FollowSignedDemos = false;
                OnPropertyChanged(nameof(SelectedProfileFollowSignedDemos));
            }

            return;
        }

        ProfileItems.Remove(item);
        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(ProfileNames));
        SelectProfileByName(ProfileItems.FirstOrDefault()?.Name);
    }

    public void SaveManualDllsAsProfile(string? name)
    {
        string trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            _notifications.Show("Profile", "Enter a profile name.", NotificationSeverity.Warning);
            return;
        }

        InjectionProfile? profile = FindProfile(trimmed);
        if (profile is null)
        {
            profile = new InjectionProfile { Name = trimmed };
            Settings.Profiles.Add(profile);
            AddProfileItem(profile);
        }
        else
        {
            profile.Name = trimmed;
        }

        bool watched = IsProfileArmed(profile.Name);
        profile.Dlls = CurrentDllEntries(DllItems);
        profile.Watch = CaptureWatchConfig();
        profile.RememberAutoLoad = false;
        if (watched)
        {
            StopWatch();
        }

        RefreshProfileItem(profile);
        SelectProfileByName(profile.Name);
        SaveSettings(profile.Name);
    }

    public int AddProfileDlls(IEnumerable<string> paths)
    {
        if (SelectedProfileItem is null)
        {
            return 0;
        }

        int added = 0;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || Contains(ProfileDllItems, path))
            {
                continue;
            }

            AddDllItem(ProfileDllItems, path, isChecked: true, OnProfileDllItemPropertyChanged);
            added++;
        }

        if (added > 0)
        {
            PersistSelectedProfileDlls();
            OnProfileEdited();
        }

        return added;
    }

    [RelayCommand]
    public void RemoveSelectedProfileDll()
    {
        if (SelectedProfileDll is { } selected && ProfileDllItems.Remove(selected))
        {
            selected.PropertyChanged -= OnProfileDllItemPropertyChanged;
            SelectedProfileDll = null;
            PersistSelectedProfileDlls();
            OnProfileEdited();
        }
    }

    public void SetSelectedProfileTarget(string? path)
    {
        SelectedProfileTarget = path?.Trim() ?? "";
    }

    public Task RestoreRememberedWatchAsync() => RestoreRememberedWatchAsync(null);

    private Task RestoreRememberedWatchAsync(IReadOnlyList<ProcessInfo>? baseline)
    {
        InjectionProfile? profile = Settings.Profiles.FirstOrDefault(candidate => candidate.RememberAutoLoad);
        if (profile is null || !ProfilePolicy.CanRememberAutoLoad(profile))
        {
            return Task.CompletedTask;
        }

        SelectProfileByName(profile.Name);
        return ArmProfileAsync(restoring: true, baseline);
    }

    [RelayCommand(CanExecute = nameof(CanUseSelectedProfile))]
    private Task ArmSelectedProfileWatchAsync() => ArmProfileAsync(restoring: false);

    private Task ArmProfileAsync(bool restoring, IReadOnlyList<ProcessInfo>? baseline = null)
    {
        InjectionProfile? profile = SelectedProfileItem?.Profile;
        WatchConfig? watch = profile?.Watch;
        if (profile is null || watch is null || string.IsNullOrWhiteSpace(watch.Target))
        {
            _notifications.Show("Watch", "Choose an executable to watch.", NotificationSeverity.Warning);
            return Task.CompletedTask;
        }

        IReadOnlyList<string> dlls = CheckedProfileDllPaths();
        if (dlls.Count == 0)
        {
            _notifications.Show("Watch", "Check at least one DLL.", NotificationSeverity.Warning);
            return Task.CompletedTask;
        }

        void Queue() => QueueArm(watch, dlls, profile.Name, baseline);
        if (!restoring)
        {
            Queue();
        }
        else if (!_settingsService.TryQueueRemembered(profile, Queue))
        {
            _notifications.Show("Watch", "Could not verify saved settings. Reopen Manager before restoring auto-load.",
                NotificationSeverity.Warning);
            return Task.CompletedTask;
        }

        return RunRefreshAsync(userInitiated: true);
    }

    [RelayCommand(CanExecute = nameof(CanUseSelectedProfile))]
    private async Task InjectProfileIntoRunningTargetAsync()
    {
        InjectionProfile? profile = SelectedProfileItem?.Profile;
        if (profile?.Watch is not WatchConfig watch || string.IsNullOrWhiteSpace(watch.Target))
        {
            _notifications.Show("Profile", "Choose a target executable first.", NotificationSeverity.Warning);
            return;
        }

        IReadOnlyList<string> dlls = CheckedProfileDllPaths();
        if (dlls.Count == 0)
        {
            _notifications.Show("Profile", "Check at least one DLL.", NotificationSeverity.Warning);
            return;
        }

        IsOperationRunning = true;
        try
        {
            await RunRefreshAsync(userInitiated: true);
            ProcessInfo[] matches = _processes.Where(process => process.CreationTime is not null
                && WatchPolicy.MatchesTarget(process, watch.Target)).ToArray();
            ProcessInfo? target = matches.Length switch
            {
                0 => null,
                1 => matches[0],
                _ when ChooseRunningTargetAsync is { } chooser => await chooser(matches),
                _ => matches.FirstOrDefault(process => process == SelectedProcess)
            };
            if (target is null)
            {
                _notifications.Show("Profile", matches.Length == 0
                    ? "Start the target application and try again."
                    : "Select which running instance to inject into.",
                    NotificationSeverity.Warning);
                return;
            }

            WatchSessionState? session = IsProfileArmed(profile.Name) ? _watchSession : null;
            await InjectConfiguredDllsAsync(target, dlls, session, automatic: false);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    private bool CanDeleteSelectedProfile()
    {
        return SelectedProfileItem is not null;
    }

    private bool CanUseSelectedProfile()
    {
        return !IsOperationRunning && SelectedProfileItem is not null;
    }

    partial void OnSelectedProfileItemChanged(ProfileListItem? value)
    {
        LoadProfileEditor(value?.Profile);
        if (!_suppressProfileApply)
        {
            SaveSettings();
        }
    }

    partial void OnSelectedProfileTargetChanged(string value)
    {
        _ = value;
        OnProfileEdited();
    }

    partial void OnSelectedProfileTriggerChanged(WatchTrigger value)
    {
        _ = value;
        OnProfileEdited();
    }

    partial void OnSelectedProfileDelayMsChanged(int value)
    {
        int clamped = WatchPolicy.ClampDelayMs(value);
        if (clamped != value)
        {
            SelectedProfileDelayMs = clamped;
            return;
        }

        OnProfileEdited();
    }

    private void SelectProfileByName(string? name)
    {
        ProfileListItem? match = string.IsNullOrWhiteSpace(name)
            ? null
            : ProfileItems.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (!ReferenceEquals(SelectedProfileItem, match))
        {
            SelectedProfileItem = match;
            return;
        }

        LoadProfileEditor(match?.Profile);
    }

    private void AddProfileItem(InjectionProfile profile)
    {
        ProfileItems.Add(new ProfileListItem(profile) { IsArmed = IsProfileArmed(profile.Name) });
        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(ProfileNames));
        DeleteSelectedProfileCommand.NotifyCanExecuteChanged();
    }

    private void LoadProfileList()
    {
        ProfileItems.Clear();
        foreach (InjectionProfile profile in Settings.Profiles)
        {
            if (!string.IsNullOrWhiteSpace(profile.Name))
            {
                ProfileItems.Add(new ProfileListItem(profile));
            }
        }

        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(ProfileNames));
        SelectProfileByName(Settings.ActiveProfileName);
        RefreshProfileWatchState();
    }

    private void LoadProfileEditor(InjectionProfile? profile)
    {
        _suppressProfileApply = true;
        try
        {
            ClearDllItems(ProfileDllItems, OnProfileDllItemPropertyChanged);
            SelectedProfileDll = null;
            if (profile is null)
            {
                SelectedProfileTarget = "";
                SelectedProfileTrigger = WatchTrigger.WaitForWindow;
                SelectedProfileDelayMs = 0;
            }
            else
            {
                LoadDllEntries(ProfileDllItems, profile.Dlls, OnProfileDllItemPropertyChanged);
                if (profile.Watch is WatchConfig watch && !string.IsNullOrWhiteSpace(watch.Target))
                {
                    SelectedProfileTarget = watch.Target;
                    SelectedProfileTrigger = Enum.IsDefined(watch.Trigger) ? watch.Trigger : WatchTrigger.WaitForWindow;
                    SelectedProfileDelayMs = WatchPolicy.ClampDelayMs(watch.DelayMs);
                }
                else
                {
                    SelectedProfileTarget = "";
                    SelectedProfileTrigger = WatchTrigger.WaitForWindow;
                    SelectedProfileDelayMs = 0;
                }
            }
        }
        finally
        {
            _suppressProfileApply = false;
        }

        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(SelectedProfileFollowSignedDemos));
        OnPropertyChanged(nameof(ActiveProfileName));
        OnPropertyChanged(nameof(SelectedProfileRememberAutoLoad));
        OnPropertyChanged(nameof(IsSelectedProfileWatched));
        UpdateProfileDllSelectionSummary();
        DeleteSelectedProfileCommand.NotifyCanExecuteChanged();
        DuplicateSelectedProfileCommand.NotifyCanExecuteChanged();
        ArmSelectedProfileWatchCommand.NotifyCanExecuteChanged();
        InjectProfileIntoRunningTargetCommand.NotifyCanExecuteChanged();
    }

    private void PersistSelectedProfileDlls()
    {
        if (SelectedProfileItem is null)
        {
            return;
        }

        SelectedProfileItem.Profile.Dlls = CurrentDllEntries(ProfileDllItems);
        UpdateProfileDllSelectionSummary();
    }

    private void PersistSelectedProfileWatch()
    {
        if (SelectedProfileItem is null)
        {
            return;
        }

        string target = SelectedProfileTarget.Trim();
        SelectedProfileItem.Profile.Watch = string.IsNullOrWhiteSpace(target)
            ? null
            : new WatchConfig
            {
                Target = target,
                Trigger = SelectedProfileTrigger,
                DelayMs = WatchPolicy.ClampDelayMs(SelectedProfileDelayMs)
            };
        SelectedProfileItem.Refresh();
    }

    private void SetSelectedProfileRememberAutoLoad(bool value)
    {
        InjectionProfile? profile = SelectedProfileItem?.Profile;
        if (profile is null)
        {
            OnPropertyChanged(nameof(SelectedProfileRememberAutoLoad));
            return;
        }

        if (value == profile.RememberAutoLoad)
        {
            return;
        }

        var previous = Settings.Profiles.FirstOrDefault(p => p.RememberAutoLoad);
        if (value)
        {
            PersistSelectedProfileWatch();
            PersistSelectedProfileDlls();
            if (!ProfilePolicy.CanRememberAutoLoad(profile))
            {
                OnPropertyChanged(nameof(SelectedProfileRememberAutoLoad));
                _notifications.Show("Profile", "Choose a target executable and check at least one DLL first.",
                    NotificationSeverity.Warning);
                return;
            }

            foreach (InjectionProfile other in Settings.Profiles)
            {
                other.RememberAutoLoad = false;
            }

            profile.RememberAutoLoad = true;
        }
        else
        {
            profile.RememberAutoLoad = false;
        }

        _rememberPreferenceVersion++;
        foreach (ProfileListItem item in ProfileItems)
        {
            item.Refresh();
        }

        if (!SaveSettings(value ? null : profile.Name))
        {
            profile.RememberAutoLoad = !value;
            if (previous is not null)
            {
                previous.RememberAutoLoad = true;
                RefreshProfileItem(previous);
            }

            SelectedProfileItem?.Refresh();
        }

        OnPropertyChanged(nameof(SelectedProfileRememberAutoLoad));
    }

    private void OnProfileEdited()
    {
        if (_suppressProfileApply || SelectedProfileItem is null)
        {
            return;
        }

        PersistSelectedProfileWatch();
        PersistSelectedProfileDlls();
        InjectionProfile profile = SelectedProfileItem.Profile;
        bool watched = IsProfileArmed(profile.Name);
        bool remembered = profile.RememberAutoLoad;
        if (remembered)
        {
            profile.RememberAutoLoad = false;
            SelectedProfileItem.Refresh();
            OnPropertyChanged(nameof(SelectedProfileRememberAutoLoad));
        }

        if (watched)
        {
            StopWatch();
        }

        SaveSettings(remembered ? profile.Name : null);
        UpdateProfileDllSelectionSummary();
    }

    private void OnProfileDllItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DllItem.IsChecked))
        {
            return;
        }

        PersistSelectedProfileDlls();
        OnProfileEdited();
    }

    private void RefreshProfileItem(InjectionProfile profile)
    {
        ProfileListItem? item = ProfileItems.FirstOrDefault(candidate => ReferenceEquals(candidate.Profile, profile)
            || string.Equals(candidate.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        item?.Refresh();
        if (ReferenceEquals(SelectedProfileItem?.Profile, profile)
            || string.Equals(SelectedProfileItem?.Name, profile.Name, StringComparison.OrdinalIgnoreCase))
        {
            if (!ReferenceEquals(SelectedProfileItem?.Profile, profile) && item is not null)
            {
                LoadProfileEditor(profile);
            }
            else
            {
                OnPropertyChanged(nameof(SelectedProfileRememberAutoLoad));
                SelectedProfileItem?.Refresh();
            }
        }
    }

    private void RefreshProfileWatchState()
    {
        foreach (ProfileListItem item in ProfileItems)
        {
            item.IsArmed = IsProfileArmed(item.Name);
        }

        OnPropertyChanged(nameof(IsSelectedProfileWatched));
        ArmSelectedProfileWatchCommand.NotifyCanExecuteChanged();
        InjectProfileIntoRunningTargetCommand.NotifyCanExecuteChanged();
    }

    private bool IsProfileArmed(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (_watchSession?.ProfileName is string armed
            && string.Equals(armed, name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return _pendingArm?.ProfileName is string pending
               && string.Equals(pending, name, StringComparison.OrdinalIgnoreCase);
    }

    private IReadOnlyList<string> CheckedProfileDllPaths()
    {
        RefreshDllInspections(ProfileDllItems);
        return [.. ProfileDllItems.Where(item => item.IsChecked && item.FileStatus == DllFileStatus.Ok).Select(item => item.Path)];
    }

    private void UpdateProfileDllSelectionSummary()
    {
        if (ProfileDllItems.Count == 0)
        {
            ProfileDllSelectionSummary = "Add DLLs to this profile.";
            return;
        }

        int checkedCount = ProfileDllItems.Count(item => item.IsChecked);
        ProfileDllSelectionSummary = $"{checkedCount} checked.";
    }

    private void ClearRememberedAutoLoad(InjectionProfile profile)
    {
        if (!profile.RememberAutoLoad)
        {
            return;
        }

        profile.RememberAutoLoad = false;
        RefreshProfileItem(profile);
        if (string.Equals(SelectedProfileItem?.Name, profile.Name, StringComparison.OrdinalIgnoreCase))
        {
            OnPropertyChanged(nameof(SelectedProfileRememberAutoLoad));
        }
    }
}
