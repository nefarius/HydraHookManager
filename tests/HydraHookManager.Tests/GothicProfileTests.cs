using HydraHookManager.Models;
using HydraHookManager.Services;
using HydraHookManager.ViewModels;

namespace HydraHookManager.Tests;

public class GothicProfileTests
{
    private const string Gothic = @"D:\Steam\Gothic\G1R\Binaries\Win64\G1R-Win64-Shipping.exe";
    private const string Locksmith = @"C:\Tools\HydraHook-Locksmith.dll";
    private readonly FakeProcessService _processes = new();
    private readonly FakeSettingsService _settings = new();
    private readonly FakeInjectorService _injector = new();
    private readonly FakeModuleScanner _scanner = new();
    private readonly FakeNotificationService _notifications = new();

    private MainWindowViewModel CreateViewModel() => new(
        _processes, _injector, _settings, new FakeElevationService(), new FakeUpdateCheckService(),
        _notifications, _scanner, new FakeInjectionStateService(), new FakeDllInspector(), new EngineStateService());

    private ProcessInfo AddGame(int id, string path = Gothic, string? window = "Gothic 1 Remake")
    {
        ProcessInfo process = TestData.Process(id, "G1R-Win64-Shipping", window: window, exePath: path);
        _processes.Processes.Add(process);
        _processes.LiveCreationTimes[id] = process.CreationTime!.Value;
        return process;
    }

    [Fact]
    public async Task Current_game_detects_install_and_loads_only_locksmith()
    {
        _settings.Current.DllPaths = [@"C:\Tools\other.dll"];
        AddGame(4, window: null);
        AddGame(12);
        MainWindowViewModel viewModel = CreateViewModel();
        Assert.True(viewModel.SetGothicLocksmith(Locksmith));

        await viewModel.LoadIntoCurrentGothicCommand.ExecuteAsync(null);

        var call = Assert.Single(_injector.Calls);
        Assert.Equal(12, call.ProcessId);
        Assert.Equal([Locksmith], call.Dlls);
        Assert.Equal(Gothic, viewModel.GothicExecutablePath);
        Assert.Single(viewModel.DllItems);
    }

    [Fact]
    public async Task Remembered_watch_skips_running_game_and_rejects_a_different_install()
    {
        _settings.Current.Gothic = new GothicProfileSettings
        {
            ExecutablePath = Gothic,
            LocksmithPath = Locksmith,
            RememberAutoLoad = true
        };
        AddGame(12);
        MainWindowViewModel viewModel = CreateViewModel();

        await viewModel.RestoreGothicWatchAsync();
        Assert.True(viewModel.IsWatchArmed);
        AddGame(14, path: @"E:\Other\G1R\Binaries\Win64\G1R-Win64-Shipping.exe");
        await viewModel.RefreshAsync();
        Assert.Empty(_injector.Calls);

        AddGame(15);
        await viewModel.RefreshAsync();
        Assert.Equal(15, Assert.Single(_injector.Calls).ProcessId);

        viewModel.DisarmWatch();
        Assert.False(viewModel.RememberGothicAutoLoad);
        MainWindowViewModel restarted = CreateViewModel();
        await restarted.RestoreGothicWatchAsync();
        Assert.False(restarted.IsWatchArmed);
    }

    [Theory]
    [InlineData(Locksmith)]
    [InlineData(@"D:\Other\HydraHook-Locksmith.dll")]
    public async Task Current_game_does_not_duplicate_a_loaded_copy(string mappedPath)
    {
        AddGame(12);
        _scanner.Result = new ModuleScanResult(
            ProcessAccessState.Accessible, [new LoadedModuleInfo("HydraHook-Locksmith.dll", mappedPath, 1, 1)], "D3D12");
        MainWindowViewModel viewModel = CreateViewModel();
        Assert.True(viewModel.SetGothicLocksmith(Locksmith));

        await viewModel.LoadIntoCurrentGothicCommand.ExecuteAsync(null);

        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public void Recovery_reports_conflict_once_and_keeps_attempts_for_after_it_clears()
    {
        ProcessInfo game = AddGame(12);
        WatchSessionState watch = new(new WatchConfig { Target = Gothic, GothicLocksmithPath = Locksmith });
        WatchPolicy.RememberManagedInjection(watch, game, [Locksmith]);
        Dictionary<ProcessInstanceKey, ModuleScanResult> scans = new()
        {
            [game.InstanceKey] = new ModuleScanResult(ProcessAccessState.Accessible,
                [new LoadedModuleInfo("HydraHook-Locksmith.dll", @"D:\Other\HydraHook-Locksmith.dll", 1, 1)], "D3D12")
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
        _settings.Current.Gothic = new GothicProfileSettings
        {
            ExecutablePath = Gothic,
            LocksmithPath = Locksmith,
            RememberAutoLoad = true
        };
        MainWindowViewModel viewModel = CreateViewModel();
        await viewModel.RestoreGothicWatchAsync();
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
        Assert.Equal("Game.exe", viewModel.WatchTarget);
        Assert.Equal(@"C:\Demos\HydraHook-FPS.dll", Assert.Single(viewModel.DllItems).Path);
        Assert.Single(_settings.Current.Profiles);
        Assert.False(viewModel.IsWatchArmed);
        Assert.Empty(_injector.Calls);
    }
}
