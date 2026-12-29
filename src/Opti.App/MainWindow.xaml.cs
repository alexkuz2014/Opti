using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Media;
using Opti.App.Views;
using System.Windows.Threading;
using Opti.ViewModels;

namespace Opti.App;

public partial class MainWindow : Window
{
    private readonly HwndSourceHook _closeHook;
    private HwndSource? _source;
    private readonly DispatcherTimer _focusMonitor;
    private ResourcesViewModel? _focusOwner;
    private MainViewModel? _navigationOwner;
    private long _resultRevealRequest;

    public MainWindow()
    {
        _closeHook = CheckCloseCommand;
        InitializeComponent();
        _focusMonitor = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _focusMonitor.Tick += ObserveFocus;
        DataContextChanged += BindOwners;
        BindNavigationOwner(DataContext as MainViewModel);
        AttachFocusOwner((DataContext as MainViewModel)?.Resources);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _source?.AddHook(_closeHook);
    }

    private nint CheckCloseCommand(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // Только стандартная команда рамки окна. Её источник неизвестен.
        // Не отменяем WM_CLOSE, выход из сеанса или завершение приложения.
        const int WmSysCommand = 0x0112, ScClose = 0xF060;
        if (!handled && msg == WmSysCommand && (wParam & ~0xF) == ScClose
            && !Dispatcher.HasShutdownStarted && DataContext is MainViewModel main && main.TryDeferWindowClose())
            handled = true;
        return 0;
    }

    private void BindOwners(object sender, DependencyPropertyChangedEventArgs e)
    {
        var main = e.NewValue as MainViewModel;
        BindNavigationOwner(main);
        AttachFocusOwner(main?.Resources);
    }

    private void BindNavigationOwner(MainViewModel? owner)
    {
        ++_resultRevealRequest;
        if (_navigationOwner is { } previous)
        {
            previous.PropertyChanged -= OnNavigationChanged;
            previous.QuickMonitor.ResultRequested -= OnMonitorResultRequested;
        }
        _navigationOwner = owner;
        if (owner is not null)
        {
            owner.PropertyChanged += OnNavigationChanged;
            owner.QuickMonitor.ResultRequested += OnMonitorResultRequested;
        }
        RevealActiveTool();
    }

    private void OnNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            ++_resultRevealRequest;
            RevealActiveTool();
        }
    }

    // Internal review links may open a tool directly. Reveal its selected rail item without invoking it again.
    private void RevealActiveTool()
    {
        if (_navigationOwner is { } main && main.NavTools.Any(item => ReferenceEquals(item.Page(), main.CurrentPage)))
            ToolsMenu.IsExpanded = true;
    }

    // Explicit result shortcut only. Wait for the current page template, never locate a stale or hidden view.
    private void OnMonitorResultRequested(object? sender, EventArgs e)
    {
        if (_navigationOwner is not { } expected || !ReferenceEquals(sender, expected.QuickMonitor)
            || !ReferenceEquals(expected.CurrentPage, expected.Home) || !expected.QuickMonitor.HasResult) return;
        long request = ++_resultRevealRequest;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (request != _resultRevealRequest || !IsLoaded || !IsVisible || !PageHost.IsLoaded
                || !ReferenceEquals(_navigationOwner, expected) || !ReferenceEquals(expected.CurrentPage, expected.Home)
                || !ReferenceEquals(PageHost.Content, expected.Home) || !expected.QuickMonitor.HasResult) return;
            FindCurrentLoadedHome(PageHost, expected.Home)?.RevealMonitorResult();
        }));
    }

    private static HomeView? FindCurrentLoadedHome(DependencyObject root, HomeViewModel expected)
    {
        if (root is HomeView home)
            return home.IsLoaded && home.IsVisible && ReferenceEquals(home.DataContext, expected) ? home : null;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindCurrentLoadedHome(VisualTreeHelper.GetChild(root, i), expected) is { } result) return result;
        }
        return null;
    }

    // Countdown and percent are intentionally NOT live-region announcements. Announce real state transitions only.
    private void OnMonitorStatusUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is not FrameworkElement element || !element.IsLoaded) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (element.IsVisible)
                UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }));
    }

    private void AttachFocusOwner(ResourcesViewModel? owner)
    {
        if (ReferenceEquals(_focusOwner, owner)) return;
        var previous = _focusOwner;
        if (previous is not null) previous.PropertyChanged -= OnFocusChanged;
        _focusOwner = owner;
        previous?.ShutdownBackgroundFocus();
        if (_focusOwner is not null) _focusOwner.PropertyChanged += OnFocusChanged;
        UpdateFocusMonitor();
    }

    private void OnFocusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ResourcesViewModel.CanStopFocus) or nameof(ResourcesViewModel.CanRestorePlacement)) UpdateFocusMonitor();
    }

    private void UpdateFocusMonitor()
    {
        if (_focusOwner is { } owner && (owner.CanStopFocus || owner.CanRestorePlacement)) _focusMonitor.Start();
        else _focusMonitor.Stop();
    }

    private void ObserveFocus(object? sender, EventArgs e) => _focusOwner?.ObserveBackgroundFocus();

    protected override void OnClosed(EventArgs e)
    {
        _focusMonitor.Stop();
        _focusMonitor.Tick -= ObserveFocus;
        DataContextChanged -= BindOwners;
        BindNavigationOwner(null);
        AttachFocusOwner(null);
        if (_source is { IsDisposed: false }) _source.RemoveHook(_closeHook);
        _source = null;
        base.OnClosed(e);
    }
}
