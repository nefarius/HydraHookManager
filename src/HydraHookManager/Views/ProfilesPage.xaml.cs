using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HydraHookManager.Models;
using HydraHookManager.Services;
using HydraHookManager.ViewModels;
using Microsoft.Win32;
using Wpf.Ui;
using Wpf.Ui.Controls;
using Wpf.Ui.Extensions;
using Page = System.Windows.Controls.Page;
using TextBox = System.Windows.Controls.TextBox;

namespace HydraHookManager.Views;

public partial class ProfilesPage : Page
{
    private readonly MainWindowViewModel _viewModel;
    private readonly IContentDialogService _contentDialogService;
    private readonly DemoToolsService _demoTools;
    private readonly INotificationService _notifications;
    private bool _downloadingDemoTools;

    public ProfilesPage(
        MainWindowViewModel viewModel,
        IContentDialogService contentDialogService,
        DemoToolsService demoTools,
        INotificationService notifications)
    {
        _viewModel = viewModel;
        _contentDialogService = contentDialogService;
        _demoTools = demoTools;
        _notifications = notifications;
        DataContext = viewModel;
        InitializeComponent();
    }

    private async void NewProfileButton_Click(object sender, RoutedEventArgs e)
    {
        string? name = await PromptNameAsync("New profile", "Profile");
        if (name is not null)
        {
            _viewModel.CreateProfile(name);
        }
    }

    private async void RenameProfileButton_Click(object sender, RoutedEventArgs e)
    {
        string? name = await PromptNameAsync("Rename profile", _viewModel.SelectedProfileItem?.Name ?? "");
        if (name is not null)
        {
            _viewModel.RenameSelectedProfile(name);
        }
    }

    private async Task<string?> PromptNameAsync(string title, string initial)
    {
        TextBox nameBox = new()
        {
            Text = initial,
            MinWidth = 280
        };
        ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
            new SimpleContentDialogCreateOptions
            {
                Title = title,
                Content = nameBox,
                PrimaryButtonText = "Save",
                CloseButtonText = "Cancel"
            });
        return result == ContentDialogResult.Primary ? nameBox.Text : null;
    }

    private async void ImportProfile_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Filter = "HydraHook Manager profiles (*.hhprofile)|*.hhprofile",
            Title = "Import a HydraHook Manager profile"
        };
        if (dialog.ShowDialog() == true)
        {
            await ConfirmProfileImportAsync(dialog.FileName);
        }
    }

    internal Task ImportProfileFromPathAsync(string path)
    {
        return ConfirmProfileImportAsync(path);
    }

    private async Task ConfirmProfileImportAsync(string path)
    {
        try
        {
            PortableProfile profile = PortableProfile.Read(path);
            string tools = string.Join(", ", profile.Tools.Select(tool => DemoToolsService.Tools[tool]));
            string watch = profile.Watch is WatchConfig config
                ? $"{Environment.NewLine}Watch target when armed: {config.Target}"
                : "";
            ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
                new SimpleContentDialogCreateOptions
                {
                    Title = "Import profile",
                    Content = $"“{profile.Name.Trim()}”{Environment.NewLine}{tools}{watch}",
                    PrimaryButtonText = "Import",
                    CloseButtonText = "Cancel"
                });
            if (result == ContentDialogResult.Primary)
            {
                _viewModel.ImportPortableProfile(profile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        {
            _notifications.Show("Import profile failed", ex.Message, NotificationSeverity.Error);
        }
    }

    private void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new()
        {
            Filter = "HydraHook Manager profiles (*.hhprofile)|*.hhprofile",
            Title = "Export profile",
            FileName = (_viewModel.SelectedProfileItem?.Name ?? "profile") + PortableProfile.Extension
        };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.ExportSelectedProfile(dialog.FileName);
        }
    }

    private async void DownloadDemoTools_Click(object sender, RoutedEventArgs e)
    {
        await DownloadDemoToolsAsync();
    }

    internal async Task DownloadDemoToolsAsync(bool automatic = false)
    {
        if (_downloadingDemoTools || (automatic && !_viewModel.HasFollowedDemos))
        {
            return;
        }

        _downloadingDemoTools = true;
        DemoToolsButton.IsEnabled = false;
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(automatic ? 20 : 120));
            string? expected = null;
            if (automatic)
            {
                expected = await _demoTools.LatestDigestAsync(timeout.Token);
                if (!_viewModel.NeedsDemoDownload(expected))
                {
                    return;
                }
            }

            _notifications.Show("Demo tools", "Downloading the official HydraHook samples…", NotificationSeverity.Info);
            var install = await _demoTools.DownloadAsync(expected, timeout.Token);
            if (!_viewModel.RegisterDemoTools(install.Directory, install.Digest, automatic))
            {
                // DownloadAsync creates a unique staging directory for this attempt.
                Directory.Delete(install.Directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            or OperationCanceledException or InvalidDataException or JsonException)
        {
            _notifications.Show("Demo tools download failed", ex.Message, NotificationSeverity.Error);
        }
        finally
        {
            DemoToolsButton.IsEnabled = true;
            _downloadingDemoTools = false;
        }
    }

    private void BrowseTargetButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "Choose a target executable",
            Filter = "Executables (*.exe)|*.exe|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.SetSelectedProfileTarget(dialog.FileName);
        }
    }

    private async void PickRunningButton_Click(object sender, RoutedEventArgs e)
    {
        List<ProcessInfo> processes = _viewModel.CurrentProcesses
            .Where(process => !string.IsNullOrWhiteSpace(process.ExePath))
            .GroupBy(process => process.ExePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (processes.Count == 0)
        {
            _notifications.Show("Profile", "No running processes with an executable path were found.", NotificationSeverity.Warning);
            return;
        }

        System.Windows.Controls.ListBox list = new()
        {
            MinWidth = 420,
            MinHeight = 220,
            MaxHeight = 360,
            DisplayMemberPath = nameof(ProcessInfo.ExePath),
            ItemsSource = processes
        };
        ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
            new SimpleContentDialogCreateOptions
            {
                Title = "Pick a running executable",
                Content = list,
                PrimaryButtonText = "Use this executable",
                CloseButtonText = "Cancel"
            });
        if (result == ContentDialogResult.Primary && list.SelectedItem is ProcessInfo selected)
        {
            _viewModel.SetSelectedProfileTarget(selected.ExePath);
        }
    }

    private void AddDllButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Filter = "DLL files (*.dll)|*.dll|All files (*.*)|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.AddProfileDlls(dialog.FileNames);
        }
    }

    private void DllListBox_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = GetDroppedDlls(e).Any() ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DllListBox_Drop(object sender, DragEventArgs e)
    {
        _viewModel.AddProfileDlls(GetDroppedDlls(e));
        e.Handled = true;
    }

    private static IEnumerable<string> GetDroppedDlls(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files)
        {
            return [];
        }

        return files.Where(file => string.Equals(Path.GetExtension(file), ".dll", StringComparison.OrdinalIgnoreCase));
    }
}
