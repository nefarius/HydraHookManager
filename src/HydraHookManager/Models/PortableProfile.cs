using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HydraHookManager.Services;

namespace HydraHookManager.Models;

internal sealed class PortableProfile
{
    public const string Extension = ".hhprofile";
    public const string Gothic1RemakeFileName = "Gothic-1-Remake-Locksmith.hhprofile";
    public const string Gothic1RemakeExecutable = "G1R-Win64-Shipping.exe";
    private const int MaxBytes = 32 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    public int Version { get; init; }
    public string Name { get; init; } = "";
    public string[] Tools { get; init; } = [];
    public WatchConfig? Watch { get; init; }

    internal static PortableProfile CreateGothic1RemakeLocksmith()
    {
        return new PortableProfile
        {
            Version = 1,
            Name = ProfilePolicy.LegacyGothicProfileName,
            Tools = ["locksmith"],
            Watch = new WatchConfig
            {
                Target = Gothic1RemakeExecutable,
                Trigger = WatchTrigger.WaitForWindow,
                DelayMs = 0
            }
        };
    }

    internal static PortableProfile Read(string path)
    {
        if (!string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Choose a {Extension} file.");
        }

        using FileStream stream = File.OpenRead(path);
        if (stream.Length > MaxBytes)
        {
            throw new InvalidDataException("The profile file is too large.");
        }

        byte[] json = new byte[checked((int)stream.Length)];
        stream.ReadExactly(json);
        PortableProfile profile = JsonSerializer.Deserialize<PortableProfile>(json, JsonOptions)
            ?? throw new InvalidDataException("The profile file is empty.");

        if (profile.Version is not (1 or 2) || string.IsNullOrWhiteSpace(profile.Name)
            || profile.Name.Length > 80 || profile.Name.Any(char.IsControl)
            || profile.Tools is null || profile.Tools.Length < 1 || profile.Tools.Length > DemoToolsService.Tools.Count
            || (profile.Version == 2) != profile.Tools.Contains("audio", StringComparer.OrdinalIgnoreCase)
            || profile.Tools.Any(tool => tool is null || !DemoToolsService.Tools.ContainsKey(tool))
            || profile.Tools.Distinct(StringComparer.OrdinalIgnoreCase).Count() != profile.Tools.Length)
        {
            throw new InvalidDataException("Use version 2 for Audio or version 1 otherwise, a name, and distinct supported tool IDs.");
        }

        if (profile.Watch is WatchConfig watch
            && (string.IsNullOrWhiteSpace(watch.Target) || watch.Target.Length > 120
                || watch.Target.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' '))
                || !watch.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || watch.DelayMs != WatchPolicy.ClampDelayMs(watch.DelayMs)))
        {
            throw new InvalidDataException("Use an executable filename and a delay from 0 to 30000 ms.");
        }

        return profile;
    }

    internal static bool TryCreate(InjectionProfile profile, out PortableProfile? portable, out string? error)
    {
        portable = null;
        error = null;
        List<string> tools = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (DllEntrySetting entry in profile.Dlls)
        {
            if (entry is null || !entry.IsChecked || string.IsNullOrWhiteSpace(entry.Path))
            {
                continue;
            }

            string fileName = Path.GetFileName(entry.Path);
            string? toolId = DemoToolsService.Tools
                .FirstOrDefault(pair => string.Equals(pair.Value, fileName, StringComparison.OrdinalIgnoreCase))
                .Key;
            if (string.IsNullOrEmpty(toolId))
            {
                error = "Export only supports official demo tools. Uncheck or remove custom DLLs first.";
                return false;
            }

            if (!seen.Add(toolId))
            {
                error = "Export requires distinct demo tools. Uncheck duplicate DLLs first.";
                return false;
            }

            tools.Add(toolId);
        }

        if (tools.Count < 1 || tools.Count > DemoToolsService.Tools.Count)
        {
            error = "Check at least one official demo tool before exporting.";
            return false;
        }

        string name = profile.Name.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
        {
            error = "Give the profile a name of up to 80 characters.";
            return false;
        }

        WatchConfig? watch = null;
        if (profile.Watch is WatchConfig source && !string.IsNullOrWhiteSpace(source.Target))
        {
            string target = Path.GetFileName(source.Target.Trim());
            int delay = WatchPolicy.ClampDelayMs(source.DelayMs);
            if (string.IsNullOrWhiteSpace(target) || target.Length > 120
                || target.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' '))
                || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                error = "Export needs an executable filename, not a full path with unsupported characters.";
                return false;
            }

            watch = new WatchConfig
            {
                Target = target,
                Trigger = Enum.IsDefined(source.Trigger) ? source.Trigger : WatchTrigger.WaitForWindow,
                DelayMs = delay
            };
        }

        portable = new PortableProfile
        {
            Version = tools.Contains("audio") ? 2 : 1,
            Name = name,
            Tools = [.. tools],
            Watch = watch
        };
        return true;
    }

    internal static void Write(string path, PortableProfile profile)
    {
        if (!string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Choose a {Extension} file.");
        }

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(profile, JsonOptions);
        if (json.Length > MaxBytes)
        {
            throw new InvalidDataException("The profile file is too large.");
        }

        File.WriteAllBytes(path, json);
    }
}
