using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Opti.ViewModels;

namespace Opti.App;

public partial class MainWindow : Window
{
    private readonly HwndSourceHook _closeHook;
    private HwndSource? _source;
    private readonly DispatcherTimer _focusMonitor;
    private ResourcesViewModel? _focusOwner;

    public MainWindow()
    {
        _closeHook = CheckCloseCommand;
        InitializeComponent();
        _focusMonitor = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _focusMonitor.Tick += ObserveFocus;
        DataContextChanged += BindFocusOwner;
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

    private void BindFocusOwner(object sender, DependencyPropertyChangedEventArgs e) =>
        AttachFocusOwner((e.NewValue as MainViewModel)?.Resources);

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
        DataContextChanged -= BindFocusOwner;
        AttachFocusOwner(null);
        if (_source is { IsDisposed: false }) _source.RemoveHook(_closeHook);
        _source = null;
        base.OnClosed(e);
    }
}
