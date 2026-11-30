using HydraHookManager.Models;
using HydraHookManager.ViewModels;

namespace HydraHookManager.Tests;

public class AboutInfoTests
{
    [Theory]
    [InlineData(null, "HydraHook Manager")]
    [InlineData("", "HydraHook Manager")]
    [InlineData("   ", "HydraHook Manager")]
    [InlineData("1.4.0", "HydraHook Manager 1.4.0")]
    [InlineData("1.4.0+abcdef1234", "HydraHook Manager 1.4.0")]
    [InlineData("1.4.0-pre.1+abcdef1234", "HydraHook Manager 1.4.0-pre.1")]
    [InlineData("  2.0.0+meta  ", "HydraHook Manager 2.0.0")]
    public void FormatDisplayVersion_strips_build_metadata(string? raw, string expected)
    {
        Assert.Equal(expected, AboutInfo.FormatDisplayVersion(raw));
    }

    [Fact]
    public void Repository_license_and_credit_urls_are_valid_https_uris()
    {
        string[] primaryUrls =
        [
            AboutInfo.ManagerRepositoryUrl,
            AboutInfo.HydraHookRepositoryUrl,
            AboutInfo.LicenseUrl,
            AboutInfo.IssuesUrl,
            AboutInfo.DonateUrl
        ];

        Assert.All(primaryUrls, AssertValidHttpsUri);
        Assert.NotEmpty(AboutInfo.Credits);
        Assert.All(AboutInfo.Credits, credit =>
        {
            Assert.False(string.IsNullOrWhiteSpace(credit.Label));
            Assert.False(string.IsNullOrWhiteSpace(credit.Description));
            AssertValidHttpsUri(credit.Url);
        });
    }

    [Fact]
    public void ViewModel_exposes_version_copyright_license_and_links()
    {
        AboutViewModel vm = new("1.2.3+deadbeef");

        Assert.Equal("HydraHook Manager", vm.ApplicationName);
        Assert.Equal("HydraHook Manager 1.2.3", vm.AppVersion);
        Assert.Contains("Benjamin Höglinger-Stelzer", vm.CopyrightNotice);
        Assert.Contains("MIT License", vm.LicenseSummary);
        Assert.Contains("WITHOUT WARRANTY OF ANY KIND", vm.NoWarrantyText);
        Assert.Equal("https://github.com/nefarius/HydraHookManager", vm.ManagerRepositoryUrl);
        Assert.Equal("https://github.com/nefarius/HydraHook", vm.HydraHookRepositoryUrl);
        Assert.Equal("https://github.com/nefarius/HydraHookManager/blob/master/LICENSE", vm.LicenseUrl);
        Assert.Contains(vm.Credits, c => c.Label == "Injector");
        Assert.Contains(vm.Credits, c => c.Label == "WPF-UI");
    }

    private static void AssertValidHttpsUri(string url)
    {
        Assert.True(Uri.TryCreate(url, UriKind.Absolute, out Uri? uri), $"Invalid URI: {url}");
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
    }
}
