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

    /// <summary>Revokes the named watch without overwriting concurrent unrelated edits.</summary>
    bool RevokeRemembered(string name);

    /// <summary>
    ///     Writes <see cref="Current" /> atomically. Failures are logged and never thrown.
    /// </summary>
    /// <returns><see langword="true" /> when the file was written.</returns>
    /// <param name="beforeWrite">Optional change to apply only after checking that the saved snapshot is still current.</param>
    bool Save(Action? beforeWrite = null);
}
