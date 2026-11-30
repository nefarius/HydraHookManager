using System.Text.Json;

namespace HydraHookManager.Models;

/// <summary>
///     Pure profile rules: unique names, auto-load exclusivity, and one-time Gothic settings migration.
/// </summary>
public static class ProfilePolicy
{
    public const string LegacyGothicProfileName = "Gothic 1 Remake · Locksmith";

    public static string UniqueName(IEnumerable<InjectionProfile> profiles, string desired)
    {
        string trimmed = desired.Trim();
        if (trimmed.Length == 0)
        {
            trimmed = "Profile";
        }

        string candidate = trimmed;
        int suffix = 2;
        while (profiles.Any(profile => string.Equals(profile.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{trimmed} ({suffix})";
            suffix++;
        }

        return candidate;
    }

    public static void NormalizeRememberAutoLoad(IList<InjectionProfile> profiles)
    {
        InjectionProfile? kept = null;
        foreach (InjectionProfile profile in profiles)
        {
            if (!profile.RememberAutoLoad || !CanRememberAutoLoad(profile))
            {
                profile.RememberAutoLoad = false;
                continue;
            }

            if (kept is null)
            {
                kept = profile;
                continue;
            }

            profile.RememberAutoLoad = false;
        }
    }

    public static bool CanRememberAutoLoad(InjectionProfile profile)
    {
        return profile.Watch is { } watch
               && !string.IsNullOrWhiteSpace(watch.Target)
               && profile.Dlls.Any(entry => entry.IsChecked && !string.IsNullOrWhiteSpace(entry.Path));
    }

    public static InjectionProfile? TryMigrateLegacyGothic(JsonElement root, IList<InjectionProfile> profiles)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("Gothic", out JsonElement gothic)
            || gothic.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? executable = ReadString(gothic, "ExecutablePath");
        string? locksmith = ReadString(gothic, "LocksmithPath");
        bool remember = gothic.TryGetProperty("RememberAutoLoad", out JsonElement rememberNode)
                        && rememberNode.ValueKind == JsonValueKind.True;
        if (string.IsNullOrWhiteSpace(executable) && string.IsNullOrWhiteSpace(locksmith))
        {
            return null;
        }

        InjectionProfile profile = new()
        {
            Name = UniqueName(profiles, LegacyGothicProfileName),
            Dlls = string.IsNullOrWhiteSpace(locksmith)
                ? []
                : [new DllEntrySetting { Path = locksmith, IsChecked = true }],
            Watch = string.IsNullOrWhiteSpace(executable)
                ? null
                : new WatchConfig { Target = executable, Trigger = WatchTrigger.WaitForWindow },
            RememberAutoLoad = remember && !string.IsNullOrWhiteSpace(executable) && !string.IsNullOrWhiteSpace(locksmith)
        };
        profiles.Add(profile);
        return profile;
    }

    private static string? ReadString(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement node) || node.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = node.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
