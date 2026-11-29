using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HydraHookManager.Services;

namespace HydraHookManager.Models;

internal sealed class PortableProfile
{
    public const string Extension = ".hhprofile";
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

        if (profile.Version != 1 || string.IsNullOrWhiteSpace(profile.Name)
            || profile.Name.Length > 80 || profile.Name.Any(char.IsControl)
            || profile.Tools is null || profile.Tools.Length is < 1 or > 5
            || profile.Tools.Any(tool => tool is null || !DemoToolsService.Tools.ContainsKey(tool))
            || profile.Tools.Distinct(StringComparer.OrdinalIgnoreCase).Count() != profile.Tools.Length)
        {
            throw new InvalidDataException("Use profile version 1, a name, and distinct supported tool IDs.");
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
}
