using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using HydraHookManager.Models;
using HydraHookManager.Services;
using HydraHookManager.ViewModels;
using HydraHookManager.Views;
using Wpf.Ui;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Wpf.Ui.Markup;
using Page = System.Windows.Controls.Page;

namespace HydraHookManager.Tests;

public class NavigationLayoutTests
{
    private static readonly Lazy<Dispatcher> StaDispatcher = new(StartWpfStaThread);

    [Fact]
    public void Navigation_pages_disable_the_outer_dynamic_scroll_viewer_and_stretch_cards()
    {
        RunOnSta(() =>
        {
            using HwndSource host = CreateHiddenHost(1000, 540);
            NavigationViewContentPresenter presenter = new();
            host.RootVisual = presenter;

            Page defaultPage = new();
            NavigateAndPump(presenter, defaultPage);
            Layout(presenter, 1000, 540);
            Assert.True(presenter.IsDynamicScrollViewerEnabled);
            Assert.True(HasVisualDescendant<DynamicScrollViewer>(presenter));

            MainWindowViewModel viewModel = CreateViewModel();
            ProcessesPage processesPage = new(viewModel, new ContentDialogService());
            ProfilesPage profilesPage = new(
                viewModel,
                new ContentDialogService(),
                new DemoToolsService(new StubHttpClientFactory(), new FakeDllInspector()),
                new FakeNotificationService());

            Assert.False(ScrollViewer.GetCanContentScroll(processesPage));
            Assert.False(ScrollViewer.GetCanContentScroll(profilesPage));

            NavigateAndPump(presenter, processesPage);
            Layout(presenter, 1000, 540);
            Assert.False(presenter.IsDynamicScrollViewerEnabled);
            Assert.False(HasVisualDescendant<DynamicScrollViewer>(presenter));

            NavigateAndPump(presenter, profilesPage);
            Layout(presenter, 1000, 540);
            Assert.False(presenter.IsDynamicScrollViewerEnabled);
            Assert.False(HasVisualDescendant<DynamicScrollViewer>(presenter));

            List<Card> processCards = [.. FindLogicalChildren<Card>(processesPage)];
            Assert.Equal(2, processCards.Count);
            Assert.All(processCards, card =>
            {
                Assert.Equal(VerticalAlignment.Stretch, card.VerticalAlignment);
                Assert.Equal(VerticalAlignment.Stretch, card.VerticalContentAlignment);
            });

            List<Card> profileCards = [.. FindLogicalChildren<Card>(profilesPage)];
            Assert.Equal(2, profileCards.Count);
            Assert.All(profileCards, card =>
            {
                Assert.Equal(VerticalAlignment.Stretch, card.VerticalAlignment);
                Assert.Equal(VerticalAlignment.Stretch, card.VerticalContentAlignment);
            });
        });
    }

    [Fact]
    public async Task Processes_page_keeps_the_process_list_and_dll_pane_inside_the_viewport()
    {
        FakeProcessService processes = new();
        for (int i = 1; i <= 100; i++)
        {
            ProcessInfo process = TestData.Process(i, $"proc-{i}", window: $"Window {i}", created: i * 1000L);
            processes.Processes.Add(process);
            processes.LiveCreationTimes[i] = process.CreationTime!.Value;
        }

        MainWindowViewModel viewModel = CreateViewModel(processes);
        await viewModel.RefreshAsync();
        Assert.Equal(100, viewModel.VisibleProcesses.Count);

        RunOnSta(() =>
        {
            const double viewportWidth = 1000;
            const double viewportHeight = 540;

            using HwndSource host = CreateHiddenHost((int)viewportWidth, (int)viewportHeight);
            NavigationViewContentPresenter presenter = new();
            host.RootVisual = presenter;

            ProcessesPage page = new(viewModel, new ContentDialogService());
            NavigateAndPump(presenter, page);
            Layout(presenter, viewportWidth, viewportHeight);

            Assert.False(presenter.IsDynamicScrollViewerEnabled);
            Assert.False(HasVisualDescendant<DynamicScrollViewer>(presenter));
            Assert.InRange(page.ActualHeight, 1, viewportHeight);

            List<Card> cards = [.. FindLogicalChildren<Card>(page)];
            Assert.Equal(2, cards.Count);
            Assert.All(cards, card =>
            {
                Assert.InRange(card.ActualHeight, 1, viewportHeight);
                Point bottom = card.TranslatePoint(new Point(0, card.ActualHeight), page);
                Assert.InRange(bottom.Y, 1, viewportHeight);
            });
        });
    }

    [Fact]
    public void Profiles_page_fills_the_viewport_height_without_centering_the_list_card()
    {
        MainWindowViewModel viewModel = CreateViewModel();
        viewModel.CreateProfile("Demo tools");
        viewModel.CreateProfile("Gothic 1 Remake");

        RunOnSta(() =>
        {
            const double viewportWidth = 1000;
            const double viewportHeight = 540;

            using HwndSource host = CreateHiddenHost((int)viewportWidth, (int)viewportHeight);
            NavigationViewContentPresenter presenter = new();
            host.RootVisual = presenter;

            ProfilesPage page = new(
                viewModel,
                new ContentDialogService(),
                new DemoToolsService(new StubHttpClientFactory(), new FakeDllInspector()),
                new FakeNotificationService());
            NavigateAndPump(presenter, page);
            Layout(presenter, viewportWidth, viewportHeight);

            Assert.False(presenter.IsDynamicScrollViewerEnabled);
            Assert.False(HasVisualDescendant<DynamicScrollViewer>(presenter));
            Assert.Equal(viewportHeight, page.ActualHeight, precision: 1);

            List<Card> cards = [.. FindLogicalChildren<Card>(page)];
            Assert.Equal(2, cards.Count);
            Assert.All(cards, card =>
            {
                Point top = card.TranslatePoint(new Point(0, 0), page);
                Assert.Equal(0, top.Y, precision: 1);
                Assert.Equal(viewportHeight, card.ActualHeight, precision: 1);
            });

            List<ListBox> listBoxes = [.. FindLogicalChildren<ListBox>(page)];
            Assert.Equal(2, listBoxes.Count);
            Assert.All(listBoxes, listBox => Assert.NotNull(listBox.ItemContainerStyle));
        });
    }

    [Fact]
    public void About_page_fills_the_viewport_without_outer_dynamic_scroll_viewer_and_binds_links()
    {
        RunOnSta(() =>
        {
            const double viewportWidth = 1000;
            const double viewportHeight = 540;

            using HwndSource host = CreateHiddenHost((int)viewportWidth, (int)viewportHeight);
            NavigationViewContentPresenter presenter = new();
            host.RootVisual = presenter;

            AboutViewModel viewModel = new("1.5.0+abc1234");
            AboutPage page = new(viewModel);

            Assert.False(ScrollViewer.GetCanContentScroll(page));

            NavigateAndPump(presenter, page);
            Layout(presenter, viewportWidth, viewportHeight);

            Assert.False(presenter.IsDynamicScrollViewerEnabled);
            Assert.False(HasVisualDescendant<DynamicScrollViewer>(presenter));
            Assert.Equal(viewportHeight, page.ActualHeight, precision: 1);

            Card card = Assert.Single(FindLogicalChildren<Card>(page));
            Assert.Equal(VerticalAlignment.Stretch, card.VerticalAlignment);
            Assert.Equal(VerticalAlignment.Stretch, card.VerticalContentAlignment);
            Assert.Equal(viewportHeight, card.ActualHeight, precision: 1);

            List<HyperlinkButton> links = [.. FindLogicalChildren<HyperlinkButton>(page)];
            Assert.Contains(links, link => link.NavigateUri == AboutInfo.ManagerRepositoryUrl);
            Assert.Contains(links, link => link.NavigateUri == AboutInfo.HydraHookRepositoryUrl);
            Assert.Contains(links, link => link.NavigateUri == AboutInfo.LicenseUrl);
            Assert.Contains(links, link => link.NavigateUri == AboutInfo.IssuesUrl);
            Assert.Contains(links, link => link.NavigateUri == AboutInfo.DonateUrl);
        });
    }

    private static HwndSource CreateHiddenHost(int width, int height)
    {
        return new HwndSource(new HwndSourceParameters("NavigationLayoutTests")
        {
            Width = width,
            Height = height,
            WindowStyle = 0
        });
    }

    private static void Layout(FrameworkElement root, double width, double height)
    {
        root.Width = width;
        root.Height = height;
        root.ApplyTemplate();
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        root.UpdateLayout();
    }

    private static MainWindowViewModel CreateViewModel(FakeProcessService? processes = null)
    {
        return new MainWindowViewModel(
            processes ?? new FakeProcessService(),
            new FakeInjectorService(),
            new FakeSettingsService(),
            new FakeElevationService(),
            new FakeUpdateCheckService(),
            new FakeNotificationService(),
            new FakeModuleScanner(),
            new FakeInjectionStateService(),
            new FakeDllInspector(),
            new FakeEngineStateService());
    }

    private static void NavigateAndPump(NavigationViewContentPresenter presenter, object content)
    {
        DispatcherFrame frame = new();
        bool navigated = false;
        void OnNavigated(object sender, NavigationEventArgs e)
        {
            if (ReferenceEquals(e.Content, content))
            {
                navigated = true;
                frame.Continue = false;
            }
        }

        DispatcherTimer timeout = new() { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            frame.Continue = false;
        };

        presenter.Navigated += OnNavigated;
        try
        {
            if (!presenter.Navigate(content))
            {
                throw new InvalidOperationException("NavigationViewContentPresenter.Navigate returned false.");
            }

            if (!navigated)
            {
                timeout.Start();
                Dispatcher.PushFrame(frame);
            }
        }
        finally
        {
            timeout.Stop();
            presenter.Navigated -= OnNavigated;
        }

        Assert.True(navigated, "Navigation did not complete within the timeout.");
    }

    private static IEnumerable<T> FindLogicalChildren<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object? child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject dependency)
            {
                continue;
            }

            if (dependency is T match)
            {
                yield return match;
            }

            foreach (T nested in FindLogicalChildren<T>(dependency))
            {
                yield return nested;
            }
        }
    }

    private static bool HasVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T || HasVisualDescendant<T>(child))
            {
                return true;
            }
        }

        return false;
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        StaDispatcher.Value.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static Dispatcher StartWpfStaThread()
    {
        using ManualResetEventSlim ready = new(false);
        Dispatcher? dispatcher = null;
        Exception? startupError = null;
        Thread thread = new(() =>
        {
            try
            {
                Application app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
                app.Resources.MergedDictionaries.Add(new ControlsDictionary());
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/HydraHookManager;component/Views/DllListResources.xaml", UriKind.Absolute)
                });

                dispatcher = Dispatcher.CurrentDispatcher;
            }
            catch (Exception ex)
            {
                startupError = ex;
                return;
            }
            finally
            {
                ready.Set();
            }

            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "WpfLayoutTestSta"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        if (startupError is not null)
        {
            ExceptionDispatchInfo.Capture(startupError).Throw();
        }

        return dispatcher!;
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
