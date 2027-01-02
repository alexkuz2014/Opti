using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Opti.App.Services;

/// <summary>Owned visible window registration only; no power requests or machine state changes.</summary>
internal sealed class WindowPowerNotifications : IDisposable
{
    private const int WmPowerBroadcast = 0x0218, ApmSuspend = 0x0004, ApmResumeAutomatic = 0x0012;
    private const uint DeviceNotifyWindowHandle = 0;
    private readonly HwndSource _source;
    private readonly Action _suspend, _resume;
    private readonly HwndSourceHook _hook;
    private nint _registration;
    private bool _disposed;

    private WindowPowerNotifications(HwndSource source, Action suspend, Action resume)
    {
        _source = source;
        _suspend = suspend;
        _resume = resume;
        _hook = OnPowerBroadcast;
    }

    // https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-registersuspendresumenotification
    // Register the exact already-created HWND; never create a hidden notification window.
    public static WindowPowerNotifications? TryAttach(Window window, Action suspend, Action resume)
    {
        if (!window.Dispatcher.CheckAccess() || window.Dispatcher.HasShutdownStarted) return null;
        nint handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || HwndSource.FromHwnd(handle) is not { IsDisposed: false } source) return null;
        var owner = new WindowPowerNotifications(source, suspend, resume);
        try
        {
            source.AddHook(owner._hook);
            owner._registration = RegisterSuspendResumeNotification(handle, DeviceNotifyWindowHandle);
            if (owner._registration != 0) return owner;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        owner.Dispose();
        return null;
    }

    // No STA wait or sleep veto. PBT_APMRESUMESUSPEND may follow automatic resume;
    // only one notification class is consumed. The VM also rejects duplicate edges.
    private nint OnPowerBroadcast(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed || _registration == 0 || message != WmPowerBroadcast || hwnd != _source.Handle ||
            _source.Dispatcher.HasShutdownStarted || _source.Dispatcher.HasShutdownFinished) return 0;
        if (wParam == ApmSuspend) _suspend();
        else if (wParam == ApmResumeAutomatic) _resume();
        // Leave message handling to WPF/DefWindowProc; do not veto or consume system messages.
        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_source.IsDisposed) _source.RemoveHook(_hook);
        var registration = _registration;
        _registration = 0;
        if (registration != 0) _ = UnregisterSuspendResumeNotification(registration);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint RegisterSuspendResumeNotification(nint recipient, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterSuspendResumeNotification(nint registration);
}
