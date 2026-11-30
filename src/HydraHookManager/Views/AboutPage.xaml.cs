using System.Windows.Controls;
using HydraHookManager.ViewModels;

namespace HydraHookManager.Views;

public partial class AboutPage : Page
{
    public AboutPage(AboutViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
