using HydraHookManager.Models;

namespace HydraHookManager.Services;

public interface IProcessService
{
    Task<IReadOnlyList<ProcessInfo>> GetProcessesAsync(CancellationToken cancellationToken = default);

    // A partial snapshot must never drive process-list or ledger reconciliation.
    Task<IReadOnlyList<ProcessInfo>> GetWatchCandidatesAsync(WatchConfig watch, CancellationToken cancellationToken) =>
        GetProcessesAsync(cancellationToken);

    Task PopulateMissingIconsAsync(IReadOnlyList<ProcessInfo> processes, CancellationToken cancellationToken = default);

    bool TryGetProcessCreationTime(int processId, out long creationTime);

    bool TryBringWindowToFront(int processId);
}
