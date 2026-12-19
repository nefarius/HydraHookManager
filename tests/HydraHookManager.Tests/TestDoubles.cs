using HydraHookManager.Models;
using HydraHookManager.Services;

namespace HydraHookManager.Tests;

internal static class TestData
{
    public static ProcessInfo Process(
        int id,
        string name,
        string architecture = "64-bit",
        string? window = null,
        long? created = null,
        int parentId = 0,
        string? exePath = null,
        bool omitCreationTime = false)
    {
        return new ProcessInfo
        {
            Id = id,
            Name = name,
            Architecture = architecture,
            WindowTitle = window,
            CreationTime = omitCreationTime ? null : created ?? id * 1000L,
            ParentId = parentId,
            ExePath = exePath
        };
    }
}

internal sealed class FakeProcessService : IProcessService
{
    public List<ProcessInfo> Processes { get; set; } = [];

    public Dictionary<int, long> LiveCreationTimes { get; } = [];

    public int GetCalls { get; private set; }
    public int WatchCalls { get; private set; }
    public int IconCalls { get; private set; }

    public async Task<IReadOnlyList<ProcessInfo>> GetWatchCandidatesAsync(WatchConfig watch, CancellationToken cancellationToken)
    {
        WatchCalls++;
        if (Hold is not null)
        {
            await Hold.WaitAsync(cancellationToken);
        }

        return Processes.Where(process => string.Equals(WatchPolicy.ExecutableKey(process.Name),
            WatchPolicy.ExecutableKey(watch.Target), StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public Exception? Failure { get; set; }

    public Task? Hold { get; set; }

    public async Task<IReadOnlyList<ProcessInfo>> GetProcessesAsync(CancellationToken cancellationToken = default)
    {
        GetCalls++;
        if (Failure is not null)
        {
            throw Failure;
        }

        if (Hold is not null)
        {
            await Hold.WaitAsync(cancellationToken);
        }

        return [.. Processes];
    }

    public Task PopulateMissingIconsAsync(IReadOnlyList<ProcessInfo> processes, CancellationToken cancellationToken = default)
    {
        IconCalls++;
        return Task.CompletedTask;
    }

    public bool TryGetProcessCreationTime(int processId, out long creationTime)
    {
        return LiveCreationTimes.TryGetValue(processId, out creationTime);
    }

    public List<int> BroughtToFront { get; } = [];

    public bool BringToFrontResult { get; set; } = true;

    public bool TryBringWindowToFront(int processId)
    {
        BroughtToFront.Add(processId);
        return BringToFrontResult;
    }
}

internal sealed class FakeInjectorService : IInjectorService
{
    public List<(string Action, int ProcessId, bool Is64Bit, string[] Dlls)> Calls { get; } = [];

    public InjectResult Result { get; set; } = new(true, "Successfully injected module!", string.Empty);

    public Task<InjectResult>? InjectGate { get; set; }

    public async Task<InjectResult> InjectAsync(int processId, bool is64Bit, IReadOnlyList<string> dllPaths, CancellationToken cancellationToken = default)
    {
        Calls.Add(("inject", processId, is64Bit, [.. dllPaths]));
        if (InjectGate is not null)
        {
            return await InjectGate.WaitAsync(cancellationToken);
        }

        return Result;
    }

    public Task<InjectResult> EjectAsync(int processId, bool is64Bit, IReadOnlyList<string> dllPaths, CancellationToken cancellationToken = default)
    {
        Calls.Add(("eject", processId, is64Bit, [.. dllPaths]));
        return Task.FromResult(Result);
    }
}

internal sealed class FakeModuleScanner : IModuleScannerService
{
    public List<(int ProcessId, long? CreationTime)> Calls { get; } = [];

    public ModuleScanResult Result { get; set; } = new(ProcessAccessState.Accessible, [], null);

    public Dictionary<int, ModuleScanResult> ResultsByProcess { get; } = [];

    public Task? Hold { get; set; }

    public int? HoldProcessId { get; set; }
    public bool HoldNextOnly { get; set; }
    public Queue<Task<ModuleScanResult>> ScheduledScans { get; } = new();

    public Task<ModuleScanResult> ScanProcessAsync(int processId, long? expectedCreationTime, CancellationToken cancellationToken = default)
    {
        Calls.Add((processId, expectedCreationTime));
        if (ScheduledScans.TryDequeue(out var scheduled))
            return scheduled.WaitAsync(cancellationToken);
        if (Hold is not null && (HoldProcessId is null || HoldProcessId == processId))
        {
            var pending = ScanAfterHoldAsync(processId, cancellationToken);
            if (HoldNextOnly)
                Hold = null;
            return pending;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ResultFor(processId));
    }

    private async Task<ModuleScanResult> ScanAfterHoldAsync(int processId, CancellationToken cancellationToken)
    {
        await Hold!.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return ResultFor(processId);
    }

    private ModuleScanResult ResultFor(int processId)
    {
        if (ResultsByProcess.TryGetValue(processId, out ModuleScanResult? result))
        {
            return result;
        }

        return Result;
    }
}

internal sealed class FakeDllInspector : IDllInspectorService
{
    public DllArchitecture DefaultArchitecture { get; set; } = DllArchitecture.X64;

    public Dictionary<string, DllInspectionResult> Results { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DllInspectionResult Inspect(string path)
    {
        if (Results.TryGetValue(path, out DllInspectionResult result))
        {
            return result;
        }

        return new DllInspectionResult(DllFileStatus.Ok, DefaultArchitecture);
    }
}

internal sealed class FakeEngineStateService : IEngineStateService
{
    public bool RehookResult { get; set; } = true;

    public List<(int ProcessId, nuint ModuleBase)> Rehooks { get; } = [];

    public bool TryReadStatus(int processId, nuint moduleBaseAddress, out EngineStatusSnapshot snapshot)
    {
        snapshot = default;
        return false;
    }

    public bool TrySignalRehook(int processId, nuint moduleBaseAddress)
    {
        Rehooks.Add((processId, moduleBaseAddress));
        return RehookResult;
    }
}

internal sealed class FakeInjectionStateService : IInjectionStateService
{
    public InjectionStateData Current { get; } = new();

    public int SaveCount { get; private set; }

    public void Save()
    {
        SaveCount++;
    }
}

internal sealed class FakeSettingsService : ISettingsService
{
    public AppSettings Current { get; } = new();

    public int SaveCount { get; private set; }

    public bool SaveSucceeds { get; set; } = true;

    public bool SnapshotCurrent { get; set; } = true;

    public bool TryQueueRemembered(InjectionProfile expected, Action queue)
    {
        if (SnapshotCurrent)
            queue();
        return SnapshotCurrent;
    }

    public List<(string Name, bool Follow)> Revocations { get; } = [];

    public bool RevokeConsent(string name, bool followDemos = false)
    {
        Revocations.Add((name, followDemos));
        return true;
    }

    public bool Save(Action? beforeWrite = null)
    {
        beforeWrite?.Invoke();
        SaveCount++;
        return SaveSucceeds;
    }
}

internal sealed class FakeElevationService : IElevationService
{
    public bool IsElevated { get; set; }

    public bool StartResult { get; set; } = true;

    public int StartCalls { get; private set; }

    public bool TryStartElevatedCopy()
    {
        StartCalls++;
        return StartResult;
    }
}

internal sealed class FakeUpdateCheckService : IUpdateCheckService
{
    public UpdateCheckResult Result { get; set; } = new(UpdateCheckOutcome.UpToDate);

    public List<bool> ForceArguments { get; } = [];

    public Task<UpdateCheckResult> CheckAsync(bool force, CancellationToken cancellationToken = default)
    {
        ForceArguments.Add(force);
        return Task.FromResult(Result);
    }
}

internal sealed class FakeNotificationService : INotificationService
{
    public List<(string Title, string Message, NotificationSeverity Severity)> Messages { get; } = [];

    public void Show(string title, string message, NotificationSeverity severity, TimeSpan? timeout = null)
    {
        Messages.Add((title, message, severity));
    }
}

internal sealed class FakeCommandRunner : ICommandRunner
{
    public List<(string Executable, string[] Arguments)> Calls { get; } = [];

    public CommandOutput Output { get; set; } = new(0, "Successfully injected module!", string.Empty);

    public Exception? ThrowOnRun { get; set; }

    public Task<CommandOutput> RunAsync(string executablePath, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        Calls.Add((executablePath, [.. arguments]));
        if (ThrowOnRun is not null)
        {
            throw ThrowOnRun;
        }

        return Task.FromResult(Output);
    }
}
