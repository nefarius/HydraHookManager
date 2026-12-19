using HydraHookManager.Models;

namespace HydraHookManager.Services;

public interface ISettingsService
{
    /// <summary>
    ///     The shared settings instance. Loaded once; a missing or corrupt file yields defaults.
    /// </summary>
    AppSettings Current { get; }

    /// <summary>Queues a matching saved watch while holding the settings lease.</summary>
    bool TryQueueRemembered(InjectionProfile expected, Action queue);

    /// <summary>Withdraws only a previously saved grant for the same target and DLLs.</summary>
    bool RevokeConsent(string name, bool followDemos = false);

    /// <summary>
    ///     Writes <see cref="Current" /> atomically. Failures are logged and never thrown.
    /// </summary>
    /// <returns><see langword="true" /> when the file was written.</returns>
    /// <param name="beforeWrite">Optional change to apply only after checking that the saved snapshot is still current.</param>
    bool Save(Action? beforeWrite = null);
}
