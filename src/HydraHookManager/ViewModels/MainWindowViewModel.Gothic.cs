using System.IO;
using CommunityToolkit.Mvvm.Input;
using HydraHookManager.Models;
using HydraHookManager.Services;
using Microsoft.Extensions.Logging;

namespace HydraHookManager.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal const string GothicExecutableName = "G1R-Win64-Shipping.exe";
    internal const string LocksmithDllName = "HydraHook-Locksmith.dll";
    private const string GothicTitle = "Gothic 1 Remake";
    private const string GothicLocksmithConflict = "A different Locksmith DLL is already loaded. Eject it before loading this copy.";

    public string GothicExecutablePath => Settings.Gothic.ExecutablePath ?? "";
    public string GothicLocksmithPath
    {
        get
        {
            if (Settings.Gothic.LocksmithPath is string selected)
            {
                return selected;
            }

            if (Settings.DemoToolsPath is string directory
                && File.Exists(Path.Combine(directory, LocksmithDllName)))
            {
                return Path.Combine(directory, LocksmithDllName);
            }

            return Path.Combine(AppContext.BaseDirectory, "Profiles", "Gothic", LocksmithDllName);
        }
    }

    public bool RememberGothicAutoLoad
    {
        get => Settings.Gothic.RememberAutoLoad;
        set
        {
            if (value == Settings.Gothic.RememberAutoLoad)
            {
                return;
            }

            if (value)
            {
                if (GetGothicWatch()?.GothicLocksmithPath is not string approvedDll)
                {
                    OnPropertyChanged();
                    return;
                }

                Settings.Gothic.LocksmithPath = approvedDll;
                OnPropertyChanged(nameof(GothicLocksmithPath));
            }

            Settings.Gothic.RememberAutoLoad = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool SetGothicExecutable(string path)
    {
        if (!IsGothicExecutable(path))
        {
            ReportGothic("Choose G1R-Win64-Shipping.exe from the game's G1R/Binaries/Win64 folder.");
            return false;
        }

        Settings.Gothic.ExecutablePath = path;
        OnPropertyChanged(nameof(GothicExecutablePath));
        GothicPathsChanged();
        return true;
    }

    public bool SetGothicLocksmith(string path)
    {
        if (!IsValidLocksmith(path))
        {
            ReportGothic("Choose a valid x64 HydraHook-Locksmith.dll.");
            return false;
        }

        Settings.Gothic.LocksmithPath = path;
        OnPropertyChanged(nameof(GothicLocksmithPath));
        GothicPathsChanged();
        return true;
    }

    private void GothicPathsChanged()
    {
        // Consent is tied to the executable and DLL that the player chose.
        if (IsGothicWatchSelected)
        {
            StopWatch();
        }

        RememberGothicAutoLoad = false;
        SaveSettings();
    }

    private bool IsGothicWatchSelected =>
        (_pendingArm ?? _watchSession?.Config)?.GothicLocksmithPath is not null;

    public Task RestoreGothicWatchAsync()
    {
        return RememberGothicAutoLoad ? EnableGothicAutoLoadAsync() : Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanRunInjector))]
    private Task EnableGothicAutoLoadAsync()
    {
        WatchConfig? config = GetGothicWatch();
        if (config is null)
        {
            return Task.CompletedTask;
        }

        StopWatch();
        _pendingArm = config;
        return RunRefreshAsync(userInitiated: true);
    }

    [RelayCommand(CanExecute = nameof(CanRunInjector))]
    private async Task LoadIntoCurrentGothicAsync()
    {
        IsOperationRunning = true;
        try
        {
            await RunRefreshAsync(userInitiated: true);
            WatchConfig? config = GetGothicWatch();
            if (config is null)
            {
                return;
            }

            ProcessInfo[] games = _processes.Where(p => IsReadyGothic(p)
                && WatchPolicy.MatchesTarget(p, config.Target)).ToArray();
            ProcessInfo? game = games.Length == 1 ? games[0] : games.FirstOrDefault(p => p == SelectedProcess);
            if (game is null)
            {
                ReportGothic(games.Length == 0 ? "Open Gothic and wait for its game window."
                    : "Select the Gothic window to load Locksmith into.");
                return;
            }

            WatchSessionState? session = _watchSession;
            if (session?.Config.GothicLocksmithPath is not string dll
                || !ModuleInspectionPolicy.SameModulePath(dll, config.GothicLocksmithPath!)
                || !WatchPolicy.MatchesTarget(game, session.Config.Target))
            {
                session = null;
            }

            await LoadGothicLocksmithAsync(game, config.GothicLocksmithPath!, session, automatic: false);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    private WatchConfig? GetGothicWatch()
    {
        string executable = GothicExecutablePath;
        if (!IsGothicExecutable(executable))
        {
            string?[] runningPaths = _processes.Where(IsReadyGothic).Select(p => p.ExePath)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (runningPaths is not [string detected])
            {
                ReportGothic("Open Gothic to detect its install or choose the game executable.");
                return null;
            }

            executable = detected;
            Settings.Gothic.ExecutablePath = detected;
            OnPropertyChanged(nameof(GothicExecutablePath));
            SaveSettings();
        }

        string locksmith = GothicLocksmithPath;
        if (!IsValidLocksmith(locksmith))
        {
            ReportGothic("Choose a valid x64 HydraHook-Locksmith.dll first.");
            return null;
        }

        return new WatchConfig
        {
            Target = executable,
            Trigger = WatchTrigger.WaitForWindow,
            GothicLocksmithPath = locksmith
        };
    }

    private async Task LoadGothicLocksmithAsync(
        ProcessInfo game, string path, WatchSessionState? session, bool automatic)
    {
        void Report(string message, NotificationSeverity severity = NotificationSeverity.Warning)
        {
            if (session is not null)
            {
                ReportWatch(session, message, message, severity);
            }
            else
            {
                ReportGothic(message, severity);
            }
        }

        try
        {
            if (!IsReadyGothic(game) || !IsValidLocksmith(path))
            {
                Report("The Gothic window or the configured Locksmith DLL is unavailable.");
                return;
            }

            ModuleScanResult scan = await _moduleScanner.ScanProcessAsync(game.Id, game.CreationTime);
            if (automatic && !ReferenceEquals(_watchSession, session))
            {
                return;
            }

            if (scan.AccessState != ProcessAccessState.Accessible || game.CreationTime is not long expected
                || !_processService.TryGetProcessCreationTime(game.Id, out long actual) || actual != expected)
            {
                Report("Could not verify the running Gothic process. Refresh and try again.");
                return;
            }

            if (WatchPolicy.HasDifferentCopy(scan.Modules, path))
            {
                Report(GothicLocksmithConflict);
                return;
            }

            foreach (LoadedModuleInfo loaded in scan.Modules)
            {
                if (ModuleInspectionPolicy.SameModulePath(loaded.FullPath, path))
                {
                    if (TryFindRehookModule(scan, path, out nuint moduleBase))
                    {
                        bool resumed = _engineState.TrySignalRehook(game.Id, moduleBase);
                        Report(resumed ? "Locksmith resumed." : "Locksmith is loaded but could not resume.",
                            resumed ? NotificationSeverity.Success : NotificationSeverity.Warning);
                        return;
                    }

                    bool stopped = scan.EngineStates?.TryGetValue(loaded.BaseAddress, out EngineStatusSnapshot status) == true
                        && status.IsStoppedLike;
                    Report(stopped ? "Locksmith is mapped but its engine has stopped. Eject it before reloading."
                            : "Locksmith is already loaded.",
                        stopped ? NotificationSeverity.Warning : NotificationSeverity.Success);
                    return;
                }

            }

            InjectResult result = await _injectorService.InjectAsync(game.Id, is64Bit: true, [path]);
            if (!result.Success)
            {
                Report(BuildMessage(result), NotificationSeverity.Error);
                return;
            }

            RememberInjection(game, [path], eject: false);
            if (session is not null)
            {
                session.HandledInstances.Add(game.InstanceKey);
                WatchPolicy.RememberManagedInjection(session, game, [path]);
            }

            StartModuleScan(forceAll: false, forceKey: game.InstanceKey);
            Report("Locksmith loaded. Open a lock to see hints.", NotificationSeverity.Success);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not load the Gothic Locksmith profile");
            Report(ex.Message, NotificationSeverity.Error);
        }
    }

    private void ReportGothic(string message, NotificationSeverity severity = NotificationSeverity.Warning)
    {
        _notifications.Show(GothicTitle, message, severity);
    }

    private bool IsValidLocksmith(string path)
    {
        return Path.IsPathFullyQualified(path)
            && string.Equals(Path.GetFileName(path), LocksmithDllName, StringComparison.OrdinalIgnoreCase)
            && _dllInspector.Inspect(path) is { Architecture: DllArchitecture.X64, Status: DllFileStatus.Ok };
    }

    internal static bool IsGothicExecutable(string? path)
    {
        return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
            && path.Replace('/', '\\').EndsWith(
                @"\G1R\Binaries\Win64\G1R-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReadyGothic(ProcessInfo process) =>
        process.HasWindow && process.CreationTime is not null && ProcessListPolicy.Is64Bit(process)
        && IsGothicExecutable(process.ExePath);
}
