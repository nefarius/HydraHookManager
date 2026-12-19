using System.IO;
using System.Text.Json;
using HydraHookManager.Models;
using Microsoft.Extensions.Logging;

namespace HydraHookManager.Services;

public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private readonly string _path;
    private readonly ILogger<JsonSettingsService>? _logger;
    private readonly Lazy<AppSettings> _current;
    private readonly object _saveLock = new();
    private byte[]? _snapshot;

    public JsonSettingsService(ILogger<JsonSettingsService>? logger = null)
        : this(AppPaths.SettingsFile, logger)
    {
    }

    internal JsonSettingsService(string path, ILogger<JsonSettingsService>? logger = null)
    {
        _path = path;
        _logger = logger;
        _current = new Lazy<AppSettings>(Load);
    }

    public AppSettings Current => _current.Value;

    private bool MatchesSnapshot() => _snapshot is null
        ? !File.Exists(_path)
        : File.ReadAllBytes(_path).AsSpan().SequenceEqual(_snapshot);

    private FileStream AcquireLease()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.Open(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32 && attempt < 5)
            {
                Thread.Sleep(10);
            }
        }
    }

    // Legacy Manager always creates and moves this exact staging path. Exclude both
    // operations during commit, leaving any pre-existing legacy file untouched.
    internal FileStream GuardLegacyStaging()
    {
        string path = _path + ".tmp";
        return File.Exists(path)
            ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)
            : new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private static bool SameWatch(InjectionProfile original, InjectionProfile saved, AppSettings? adoption = null)
    {
        if (original.ProfileId is null || original.ProfileId != saved.ProfileId ||
            original.Watch?.Target != saved.Watch?.Target || original.Watch?.Trigger != saved.Watch?.Trigger ||
            original.Watch?.DelayMs != saved.Watch?.DelayMs || original.Dlls.Count != saved.Dlls.Count)
        {
            return false;
        }

        foreach (var (before, after) in original.Dlls.Zip(saved.Dlls))
        {
            if (before.IsChecked != after.IsChecked)
                return false;
            if (before.Path == after.Path)
                continue;

            // Revocation alone can follow an adopted demo. Startup always requires exact paths.
            string file = Path.GetFileName(before.Path);
            if (!original.FollowSignedDemos || adoption?.CachedDemoDirectory is not string directory ||
                !DemoToolsService.Tools.Values.Contains(file, StringComparer.OrdinalIgnoreCase) ||
                adoption.CachedDemoFiles?.Contains(file, StringComparer.OrdinalIgnoreCase) != true ||
                !string.Equals(after.Path, Path.Combine(directory, file), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public bool TryQueueRemembered(InjectionProfile expected, Action queue)
    {
        lock (_saveLock)
        {
            try
            {
                using FileStream lease = AcquireLease();
                using FileStream guard = GuardLegacyStaging();
                var saved = new JsonSettingsService(_path, _logger).Current.Profiles.FirstOrDefault(p => p.RememberAutoLoad);
                if (saved is null || !expected.RememberAutoLoad || !SameWatch(expected, saved))
                {
                    return false;
                }

                queue();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Could not verify settings at {Path}", _path);
                return false;
            }
        }
    }

    public bool RevokeConsent(string name, bool followDemos = false)
    {
        if (_snapshot is null)
        {
            return false;
        }

        InjectionProfile? original;
        try
        {
            original = ParseSettings(_snapshot).Profiles.FirstOrDefault(p =>
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }

        if (original is null || !(followDemos ? original.FollowSignedDemos : original.RememberAutoLoad))
        {
            return false;
        }


        // Use a fresh snapshot for this narrow edit. Keep the stale window's own
        // snapshot intact so a later ordinary save cannot undo unrelated edits.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var latest = new JsonSettingsService(_path, _logger);
            var profile = latest.Current.Profiles.FirstOrDefault(p => p.ProfileId == original.ProfileId);
            if (latest._snapshot is null || profile is null)
            {
                return false;
            }

            if (!(followDemos ? profile.FollowSignedDemos : profile.RememberAutoLoad))
            {
                return true;
            }

            if (!SameWatch(original, profile, latest.Current))
            {
                return false;
            }

            if (followDemos)
                profile.FollowSignedDemos = false;
            else
                profile.RememberAutoLoad = false;

            if (latest.Save())
            {
                return true;
            }
        }

        return false;
    }

    public bool Save(Action? beforeWrite = null)
    {
        lock (_saveLock)
        {
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string? directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Serialize writers across Manager instances and reject stale grants.
                // Keep the lock across the consent check, path changes and atomic replace.
                _ = Current;
                using FileStream lease = AcquireLease();
                if (!MatchesSnapshot())
                {
                    _logger?.LogWarning("Settings changed in another instance. Reopen Manager before saving.");
                    return false;
                }

                beforeWrite?.Invoke();
                foreach (var profile in Current.Profiles)
                {
                    profile.ProfileId ??= Guid.NewGuid().ToString("N");
                }

                if (Current.Dlls is not null)
                {
                    Current.DllPaths = Current.Dlls
                        .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Path))
                        .Select(entry => entry.Path)
                        .ToList();
                }

                byte[] next = JsonSerializer.SerializeToUtf8Bytes(Current, Options);
                // Older Managers ignore the lease and use a fixed .tmp path.
                // Keep staging independent and detect legacy saves during serialization.
                try
                {
                    File.WriteAllBytes(temp, next);
                    using FileStream guard = GuardLegacyStaging();
                    if (!MatchesSnapshot())
                    {
                        return false;
                    }

                    File.Move(temp, _path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }

                _snapshot = next;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Could not write settings to {Path}", _path);
                return false;
            }
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new AppSettings();
            }

            byte[] json = File.ReadAllBytes(_path);
            _snapshot = json;
            return ParseSettings(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogWarning(ex, "Could not read settings from {Path}; using defaults", _path);
            return new AppSettings();
        }
    }

    private static AppSettings ParseSettings(byte[] json)
    {
        ReadOnlyMemory<byte> content = StripUtf8Bom(json);
        using JsonDocument document = JsonDocument.Parse(content);
        AppSettings settings = JsonSerializer.Deserialize<AppSettings>(content.Span, Options) ?? new AppSettings();

        // Valid JSON can still carry an explicit null collection.
        settings.DllPaths ??= [];
        settings.DllPaths = settings.DllPaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        if (settings.Dlls is null)
        {
            settings.Dlls = settings.DllPaths
                .Select(path => new DllEntrySetting { Path = path, IsChecked = true })
                .ToList();
        }
        else
        {
            settings.Dlls = CleanDllEntries(settings.Dlls);
            settings.DllPaths = settings.Dlls.Select(entry => entry.Path).ToList();
        }

        NormalizeProfiles(settings);
        InjectionProfile? migrated = ProfilePolicy.TryMigrateLegacyGothic(document.RootElement, settings.Profiles);
        if (migrated is not null)
        {
            ProfilePolicy.NormalizeRememberAutoLoad(settings.Profiles);
            if (string.IsNullOrWhiteSpace(settings.ActiveProfileName))
            {
                settings.ActiveProfileName = migrated.Name;
            }
        }

        // Two windows opening the same pre-ID settings must agree before the
        // first save. Names are unique after normalization and migration.
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var profile in settings.Profiles)
        {
            profile.ProfileId ??= "legacy:" + profile.Name;
            if (!ids.Add(profile.ProfileId))
                throw new JsonException("Duplicate profile identity.");
        }

        return settings;
    }

    private static ReadOnlyMemory<byte> StripUtf8Bom(byte[] json) =>
        json.AsSpan().StartsWith(Utf8Bom) ? json.AsMemory(Utf8Bom.Length) : json.AsMemory();

    private static List<DllEntrySetting> CleanDllEntries(IEnumerable<DllEntrySetting>? entries)
    {
        return (entries ?? [])
            .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Path))
            .ToList();
    }

    private static void NormalizeProfiles(AppSettings settings)
    {
        List<InjectionProfile> profiles = [];
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (InjectionProfile? profile in settings.Profiles ?? [])
        {
            if (profile is null || string.IsNullOrWhiteSpace(profile.Name))
            {
                continue;
            }

            string name = profile.Name.Trim();
            if (!names.Add(name))
            {
                continue;
            }

            profile.Name = name;
            profile.Dlls = CleanDllEntries(profile.Dlls);
            profile.Watch = CleanWatch(profile.Watch);
            profiles.Add(profile);
        }

        ProfilePolicy.NormalizeRememberAutoLoad(profiles);
        settings.Profiles = profiles;
        if (string.IsNullOrWhiteSpace(settings.ActiveProfileName))
        {
            settings.ActiveProfileName = null;
            return;
        }

        InjectionProfile? active = profiles.FirstOrDefault(profile =>
            string.Equals(profile.Name, settings.ActiveProfileName.Trim(), StringComparison.OrdinalIgnoreCase));
        settings.ActiveProfileName = active?.Name;
    }

    private static WatchConfig? CleanWatch(WatchConfig? watch)
    {
        if (watch is null || string.IsNullOrWhiteSpace(watch.Target))
        {
            return null;
        }

        watch.Target = watch.Target.Trim();
        watch.DelayMs = WatchPolicy.ClampDelayMs(watch.DelayMs);
        if (!Enum.IsDefined(watch.Trigger))
        {
            watch.Trigger = WatchTrigger.WaitForWindow;
        }

        return watch;
    }
}
