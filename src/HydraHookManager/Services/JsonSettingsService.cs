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

    public bool IsSnapshotCurrent()
    {
        lock (_saveLock)
        {
            try
            {
                _ = Current;
                using FileStream lease = File.Open(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return MatchesSnapshot();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Could not verify settings at {Path}", _path);
                return false;
            }
        }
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
                using FileStream lease = File.Open(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (!MatchesSnapshot())
                {
                    _logger?.LogWarning("Settings changed in another instance. Reopen Manager before saving.");
                    return false;
                }

                beforeWrite?.Invoke();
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

            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogWarning(ex, "Could not read settings from {Path}; using defaults", _path);
            return new AppSettings();
        }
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
