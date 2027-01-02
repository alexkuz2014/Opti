using System.ComponentModel;

namespace Opti.ViewModels;

/// <summary>Admission for Opti's own 5-second game-policy timer only. Does not grant
/// consent, sample processes, modify settings, or claim a change in game performance.
/// The application supplies its dispatcher timer; all methods run on its UI thread.</summary>
public sealed class OwnedGamePollingTimer : IDisposable
{
    private readonly GameViewModel _owner;
    private readonly Action<bool> _setEnabled;
    private readonly Func<bool> _isEnabled;
    private bool _disposed;

    public OwnedGamePollingTimer(GameViewModel owner, Action<bool> setEnabled, Func<bool> isEnabled)
    {
        _owner = owner;
        _setEnabled = setEnabled;
        _isEnabled = isEnabled;
        _owner.PropertyChanged += Observe;
        Reconcile(owner.BackgroundPollingRequested);
    }

    private void Observe(object? sender, PropertyChangedEventArgs e)
    {
        if (!_disposed && ReferenceEquals(sender, _owner) &&
            e.PropertyName == nameof(GameViewModel.BackgroundPollingRequested))
            Reconcile(_owner.BackgroundPollingRequested);
    }

    private void Reconcile(bool requested)
    {
        // Observe actual timer state before changing it, then read it back. No retry,
        // no unconfirmed success label; a stale queued Tick still has its original guard.
        try
        {
            if (_isEnabled() != requested) _setEnabled(requested);
            if (_isEnabled() == requested)
            {
                _owner.OwnPollingStatus = requested
                    ? "Opti: таймер проверки игрового режима включён."
                    : "Opti: таймер проверки игрового режима остановлен.";
                return;
            }
        }
        catch { /* scheduler unavailable: retain the original independent Tick guard */ }
        _owner.OwnPollingStatus = "Opti: состояние таймера игрового режима не подтверждено.";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _owner.PropertyChanged -= Observe;
        Reconcile(false);
    }
}
