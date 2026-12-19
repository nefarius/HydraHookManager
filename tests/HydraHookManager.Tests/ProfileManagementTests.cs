using HydraHookManager.Models;
using HydraHookManager.Services;
using HydraHookManager.ViewModels;
using System.IO;

namespace HydraHookManager.Tests;

public class ProfileManagementTests
{
    private const string Game = @"C:\Games\game.exe";
    private const string Dll = @"C:\Tools\HydraHook-FPS.dll";
    private readonly FakeProcessService _processes = new();
    private readonly FakeSettingsService _settings = new();
    private readonly FakeInjectorService _injector = new();
    private readonly FakeInjectionStateService _ledger = new();
    private readonly FakeModuleScanner _scanner = new();
    private readonly FakeNotificationService _notifications = new();
    private readonly FakeDllInspector _dlls = new();

    private MainWindowViewModel CreateViewModel() => new(
        _processes, _injector, _settings, new FakeElevationService(), new FakeUpdateCheckService(),
        _notifications, _scanner, _ledger, _dlls, new EngineStateService());

    private ProcessInfo AddGame(int id, string path = Game, string? window = "Game")
    {
        ProcessInfo process = TestData.Process(id, "game", window: window, exePath: path);
        _processes.Processes.Add(process);
        _processes.LiveCreationTimes[id] = process.CreationTime!.Value;
        return process;
    }

    private async Task<MainWindowViewModel> MinimizedWatchAsync()
    {
        MainWindowViewModel vm = CreateViewModel();
        vm.CreateProfile("Watch");
        vm.SetSelectedProfileTarget(Game);
        vm.AddProfileDlls([Dll]);
        await vm.ArmSelectedProfileWatchCommand.ExecuteAsync(null);
        vm.SetMinimized(true);
        _scanner.Calls.Clear();
        return vm;
    }

    [Theory]
    [InlineData("game.exe", "game.exe", null)]
    [InlineData("game.exe.exe", "game.exe", @"C:\Games\game.exe.exe")]
    public void Minimized_prefilter_retains_both_filename_matches(string target, string displayName, string? path)
    {
        var row = TestData.Process(42, displayName, exePath: path);
        Assert.True(WatchPolicy.MatchesTarget(row, target));
        Assert.True(ProcessService.MayMatchWatch(displayName, WatchPolicy.ExecutableKey(target)));
        Assert.False(ProcessService.MayMatchWatch("unrelated", WatchPolicy.ExecutableKey(target)));
    }

    [Fact]
    public async Task Minimized_idle_ticks_skip_full_scans_and_restore_refreshes_the_list()
    {
        for (int id = 1; id <= 187; id++)
        {
            _processes.Processes.Add(TestData.Process(id, "helper", window: "Other"));
        }

        var vm = await MinimizedWatchAsync();
        int calls = _processes.GetCalls;
        int icons = _processes.IconCalls;
        _processes.Processes.Clear();
        for (int tick = 0; tick < 12; tick++)
        {
            await vm.RefreshIfIdleAsync();
        }

        Assert.Equal(12, _processes.WatchCalls);
        Assert.Equal(calls, _processes.GetCalls);
        Assert.Equal(icons, _processes.IconCalls);
        Assert.Empty(_scanner.Calls);
        Assert.Equal(187, vm.CurrentProcesses.Count);
        vm.SetMinimized(false);
        await vm.RefreshIfIdleAsync();
        Assert.Equal(calls + 1, _processes.GetCalls);
        Assert.Empty(vm.CurrentProcesses);
    }

    [Fact]
    public async Task Minimized_watch_ignores_seeded_and_wrong_path_and_monitors_new_window()
    {
        AddGame(10);
        var vm = await MinimizedWatchAsync();
        AddGame(11, @"C:\Other\game.exe");
        var game = AddGame(12, window: null);
        await vm.RefreshIfIdleAsync();
        Assert.Empty(_injector.Calls);
        Assert.Empty(_scanner.Calls);
        game.HasWindow = true;
        await vm.RefreshIfIdleAsync();
        Assert.Equal(12, Assert.Single(_injector.Calls).ProcessId);
        _scanner.Calls.Clear();
        await vm.RefreshIfIdleAsync();
        Assert.Equal(12, Assert.Single(_scanner.Calls).ProcessId);
        Assert.Single(_injector.Calls);
    }

    [Theory]
    [InlineData(WatchTrigger.OnLaunch, true)]
    [InlineData(WatchTrigger.WaitForWindow, false)]
    public async Task Slow_monitor_does_not_block_another_launch(WatchTrigger trigger, bool sameTick)
    {
        var vm = CreateViewModel();
        vm.AddDlls([Dll]);
        vm.ArmWatch(new WatchConfig { Target = Game, Trigger = trigger });
        vm.SetMinimized(true);
        AddGame(12);
        await vm.RefreshIfIdleAsync();
        Assert.Single(_injector.Calls);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scanner.Hold = gate.Task;
        _scanner.HoldProcessId = 12;
        if (sameTick)
            AddGame(13);
        Task monitoring = vm.RefreshIfIdleAsync();
        if (!sameTick)
        {
            Assert.False(monitoring.IsCompleted);
            AddGame(13);
            await vm.RefreshIfIdleAsync();
        }

        Assert.Equal([12, 13], _injector.Calls.Select(call => call.ProcessId));
        gate.SetResult();
        await monitoring;
    }

    [Fact]
    public async Task Restore_preserves_direct3d_delay_while_fresh_scan_is_pending()
    {
        var vm = CreateViewModel();
        vm.AddDlls([Dll]);
        vm.ArmWatch(new WatchConfig { Target = Game, Trigger = WatchTrigger.WaitForDirect3D, DelayMs = 100 });
        vm.SetMinimized(true);
        AddGame(12, window: null);
        _scanner.Result = new ModuleScanResult(ProcessAccessState.Accessible, [], "D3D11");
        await vm.RefreshIfIdleAsync();
        Assert.Empty(_injector.Calls);
        await Task.Delay(150);

        // A full enumeration supplies a new row without the minimized graphics value.
        _processes.Processes.Clear();
        AddGame(12, window: null);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scanner.Hold = gate.Task;
        _scanner.HoldNextOnly = true;
        vm.SetMinimized(false);
        await vm.RefreshIfIdleAsync();
        Assert.Equal(12, Assert.Single(_injector.Calls).ProcessId);
        gate.SetResult();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_discards_minimized_observations_before_restore(bool finishScanAfterRecovery)
    {
        var vm = await MinimizedWatchAsync();
        AddGame(12);
        await vm.RefreshIfIdleAsync();
        Assert.Single(_injector.Calls);
        await vm.RefreshIfIdleAsync(); // First missing observation starts the grace period.
        var recovery = new TaskCompletionSource<InjectResult>();
        _injector.InjectGate = recovery.Task;
        await Task.Delay(WatchPolicy.RecoveryGraceMs + 100);
        await vm.RefreshIfIdleAsync();
        Assert.True(vm.IsOperationRunning);
        Assert.Equal(2, _injector.Calls.Count);

        await Task.Delay((int)ModuleInspectionPolicy.MonitorThrottleTicks + 100);
        var scan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scanner.Hold = scan.Task;
        int previous = _scanner.Calls.Count;
        Task poll = vm.RefreshIfIdleAsync();
        Assert.Equal(previous + 1, _scanner.Calls.Count);
        if (!finishScanAfterRecovery)
        {
            scan.SetResult();
            await poll;
        }

        recovery.SetResult(_injector.Result);
        for (int attempt = 0; vm.IsOperationRunning && attempt < 100; attempt++)
        {
            await Task.Delay(10);
        }

        Assert.False(vm.IsOperationRunning);
        scan.TrySetResult();
        await poll;

        // Restore reconciles before the first fresh full scan finishes.
        var fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scanner.Hold = fresh.Task;
        vm.SetMinimized(false);
        await vm.RefreshIfIdleAsync();
        Assert.Equal(12, Assert.Single(_ledger.Current.Entries).ProcessId);
        Assert.Equal(2, _injector.Calls.Count);
        vm.SetMinimized(true);
        fresh.SetResult();
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("disarm")]
    [InlineData("close")]
    public async Task Restore_disarm_or_close_cancels_pending_poll(string action)
    {
        var vm = await MinimizedWatchAsync();
        AddGame(20);
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _processes.Hold = gate.Task;
        Task pending = vm.RefreshIfIdleAsync();
        await vm.RefreshIfIdleAsync();
        Assert.Equal(1, _processes.WatchCalls);
        if (action == "close")
            vm.CancelPendingWork();
        else if (action == "restore")
            vm.SetMinimized(false);
        else
            vm.DisarmWatch();
        gate.SetResult();
        await pending;
        Assert.Empty(_injector.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restore_retries_manual_verification_with_auto_refresh_off(bool scanStarted)
    {
        var vm = CreateViewModel();
        vm.IsAutoRefreshEnabled = false;
        AddGame(31);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (scanStarted)
            _scanner.Hold = gate.Task;
        else
            _processes.Hold = gate.Task;

        Task refresh = vm.RefreshAsync();
        Assert.Equal(scanStarted, _scanner.Calls.Count > 0);
        vm.SetMinimized(true);
        gate.SetResult();
        await refresh;
        _scanner.Hold = null;
        _scanner.Calls.Clear();
        vm.SetMinimized(false);
        Assert.Equal(31, Assert.Single(_scanner.Calls).ProcessId);
        vm.SetMinimized(true);
        vm.SetMinimized(false);
        Assert.Single(_scanner.Calls);
    }

    [Fact]
    public async Task Inject_into_running_target_loads_only_the_profile_dlls()
    {
        _settings.Current.DllPaths = [@"C:\Tools\other.dll"];
        AddGame(4, path: @"C:\Other\helper.exe", window: null);
        AddGame(12);
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("FPS");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);

        await viewModel.InjectProfileIntoRunningTargetCommand.ExecuteAsync(null);

        var call = Assert.Single(_injector.Calls);
        Assert.Equal(12, call.ProcessId);
        Assert.Equal([Dll], call.Dlls);
        Assert.Equal(@"C:\Tools\other.dll", Assert.Single(viewModel.DllItems).Path);
    }

    [Fact]
    public async Task Remembered_watch_skips_running_game_and_rejects_a_different_install()
    {
        _settings.Current.Profiles =
        [
            new InjectionProfile
            {
                Name = "FPS",
                Dlls = [new DllEntrySetting { Path = Dll, IsChecked = true }],
                Watch = new WatchConfig { Target = Game, Trigger = WatchTrigger.WaitForWindow },
                RememberAutoLoad = true
            }
        ];
        _settings.Current.ActiveProfileName = "FPS";
        AddGame(12);
        MainWindowViewModel viewModel = CreateViewModel();

        await viewModel.RestoreRememberedWatchAsync();
        Assert.True(viewModel.IsWatchArmed);
        AddGame(14, path: @"E:\Other\game.exe");
        await viewModel.RefreshAsync();
        Assert.Empty(_injector.Calls);

        AddGame(15);
        await viewModel.RefreshAsync();
        Assert.Equal(15, Assert.Single(_injector.Calls).ProcessId);

        viewModel.DisarmWatch();
        Assert.False(viewModel.SelectedProfileRememberAutoLoad);
        MainWindowViewModel restarted = CreateViewModel();
        await restarted.RestoreRememberedWatchAsync();
        Assert.False(restarted.IsWatchArmed);
    }

    [Fact]
    public async Task Disarming_a_pending_remembered_watch_clears_auto_load()
    {
        TaskCompletionSource hold = new();
        _processes.Hold = hold.Task;
        _settings.Current.Profiles =
        [
            new InjectionProfile
            {
                Name = "FPS",
                Dlls = [new DllEntrySetting { Path = Dll, IsChecked = true }],
                Watch = new WatchConfig { Target = Game, Trigger = WatchTrigger.WaitForWindow },
                RememberAutoLoad = true
            }
        ];
        _settings.Current.ActiveProfileName = "FPS";
        MainWindowViewModel viewModel = CreateViewModel();

        Task restoring = viewModel.RestoreRememberedWatchAsync();
        await WaitUntilAsync(() => _processes.GetCalls > 0);
        viewModel.DisarmWatch();
        hold.SetResult();
        await restoring;

        Assert.False(viewModel.IsWatchArmed);
        Assert.False(viewModel.SelectedProfileRememberAutoLoad);
        _processes.Hold = null;
        MainWindowViewModel restarted = CreateViewModel();
        await restarted.RestoreRememberedWatchAsync();
        Assert.False(restarted.IsWatchArmed);
    }

    [Theory]
    [InlineData(Dll)]
    [InlineData(@"D:\Other\HydraHook-FPS.dll")]
    public async Task Current_game_does_not_duplicate_a_loaded_copy(string mappedPath)
    {
        AddGame(12);
        _scanner.Result = new ModuleScanResult(
            ProcessAccessState.Accessible, [new LoadedModuleInfo("HydraHook-FPS.dll", mappedPath, 1, 1)], "D3D12");
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("FPS");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);

        await viewModel.InjectProfileIntoRunningTargetCommand.ExecuteAsync(null);

        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public void Recovery_reports_conflict_once_and_keeps_attempts_for_after_it_clears()
    {
        ProcessInfo game = AddGame(12);
        WatchSessionState watch = new(new WatchConfig { Target = Game });
        WatchPolicy.RememberManagedInjection(watch, game, [Dll]);
        Dictionary<ProcessInstanceKey, ModuleScanResult> scans = new()
        {
            [game.InstanceKey] = new ModuleScanResult(ProcessAccessState.Accessible,
                [new LoadedModuleInfo("HydraHook-FPS.dll", @"D:\Other\HydraHook-FPS.dll", 1, 1)], "D3D12")
        };

        WatchRecoveryRequest? conflict = WatchPolicy.EvaluateRecoveryTick([game], scans, watch, 100);
        Assert.Equal(WatchRecoveryKind.ConflictingCopy, conflict?.Kind);
        Assert.Equal(0, conflict?.Attempt);
        Assert.Null(WatchPolicy.EvaluateRecoveryTick([game], scans, watch, 200));

        scans[game.InstanceKey] = new ModuleScanResult(ProcessAccessState.Accessible, [], "D3D12");
        Assert.Null(WatchPolicy.EvaluateRecoveryTick([game], scans, watch, 300));
        WatchRecoveryRequest? retry = WatchPolicy.EvaluateRecoveryTick(
            [game], scans, watch, 300 + WatchPolicy.RecoveryGraceMs);
        Assert.Equal(WatchRecoveryKind.Reinject, retry?.Kind);
        Assert.Equal(1, retry?.Attempt);
    }

    [Fact]
    public async Task Import_selects_the_profile_and_stops_a_running_watch_without_overwriting_a_name()
    {
        _settings.Current.DemoToolsPath = @"C:\Demos";
        _settings.Current.Profiles =
        [
            new InjectionProfile
            {
                Name = "FPS",
                Dlls = [new DllEntrySetting { Path = Dll, IsChecked = true }],
                Watch = new WatchConfig { Target = Game, Trigger = WatchTrigger.WaitForWindow },
                RememberAutoLoad = true
            }
        ];
        MainWindowViewModel viewModel = CreateViewModel();
        await viewModel.RestoreRememberedWatchAsync();
        Assert.True(viewModel.IsWatchArmed);
        PortableProfile portable = new()
        {
            Version = 1,
            Name = "Demo FPS",
            Tools = ["fps"],
            Watch = new WatchConfig { Target = "Game.exe" }
        };

        viewModel.ImportPortableProfile(portable);
        viewModel.ImportPortableProfile(portable);
        AddGame(12);
        await viewModel.RefreshAsync();

        Assert.Equal("Demo FPS", viewModel.ActiveProfileName);
        Assert.Equal("Game.exe", viewModel.SelectedProfileTarget);
        Assert.Equal(@"C:\Demos\HydraHook-FPS.dll", Assert.Single(viewModel.ProfileDllItems).Path);
        Assert.Equal(2, _settings.Current.Profiles.Count);
        Assert.False(viewModel.IsWatchArmed);
        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public void Saving_manual_dlls_does_not_replace_the_process_list()
    {
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.AddDlls([@"C:\a.dll", @"C:\b.dll"]);
        viewModel.DllItems[1].IsChecked = false;
        viewModel.ArmWatch(new WatchConfig { Target = Game, Trigger = WatchTrigger.WaitForWindow, DelayMs = 15 });

        viewModel.SaveManualDllsAsProfile("Alpha");

        Assert.Equal(["Alpha"], viewModel.ProfileNames);
        Assert.Equal([@"C:\a.dll", @"C:\b.dll"], viewModel.DllItems.Select(item => item.Path));
        Assert.Equal(@"C:\a.dll", Assert.Single(viewModel.ProfileDllItems, item => item.IsChecked).Path);
        Assert.Equal(Game, viewModel.SelectedProfileTarget);
        Assert.True(viewModel.IsWatchArmed);

        viewModel.CreateProfile("Beta");
        Assert.True(viewModel.IsWatchArmed);
        Assert.Equal([@"C:\a.dll", @"C:\b.dll"], viewModel.DllItems.Select(item => item.Path));
        Assert.Empty(viewModel.ProfileDllItems);
    }

    [Fact]
    public void Remember_auto_load_is_exclusive_and_clears_when_the_profile_changes()
    {
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("Alpha");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);
        viewModel.SelectedProfileRememberAutoLoad = true;
        Assert.True(viewModel.SelectedProfileRememberAutoLoad);

        viewModel.CreateProfile("Beta");
        viewModel.SetSelectedProfileTarget(@"C:\other.exe");
        viewModel.AddProfileDlls([@"C:\Tools\HydraHook-ImGui.dll"]);
        viewModel.SelectedProfileRememberAutoLoad = true;

        Assert.True(viewModel.SelectedProfileRememberAutoLoad);
        Assert.False(_settings.Current.Profiles.Single(profile => profile.Name == "Alpha").RememberAutoLoad);

        viewModel.SetSelectedProfileTarget(@"C:\changed.exe");
        Assert.False(viewModel.SelectedProfileRememberAutoLoad);
    }

    [Fact]
    public async Task Saving_manual_dlls_over_an_armed_profile_stops_its_watch()
    {
        AddGame(12);
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("Alpha");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);
        viewModel.SelectedProfileRememberAutoLoad = true;
        await viewModel.ArmSelectedProfileWatchCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsWatchArmed);

        viewModel.AddDlls([@"C:\other.dll"]);
        viewModel.SaveManualDllsAsProfile("Alpha");

        Assert.False(viewModel.IsWatchArmed);
        Assert.False(_settings.Current.Profiles.Single(profile => profile.Name == "Alpha").RememberAutoLoad);
        Assert.Equal(@"C:\other.dll", Assert.Single(viewModel.ProfileDllItems).Path);
    }

    [Fact]
    public async Task Rename_is_refused_while_an_operation_is_running()
    {
        TaskCompletionSource<InjectResult> gate = new();
        _injector.InjectGate = gate.Task;
        AddGame(12);
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("Alpha");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);

        Task running = viewModel.InjectProfileIntoRunningTargetCommand.ExecuteAsync(null);
        for (int attempt = 0; !viewModel.IsOperationRunning && attempt < 50; attempt++)
        {
            await Task.Delay(10);
        }

        Assert.True(viewModel.IsOperationRunning);
        viewModel.RenameSelectedProfile("Renamed");
        Assert.Equal("Alpha", viewModel.ActiveProfileName);
        Assert.Contains(_notifications.Messages, message =>
            message.Message == "Wait for the current operation to finish before renaming.");

        gate.SetResult(new InjectResult(true, "injected", ""));
        await running;
        Assert.False(viewModel.IsOperationRunning);
    }

    [Fact]
    public async Task Profile_inject_reports_a_stopped_engine_when_another_dll_can_load()
    {
        AddGame(12);
        _scanner.Result = new ModuleScanResult(
            ProcessAccessState.Accessible,
            [new LoadedModuleInfo("HydraHook-FPS.dll", Dll, 0x1000, 4096)],
            "D3D12",
            new Dictionary<nuint, EngineStatusSnapshot>
            {
                [0x1000] = new(
                    EngineLifecycleState.Stopped,
                    EngineShutdownOrigin.PostQuitMessage,
                    8,
                    1,
                    EngineStatusFlags.None,
                    1)
            });
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("FPS");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll, @"C:\Tools\HydraHook-ImGui.dll"]);

        await viewModel.InjectProfileIntoRunningTargetCommand.ExecuteAsync(null);

        Assert.Equal([@"C:\Tools\HydraHook-ImGui.dll"], Assert.Single(_injector.Calls).Dlls);
        Assert.Contains(_notifications.Messages, message =>
            message.Message.Contains("HydraHook-FPS.dll is mapped but its engine has stopped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Profile_inject_reports_a_stopped_engine_when_another_dll_is_already_loaded()
    {
        AddGame(12);
        _scanner.Result = new ModuleScanResult(
            ProcessAccessState.Accessible,
            [
                new LoadedModuleInfo("HydraHook-FPS.dll", Dll, 0x1000, 4096),
                new LoadedModuleInfo("HydraHook-ImGui.dll", @"C:\Tools\HydraHook-ImGui.dll", 0x2000, 4096)
            ],
            "D3D12",
            new Dictionary<nuint, EngineStatusSnapshot>
            {
                [0x1000] = new(
                    EngineLifecycleState.Stopped,
                    EngineShutdownOrigin.PostQuitMessage,
                    8,
                    1,
                    EngineStatusFlags.None,
                    1)
            });
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("FPS");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll, @"C:\Tools\HydraHook-ImGui.dll"]);

        await viewModel.InjectProfileIntoRunningTargetCommand.ExecuteAsync(null);

        Assert.Empty(_injector.Calls);
        Assert.Contains(_notifications.Messages, message =>
            message.Message.Contains("HydraHook-ImGui.dll is already loaded", StringComparison.Ordinal)
            && message.Message.Contains("HydraHook-FPS.dll is mapped but its engine has stopped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pathless_loaded_module_is_not_injected_again()
    {
        AddGame(12);
        _scanner.Result = new ModuleScanResult(
            ProcessAccessState.Accessible,
            [new LoadedModuleInfo("HydraHook-FPS.dll", "", 0x1000, 4096)],
            "D3D12");
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("FPS");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);

        await viewModel.InjectProfileIntoRunningTargetCommand.ExecuteAsync(null);

        Assert.Empty(_injector.Calls);
        Assert.Contains(_notifications.Messages, message =>
            message.Message.Contains("HydraHook-FPS.dll is already loaded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Renaming_a_profile_updates_a_pending_arm()
    {
        TaskCompletionSource hold = new();
        _processes.Hold = hold.Task;
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("Alpha");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);

        Task arming = viewModel.ArmSelectedProfileWatchCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _processes.GetCalls > 0);
        viewModel.RenameSelectedProfile("Beta");
        hold.SetResult();
        await arming;

        Assert.True(viewModel.IsWatchArmed);
        Assert.Equal("Beta", viewModel.ActiveProfileName);
        Assert.True(viewModel.IsSelectedProfileWatched);
    }

    [Fact]
    public async Task Editing_a_profile_cancels_its_pending_arm()
    {
        TaskCompletionSource hold = new();
        _processes.Hold = hold.Task;
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("Alpha");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);

        Task arming = viewModel.ArmSelectedProfileWatchCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => _processes.GetCalls > 0);
        viewModel.SetSelectedProfileTarget(@"C:\other.exe");
        hold.SetResult();
        await arming;

        Assert.False(viewModel.IsWatchArmed);
        Assert.Equal(@"C:\other.exe", viewModel.SelectedProfileTarget);
    }

    [Fact]
    public async Task Re_registering_demo_tools_stops_that_profile_watch()
    {
        DirectoryInfo first = Directory.CreateTempSubdirectory();
        DirectoryInfo second = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(first.FullName, "HydraHook-FPS.dll"), [0]);
            File.WriteAllBytes(Path.Combine(second.FullName, "HydraHook-FPS.dll"), [0]);
            MainWindowViewModel viewModel = CreateViewModel();
            viewModel.RegisterDemoTools(first.FullName);
            viewModel.SetSelectedProfileTarget(Game);
            viewModel.ProfileDllItems[0].IsChecked = true;
            await viewModel.ArmSelectedProfileWatchCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsWatchArmed);

            viewModel.RegisterDemoTools(second.FullName);

            Assert.False(viewModel.IsWatchArmed);
            Assert.Contains(second.FullName, Assert.Single(viewModel.ProfileDllItems).Path, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            first.Delete(recursive: true);
            second.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Multiple_running_targets_use_the_chooser()
    {
        AddGame(12);
        AddGame(13, window: "Other");
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.ChooseRunningTargetAsync = matches =>
        {
            Assert.Equal(2, matches.Count);
            return Task.FromResult<ProcessInfo?>(matches.Single(process => process.Id == 13));
        };
        viewModel.CreateProfile("FPS");
        viewModel.SetSelectedProfileTarget(Game);
        viewModel.AddProfileDlls([Dll]);

        await viewModel.InjectProfileIntoRunningTargetCommand.ExecuteAsync(null);

        Assert.Equal(13, Assert.Single(_injector.Calls).ProcessId);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int attempt = 0; !condition() && attempt < 50; attempt++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
