using HydraHookManager.Models;
using HydraHookManager.Services;

namespace HydraHookManager.ViewModels;

public sealed class AboutViewModel
{
    public AboutViewModel()
        : this(GitHubUpdateCheckService.GetLocalVersionString())
    {
    }

    internal AboutViewModel(string? rawVersion)
    {
        AppVersion = AboutInfo.FormatDisplayVersion(rawVersion);
    }

    public string ApplicationName => AboutInfo.ApplicationName;
    public string AppVersion { get; }
    public string Tagline => AboutInfo.Tagline;
    public string CopyrightNotice => AboutInfo.CopyrightNotice;
    public string LicenseSummary => AboutInfo.LicenseSummary;
    public string RedistributionNote => AboutInfo.RedistributionNote;
    public string DisclaimerIntro => AboutInfo.DisclaimerIntro;
    public string NoWarrantyText => AboutInfo.NoWarrantyText;
    public string ManagerRepositoryUrl => AboutInfo.ManagerRepositoryUrl;
    public string HydraHookRepositoryUrl => AboutInfo.HydraHookRepositoryUrl;
    public string LicenseUrl => AboutInfo.LicenseUrl;
    public string IssuesUrl => AboutInfo.IssuesUrl;
    public string DonateUrl => AboutInfo.DonateUrl;
    public IReadOnlyList<AboutLink> Credits => AboutInfo.Credits;
}
