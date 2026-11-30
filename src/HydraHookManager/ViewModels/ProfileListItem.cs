using CommunityToolkit.Mvvm.ComponentModel;
using HydraHookManager.Models;

namespace HydraHookManager.ViewModels;

/// <summary>
///     One row in the Profiles page list. Wraps a persisted <see cref="InjectionProfile"/>.
/// </summary>
public sealed partial class ProfileListItem : ObservableObject
{
    public ProfileListItem(InjectionProfile profile)
    {
        Profile = profile;
    }

    public InjectionProfile Profile { get; }

    public string Name => Profile.Name;

    public string TargetSubtitle =>
        string.IsNullOrWhiteSpace(Profile.Watch?.Target) ? "No target executable" : Profile.Watch.Target;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isArmed;

    public bool RememberAutoLoad => Profile.RememberAutoLoad;

    public string StatusText => IsArmed ? "Watching" : RememberAutoLoad ? "Auto-load" : "";

    public void Refresh()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(TargetSubtitle));
        OnPropertyChanged(nameof(RememberAutoLoad));
        OnPropertyChanged(nameof(StatusText));
    }
}
