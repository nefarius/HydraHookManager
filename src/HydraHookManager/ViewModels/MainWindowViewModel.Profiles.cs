using System.IO;
using HydraHookManager.Models;
using HydraHookManager.Services;

namespace HydraHookManager.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal void DismissDemoToolsPrompt()
    {
        Settings.DismissedDemoToolsPrompt = true;
        SaveSettings();
    }

    internal void RegisterDemoTools(string directory)
    {
        Settings.DemoToolsPath = directory;
        Settings.DismissedDemoToolsPrompt = true;
        OnPropertyChanged(nameof(GothicLocksmithPath));

        const string profileName = "Demo tools";
        if (FindProfile(profileName) is null)
        {
            Settings.Profiles.Add(new InjectionProfile
            {
                Name = profileName,
                Dlls = DemoToolsService.Tools.Values.Select(name => Path.Combine(directory, name))
                    .Where(File.Exists).Select(path => new DllEntrySetting { Path = path, IsChecked = false }).ToList()
            });
            ProfileNames.Add(profileName);
            if (DllItems.Count == 0 && ActiveProfileName is null)
            {
                ActiveProfileName = profileName;
            }
        }

        SaveSettings();
        bool hasLocksmith = File.Exists(Path.Combine(directory, LocksmithDllName));
        _notifications.Show("Demo tools", hasLocksmith
            ? "Installed the demo tools. Locksmith is available in the Gothic profile."
            : "Installed the demo tools. This HydraHook release does not include Locksmith yet.",
            NotificationSeverity.Success);
    }

    internal void ImportPortableProfile(PortableProfile portable)
    {
        string name = portable.Name.Trim();
        if (FindProfile(name) is not null)
        {
            _notifications.Show("Import profile", $"A profile named “{name}” already exists.", NotificationSeverity.Warning);
            return;
        }

        List<DllEntrySetting> entries = [];
        foreach (string tool in portable.Tools)
        {
            string file = DemoToolsService.Tools[tool];
            string? directory = Settings.DemoToolsPath;
            string path = tool.Equals("locksmith", StringComparison.OrdinalIgnoreCase)
                ? GothicLocksmithPath
                : directory is null ? "" : Path.Combine(directory, file);
            if (!Path.IsPathFullyQualified(path)
                || _dllInspector.Inspect(path) is not { Status: DllFileStatus.Ok, Architecture: DllArchitecture.X64 })
            {
                _notifications.Show("Import profile", $"{file} is unavailable. Download demo tools or configure Locksmith first.",
                    NotificationSeverity.Warning);
                return;
            }

            entries.Add(new DllEntrySetting { Path = path });
        }

        Settings.Profiles.Add(new InjectionProfile { Name = name, Dlls = entries, Watch = portable.Watch });
        ProfileNames.Add(name);
        ActiveProfileName = name;
        _notifications.Show("Import profile", $"Imported “{name}”.", NotificationSeverity.Success);
    }
}
