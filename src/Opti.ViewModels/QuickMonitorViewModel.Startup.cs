using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // UI-dispatcher owned lifecycle. No separate process, ETW, hardware wake-up, profile
    // collection, journal/DEV output, active network probes or system mutations on open.
    private bool _startupOpened;
    private bool _startupInitializationFailed;
    private int _startupHolds;
    private CancellationTokenSource? _startupLifetime;
    private CancellationTokenSource? _startupWindow;
    private Task? _startupTask;
    public bool StartupObservationControlsAvailable => _startupOpened && !_startupInitializationFailed && !_shutdown;
    public bool StartupObservationEnabled => main.Services.Settings.StartupPassiveObservation;
    [ObservableProperty] private bool _isStartupObservationRunning;
    [ObservableProperty] private string _startupObservationStatus = "Фоновое наблюдение запускается после открытия Opti.";
    [ObservableProperty] private string? _startupObservationSummary;
    [ObservableProperty] private double _startupObservationProgress;

    /// <summary>Explicit application startup only, after session recovery and visible window creation.</summary>
    public void StartStartupObservation()
    {
        if (_shutdown || _startupOpened || _startupInitializationFailed) return;
        _startupOpened = true;
        NotifyStartupObservationControls();
        if (!StartupObservationEnabled) StartupObservationStatus = "Фоновое наблюдение выключено.";
        else EnsureStartupObservation();
    }

    internal void ReportStartupObservationInitializationFailed()
    {
        if (_shutdown || _startupOpened) return;
        _startupInitializationFailed = true;
        StartupObservationStatus = "Фоновое наблюдение не запущено: не удалось завершить подготовку Opti. Проверьте раздел «История» и откройте Opti снова.";
        NotifyStartupObservationControls();
    }

    private void NotifyStartupObservationControls()
    {
        OnPropertyChanged(nameof(StartupObservationControlsAvailable));
        PauseStartupObservationCommand.NotifyCanExecuteChanged();
        ResumeStartupObservationCommand.NotifyCanExecuteChanged();
    }

    private bool CanPauseStartupObservation() => StartupObservationControlsAvailable && StartupObservationEnabled;
    private bool CanResumeStartupObservation() => StartupObservationControlsAvailable && !StartupObservationEnabled && Available;

    [RelayCommand(CanExecute = nameof(CanPauseStartupObservation))]
    private void PauseStartupObservation() => SetStartupObservationEnabled(false);

    [RelayCommand(CanExecute = nameof(CanResumeStartupObservation))]
    private void ResumeStartupObservation() => SetStartupObservationEnabled(true);

    private void SetStartupObservationEnabled(bool enabled)
    {
        if (!StartupObservationControlsAvailable || StartupObservationEnabled == enabled) return;
        // The live preference takes effect even if saving is refused (e.g. portable read-only path).
        main.Services.Settings.StartupPassiveObservation = enabled;
        if (!enabled)
        {
            _startupLifetime?.Cancel();
            StartupObservationStatus = "Фоновое наблюдение выключено.";
            StartupObservationProgress = 0;
        }
        OnPropertyChanged(nameof(StartupObservationEnabled));
        PauseStartupObservationCommand.NotifyCanExecuteChanged();
        ResumeStartupObservationCommand.NotifyCanExecuteChanged();
        try { main.Services.Settings.Save(Path.Combine(main.Services.DataDir, "settings.json")); }
        catch (Exception)
        {
            main.ShowMessage("Выбор действует в открытом Opti, но не удалось сохранить его для следующего запуска.", error: true);
        }
        if (enabled) EnsureStartupObservation();
    }

    private void EnsureStartupObservation()
    {
        if (_shutdown || !_startupOpened || !StartupObservationEnabled || _startupHolds != 0 ||
            _active is not null || IsTrialActive || _startupLifetime is not null) return;
        if (main.Services.SystemMonitoring is not { } service)
        {
            StartupObservationStatus = "Фоновые системные счётчики недоступны.";
            return;
        }
        var lifetime = new CancellationTokenSource();
        _startupLifetime = lifetime;
        _startupTask = RunStartupObservationAsync(service, lifetime);
    }

    private async Task RunStartupObservationAsync(IMonitoringService service, CancellationTokenSource lifetime)
    {
        // Defer work until lifecycle ownership and _startupTask have been established.
        await Task.Yield();
        var token = lifetime.Token;
        bool IsCurrent() => !_shutdown && ReferenceEquals(_startupLifetime, lifetime) && !token.IsCancellationRequested;
        bool CanObserve() => IsCurrent() && ReferenceEquals(main.Services.SystemMonitoring, service) &&
            StartupObservationEnabled && _startupHolds == 0 && _active is null && main.CanBeginMonitoring();
        try
        {
            while (IsCurrent())
            {
                if (!ReferenceEquals(main.Services.SystemMonitoring, service))
                {
                    StartupObservationStatus = "Источник наблюдения изменился. Возобновите наблюдение вручную.";
                    return;
                }
                if (!CanObserve())
                {
                    StartupObservationStatus = "Фоновое наблюдение ждёт завершения операции Opti.";
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                    continue;
                }
                if (!await WaitForStartupSourceIdleAsync(service, token))
                {
                    StartupObservationStatus = "Источник ещё освобождается. Фоновое наблюдение остановлено; выключите и включите его для повтора.";
                    return;
                }
                if (!CanObserve()) continue;
                using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
                _startupWindow = window;
                IsStartupObservationRunning = true;
                StartupObservationProgress = 0;
                StartupObservationStatus = "Фоновое наблюдение: текущие системные счётчики, без записи кадров и изменения настроек.";
                var progress = new Progress<MonitoringProgress>(value =>
                {
                    if (!IsCurrent() || !ReferenceEquals(_startupWindow, window) || window.IsCancellationRequested) return;
                    if (!CanObserve()) { window.Cancel(); return; }
                    if (value.Duration != MonitoringDuration.Minutes5) return;
                    StartupObservationProgress = Math.Max(StartupObservationProgress, Math.Clamp(value.Elapsed.TotalMinutes / 5 * 100, 0, 100));
                });
                MonitoringResult? result = null;
                try { result = await Task.Run(() => service.RunAsync(MonitoringDuration.Minutes5, progress, window.Token)); }
                catch (OperationCanceledException) when (window.IsCancellationRequested) { }
                finally
                {
                    if (ReferenceEquals(_startupWindow, window)) _startupWindow = null;
                    IsStartupObservationRunning = false;
                    StartupObservationProgress = 0;
                }
                if (!IsCurrent()) return;
                if (CanObserve() && !window.IsCancellationRequested && result is { Cancelled: false, Duration: MonitoringDuration.Minutes5 })
                {
                    var now = main.Services.MonitoringClock.GetUtcNow();
                    var details = DiagnosticDecisionEngine.ValidatedDetails(result, null, now);
                    if (!details.LedgerValid || !details.ClockAligned || result.Elapsed < TimeSpan.FromMinutes(5) ||
                        result.Elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5)) || now - result.EndedUtc > TimeSpan.FromMinutes(5) ||
                        !details.Metrics.Any(m => m.ValidSamples > 0))
                    {
                        StartupObservationStatus = "Фоновые счётчики не дали пригодных показаний. Наблюдение остановлено; выключите и включите его для повтора.";
                        return;
                    }
                    // Fixed-size summary only. Never authorize a fix, infer FPS, or label cause.
                    var cpu = details.Metrics.FirstOrDefault(m => m.Metric == MonitoringMetric.CpuPercent && m.ValidSamples > 0);
                    var ram = details.Metrics.FirstOrDefault(m => m.Metric == MonitoringMetric.MemoryUsedPercent && m.ValidSamples > 0);
                    var fields = new List<string>(3) { $"Последнее окно: {result.EndedUtc.ToLocalTime():HH:mm}, опросов {result.AttemptedSamples}/{result.ExpectedSamples}" };
                    if (cpu?.Average is double cpuMean) fields.Add($"ЦП {cpuMean:0}% в среднем ({cpu.ValidSamples}/{result.ExpectedSamples})");
                    if (ram?.Average is double ramMean) fields.Add($"ОЗУ {ramMean:0}% в среднем ({ram.ValidSamples}/{result.ExpectedSamples})");
                    StartupObservationSummary = string.Join(" · ", fields);
                    StartupObservationStatus = "Последнее окно принято. Следующее наблюдение скоро начнётся.";
                }
                else if (CanObserve() && result is { Cancelled: true } && !window.IsCancellationRequested)
                {
                    StartupObservationStatus = "Источник остановил фоновое наблюдение. Выключите и включите его для повтора.";
                    return;
                }
                // No retry storm or tight native acquisition loop. Even fast synthetic providers
                // and cancelled/busy windows have a minimum interval; no catch-up polling.
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrent()) StartupObservationStatus = "Фоновое наблюдение остановлено из-за ошибки чтения. Выключите и включите его для повтора.";
        }
        finally
        {
            if (ReferenceEquals(_startupLifetime, lifetime))
            {
                _startupLifetime = null;
                _startupTask = null;
                IsStartupObservationRunning = false;
                StartupObservationProgress = 0;
                if (!_shutdown && !StartupObservationEnabled) StartupObservationStatus = "Фоновое наблюдение выключено.";
            }
            bool restartAfterCancelledDrain = token.IsCancellationRequested && !_shutdown && StartupObservationEnabled;
            lifetime.Dispose();
            // Handles quick off/on while a cancelled provider is still draining. Failures are
            // never retried automatically: they require a fresh explicit pause/resume.
            if (restartAfterCancelledDrain) EnsureStartupObservation();
        }
    }

    private static async Task<bool> WaitForStartupSourceIdleAsync(IMonitoringService service, CancellationToken token)
    {
        if (service is not IMonitoringLeaseObserver observer) return true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try { await observer.WaitUntilIdleAsync(limit.Token).WaitAsync(limit.Token); return true; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    /// <summary>Hold passive startup observation for an explicit measurement/Brain operation.
    /// The returned lease must be disposed in finally. Null never authorizes concurrent sampling.</summary>
    public async Task<IDisposable?> SuspendStartupObservationAsync(CancellationToken token = default)
    {
        if (_shutdown || token.IsCancellationRequested) return null;
        var hold = new StartupHold(this);
        _startupHolds++;
        bool success = false;
        try
        {
            var pending = _startupTask;
            _startupLifetime?.Cancel();
            if (!_startupOpened && pending is null) { success = true; return hold; }
            if (StartupObservationEnabled) StartupObservationStatus = "Фоновое наблюдение приостановлено на время операции Opti.";
            if (pending is not null)
                await pending.WaitAsync(TimeSpan.FromSeconds(6), token);
            if (_shutdown || token.IsCancellationRequested ||
                main.Services.SystemMonitoring is { } service && !await WaitForStartupSourceIdleAsync(service, token)) return null;
            success = !_shutdown && !token.IsCancellationRequested;
            return success ? hold : null;
        }
        catch (TimeoutException) { return null; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        finally { if (!success) hold.Dispose(); }
    }

    private sealed class StartupHold(QuickMonitorViewModel owner) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            --owner._startupHolds;
            owner.EnsureStartupObservation();
        }
    }

    private void StopStartupObservationForShutdown()
    {
        _startupLifetime?.Cancel();
        StartupObservationStatus = "Фоновое наблюдение остановлено.";
        NotifyStartupObservationControls();
        StartupObservationProgress = 0;
    }
}
