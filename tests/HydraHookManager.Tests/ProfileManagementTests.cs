using HydraHookManager.Models;
using HydraHookManager.Services;
using HydraHookManager.ViewModels;

namespace HydraHookManager.Tests;

public class ProfileManagementTests
{
    private const string Game = @"C:\Games\game.exe";
    private const string Dll = @"C:\Tools\HydraHook-FPS.dll";
    private readonly FakeProcessService _processes = new();
    private readonly FakeSettingsService _settings = new();
    private readonly FakeInjectorService _injector = new();
    private readonly FakeModuleScanner _scanner = new();
    private readonly FakeNotificationService _notifications = new();
    private readonly FakeDllInspector _dlls = new();

    private MainWindowViewModel CreateViewModel() => new(
        _processes, _injector, _settings, new FakeElevationService(), new FakeUpdateCheckService(),
        _notifications, _scanner, new FakeInjectionStateService(), _dlls, new EngineStateService());

    private ProcessInfo AddGame(int id, string path = Game, string? window = "Game")
    {
        ProcessInfo process = TestData.Process(id, "game", window: window, exePath: path);
        _processes.Processes.Add(process);
        _processes.LiveCreationTimes[id] = process.CreationTime!.Value;
        return process;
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
}
