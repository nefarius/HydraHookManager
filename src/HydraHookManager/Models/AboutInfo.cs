namespace HydraHookManager.Models;

public sealed record AboutLink(string Label, string Url, string? Description = null);

/// <summary>
///     Static metadata, links, license text, and version formatting for the About page.
/// </summary>
public static class AboutInfo
{
    public const string ApplicationName = "HydraHook Manager";

    public const string Tagline =
        "Windows GUI for injecting DLLs into, and ejecting them from, running processes. Companion tool for HydraHook.";

    public const string CopyrightNotice = "Copyright (c) 2026 Benjamin Höglinger-Stelzer";

    public const string LicenseName = "MIT License";

    public const string ManagerRepositoryUrl = "https://github.com/nefarius/HydraHookManager";
    public const string HydraHookRepositoryUrl = "https://github.com/nefarius/HydraHook";
    public const string LicenseUrl = "https://github.com/nefarius/HydraHookManager/blob/master/LICENSE";
    public const string IssuesUrl = "https://github.com/nefarius/HydraHookManager/issues";
    public const string DonateUrl = "https://docs.nefarius.at/Donations/";

    public const string LicenseSummary =
        "HydraHook Manager is released under the MIT License. Permission is granted to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the software provided that the copyright notice and permission notice are included in all copies or substantial portions of the software.";

    public const string RedistributionNote =
        "Should you wish to redistribute this program, or any part of it, you should read the full terms and conditions set out in the license agreement before doing so. A copy of the license is available in the project repository.";

    public const string DisclaimerIntro =
        "If you simply wish to install and use this software, you need only be aware of the disclaimer conditions in the license, which are set out below.";

    public const string NoWarrantyText =
        "THE SOFTWARE IS PROVIDED \"AS IS\", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.";

    public static IReadOnlyList<AboutLink> Credits { get; } =
    [
        new("Injector", "https://github.com/nefarius/Injector", "Bundled x86/x64 DLL injection and ejection CLI by Nefarius"),
        new("WPF-UI", "https://github.com/lepoco/wpfui", "Fluent UI for WPF by lepo.co"),
        new("CommunityToolkit.Mvvm", "https://github.com/CommunityToolkit/dotnet", "MVVM helpers by Microsoft"),
        new("CliWrap", "https://github.com/Tyrrrz/CliWrap", "CLI process execution by Tyrrrz"),
        new("CsWin32", "https://github.com/microsoft/CsWin32", "Source-generated Win32 bindings by Microsoft"),
        new("Serilog", "https://serilog.net/", "Structured logging"),
        new("MinVer", "https://github.com/adamralph/minver", "Git-tag versioning")
    ];

    public static string FormatDisplayVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return ApplicationName;
        }

        string trimmed = rawVersion.Trim();
        int metadataSeparator = trimmed.IndexOf('+');
        string clean = metadataSeparator >= 0 ? trimmed[..metadataSeparator] : trimmed;
        return string.IsNullOrWhiteSpace(clean)
            ? ApplicationName
            : $"{ApplicationName} {clean}";
    }
}
