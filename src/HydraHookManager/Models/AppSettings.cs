using System.Text.Json.Serialization;
using System.Windows;

namespace HydraHookManager.Models;

/// <summary>
///     User settings persisted as JSON under %LocalAppData%\HydraHookManager.
/// </summary>
public sealed class AppSettings
{
    public List<string> DllPaths { get; set; } = [];

    /// <summary>
    ///     Checked DLL rows. Null means an older settings file that only has <see cref="DllPaths"/>.
    /// </summary>
    public List<DllEntrySetting>? Dlls { get; set; }

    /// <summary>
    ///     Named DLL lists. Watch arming is not stored; a saved <see cref="InjectionProfile.Watch"/> is only the target.
    /// </summary>
    public List<InjectionProfile> Profiles { get; set; } = [];

    public string? ActiveProfileName { get; set; }

    public string? DemoToolsPath { get; set; }

    public string? CachedDemoDirectory { get; set; }
    public string[]? CachedDemoFiles { get; set; }

    public string? DemoToolsDigest { get; set; }

    public bool DismissedDemoToolsPrompt { get; set; }

    public double? DllPaneHeight { get; set; }

    public string SortKey { get; set; } = "Name";

    public bool SortDescending { get; set; }

    public bool IsTreeView { get; set; } = true;

    public bool IsAutoRefreshEnabled { get; set; } = true;

    public bool ShowWindowedOnly { get; set; }

    public bool ShowDirect3DOnly { get; set; }

    public bool ShowInjectedOnly { get; set; }

    public double? WindowLeft { get; set; }

    public double? WindowTop { get; set; }

    public double? WindowWidth { get; set; }

    public double? WindowHeight { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public WindowState WindowState { get; set; } = WindowState.Normal;

    public bool IsUpdateCheckEnabled { get; set; } = true;

    public DateOnly? LastUpdateCheckDate { get; set; }
}
