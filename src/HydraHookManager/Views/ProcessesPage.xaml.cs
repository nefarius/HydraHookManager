using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using HydraHookManager.Models;
using HydraHookManager.ViewModels;
using Microsoft.Win32;
using Wpf.Ui;
using Wpf.Ui.Controls;
using Wpf.Ui.Extensions;
using GridView = System.Windows.Controls.GridView;
using GridViewColumn = System.Windows.Controls.GridViewColumn;
using GridViewColumnHeader = System.Windows.Controls.GridViewColumnHeader;
using GridViewColumnHeaderRole = System.Windows.Controls.GridViewColumnHeaderRole;
using Page = System.Windows.Controls.Page;
using TextBox = System.Windows.Controls.TextBox;

namespace HydraHookManager.Views;

public partial class ProcessesPage : Page
{
    private readonly MainWindowViewModel _viewModel;
    private readonly IContentDialogService _contentDialogService;
    private double _requestedDllPaneHeight = WindowPlacementPolicy.DefaultDllPaneHeight;
    private double _appliedDllPaneHeight = WindowPlacementPolicy.DefaultDllPaneHeight;

    public ProcessesPage(MainWindowViewModel viewModel, IContentDialogService contentDialogService)
    {
        _viewModel = viewModel;
        _contentDialogService = contentDialogService;
        DataContext = viewModel;
        InitializeComponent();
        ApplySavedDllPaneHeight();
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Loaded += (_, _) =>
        {
            UpdateSortIndicators();
            UpdateDllPaneLimit();
        };
    }

    private void ApplySavedDllPaneHeight()
    {
        _requestedDllPaneHeight = WindowPlacementPolicy.ClampDllPaneHeight(_viewModel.Settings.DllPaneHeight);
        _appliedDllPaneHeight = _requestedDllPaneHeight;
        DllPaneRow.Height = new GridLength(_requestedDllPaneHeight);
    }

    private void RootLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged)
        {
            UpdateDllPaneLimit();
        }
    }

    private void DllPaneSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        UpdateDllPaneLimit();
        PersistDllPaneHeight();
    }

    private void DllPaneSplitter_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down)
        {
            UpdateDllPaneLimit();
            PersistDllPaneHeight();
        }
    }

    private void PersistDllPaneHeight()
    {
        _viewModel.Settings.DllPaneHeight = WindowPlacementPolicy.ClampDllPaneHeight(_requestedDllPaneHeight);
    }

    private void UpdateDllPaneLimit()
    {
        if (RootLayout.ActualHeight <= 0)
        {
            return;
        }

        double chrome = SplitterRow.ActualHeight + ActionRow.ActualHeight;
        double available = RootLayout.ActualHeight - chrome - WindowPlacementPolicy.ProcessListMinHeight;
        double shown = DllPaneRow.Height.IsAbsolute ? DllPaneRow.Height.Value : _requestedDllPaneHeight;
        (double requested, double display) = WindowPlacementPolicy.ResolveDllPaneSize(
            _requestedDllPaneHeight,
            shown,
            _appliedDllPaneHeight,
            available);
        _requestedDllPaneHeight = requested;
        _appliedDllPaneHeight = display;
        double floor = Math.Min(WindowPlacementPolicy.MinDllPaneHeight, display);
        DllPaneRow.MinHeight = floor;
        DllPaneRow.MaxHeight = Math.Max(floor, Math.Min(WindowPlacementPolicy.MaxDllPaneHeight, Math.Max(0, available)));
        if (Math.Abs(shown - display) > 0.5)
        {
            DllPaneRow.Height = new GridLength(display);
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.SortKey) or nameof(MainWindowViewModel.SortDescending))
        {
            UpdateSortIndicators();
        }
    }

    private async void SaveAsProfileButton_Click(object sender, RoutedEventArgs e)
    {
        TextBox nameBox = new()
        {
            Text = "",
            MinWidth = 280
        };
        ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
            new SimpleContentDialogCreateOptions
            {
                Title = "Save as profile",
                Content = nameBox,
                PrimaryButtonText = "Save",
                CloseButtonText = "Cancel"
            });
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        _viewModel.SaveManualDllsAsProfile(nameBox.Text);
    }

    private void ProcessFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _ = _viewModel.SetFilterAsync(((TextBox)sender).Text);
    }

    private void ProcessListView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        ProcessInfo? process = FindProcess(source);
        if (process is not null)
        {
            ProcessListView.SelectedItem = process;
        }
    }

    private static ProcessInfo? FindProcess(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is FrameworkElement element && element.DataContext is ProcessInfo process)
            {
                return process;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void ProcessListView_ColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader header
            || header.Role != GridViewColumnHeaderRole.Normal
            || header.Column is not { } column)
        {
            return;
        }

        string? key = ProcessSort.GetKey(column);
        if (!string.IsNullOrEmpty(key))
        {
            _viewModel.SortBy(key);
        }
    }

    private void ProcessListView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            UpdateProcessColumnWidths();
        }
    }

    private void UpdateProcessColumnWidths()
    {
        const double NAME_MIN = 160;
        const double WINDOW_MIN = 180;
        double available = ProcessListView.ActualWidth - FixedColumnWidth() - SystemParameters.VerticalScrollBarWidth - 8;
        if (available <= 0 || double.IsNaN(available))
        {
            return;
        }

        double name = Math.Max(NAME_MIN, available * 0.45);
        double window = available - name;
        if (window < WINDOW_MIN)
        {
            window = WINDOW_MIN;
            name = Math.Max(NAME_MIN, available - window);
        }

        NameColumn.Width = name;
        WindowColumn.Width = window;
    }

    private double FixedColumnWidth()
    {
        if (ProcessListView.View is not GridView view)
        {
            return 0;
        }

        double width = 0;
        foreach (GridViewColumn column in view.Columns)
        {
            string? key = ProcessSort.GetKey(column);
            if (key is ProcessListPolicy.KeyName or ProcessListPolicy.KeyWindowTitle)
            {
                continue;
            }

            double columnWidth = column.ActualWidth;
            if (columnWidth <= 0 || double.IsNaN(columnWidth))
            {
                columnWidth = column.Width;
            }

            if (columnWidth > 0 && !double.IsNaN(columnWidth))
            {
                width += columnWidth;
            }
        }

        return width;
    }

    private void UpdateSortIndicators()
    {
        if (ProcessListView.View is not GridView view)
        {
            return;
        }

        foreach (GridViewColumn column in view.Columns)
        {
            string? label = ProcessSort.GetLabel(column);
            if (string.IsNullOrEmpty(label))
            {
                continue;
            }

            column.Header = ProcessSort.GetKey(column) == _viewModel.SortKey
                ? label + (_viewModel.SortDescending ? " \u25BC" : " \u25B2")
                : label;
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
            _viewModel.AddDlls(dialog.FileNames);
        }
    }

    private void DllListBox_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = GetDroppedDlls(e).Any() ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DllListBox_Drop(object sender, DragEventArgs e)
    {
        _viewModel.AddDlls(GetDroppedDlls(e));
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
