using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // UI-dispatcher owned lifecycle. No separate process, ETW, hardware wake-up, profile
    // collection, journal/DEV output, active network probes or system mutations on open.
    // After an accepted window only, the optional security follow-up has a read-only
    // transient foreground-category admission check; passive counters are not gated.
    private bool _startupOpened;
    private bool _startupInitializationFailed;
    private int _startupHolds;
    private CancellationTokenSource? _startupLifetime;
    private CancellationTokenSource? _startupWindow;
    private Task? _startupTask;
    private sealed record StartupQuietSecurity(SecurityEvidenceReceipt Receipt, DateTimeOffset AcceptedUtc);
    public bool StartupObservationControlsAvailable => _startupOpened && !_startupInitializationFailed && !_shutdown;
    public bool StartupObservationEnabled => main.Services.Settings.StartupPassiveObservation;
    [ObservableProperty] private bool _isStartupObservationRunning;
    // Constructing the VM does not start a passive observer. Keep the initial label
    // truthful even if a manual Brain run completes before application startup.
    [ObservableProperty] private string _startupObservationStatus =
        main.Services.Settings.StartupPassiveObservation ? "Фон: не запущен." : "Фон: отключён.";
    [ObservableProperty] private string? _startupObservationSummary;
    [ObservableProperty] private double _startupObservationProgress;

    /// <summary>Explicit application startup only, after session recovery and visible window creation.</summary>
    public void StartStartupObservation()
    {
        if (_shutdown || _startupOpened || _startupInitializationFailed) return;
        _startupOpened = true;
        NotifyStartupObservationControls();
        if (!StartupObservationEnabled) StartupObservationStatus = "Фон: отключён.";
        else EnsureStartupObservation();
    }

    internal void ReportStartupObservationInitializationFailed()
    {
        if (_shutdown || _startupOpened) return;
        _startupInitializationFailed = true;
        StartupObservationStatus = "Фон не запущен: проверьте «Историю» и откройте Opti снова.";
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
            PauseFlightRecorder();
            RetireSteamCooperative();
            RetireChromeCooperative();
            _startupLifetime?.Cancel();
            StartupObservationStatus = "Фон: пауза.";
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
            StartupObservationStatus = "Фон: счётчики недоступны.";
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
                RefreshSteamCooperativeContext();
                RefreshChromeCooperativeContext();
                if (!ReferenceEquals(main.Services.SystemMonitoring, service))
                {
                    CloseFlightRecorder();
                    RetireSteamCooperative();
                    RetireChromeCooperative();
                    StartupObservationStatus = "Фон: источник изменился. Возобновите вручную.";
                    return;
                }
                if (!CanObserve())
                {
                    StartupObservationStatus = "Фон: ждёт окончания операции.";
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                    continue;
                }
                if (!await WaitForStartupSourceIdleAsync(service, token))
                {
                    StartupObservationStatus = "Фон остановлен: источник занят. Пауза → возобновить.";
                    return;
                }
                if (!CanObserve()) continue;
                var windowOwner = main.Session;
                var flightTicket = BeginFlightRecorderWindow(service);
                using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
                _startupWindow = window;
                IsStartupObservationRunning = true;
                StartupObservationProgress = 0;
                StartupObservationStatus = "Фон: системные счётчики (без кадров и изменений).";
                var progress = new Progress<MonitoringProgress>(value =>
                {
                    if (!IsCurrent() || !ReferenceEquals(_startupWindow, window) || window.IsCancellationRequested) return;
                    if (!CanObserve()) { RetireSteamCooperative(); RetireChromeCooperative(); window.Cancel(); return; }
                    RefreshSteamCooperativeContext();
                    RefreshChromeCooperativeContext();
                    if (value.Duration != MonitoringDuration.Minutes5) return;
                    StartupObservationProgress = Math.Max(StartupObservationProgress, Math.Clamp(value.Elapsed.TotalMinutes / 5 * 100, 0, 100));
                });
                MonitoringResult? result = null;
                try { result = await Task.Run(() => service.RunAsync(MonitoringDuration.Minutes5, progress, window.Token)); }
                catch (OperationCanceledException) when (window.IsCancellationRequested) { }
                finally
                {
                    if (result is null) AbandonFlightRecorderWindow(flightTicket);
                    if (ReferenceEquals(_startupWindow, window)) _startupWindow = null;
                    IsStartupObservationRunning = false;
                    StartupObservationProgress = 0;
                }
                if (!IsCurrent()) { AbandonFlightRecorderWindow(flightTicket); return; }
                if (CanObserve() && ReferenceEquals(main.Session, windowOwner) && !window.IsCancellationRequested && result is { Cancelled: false, Duration: MonitoringDuration.Minutes5 })
                {
                    var now = main.Services.MonitoringClock.GetUtcNow();
                    var details = DiagnosticDecisionEngine.ValidatedDetails(result, null, now);
                    if (!details.LedgerValid || !details.ClockAligned || result.Elapsed < TimeSpan.FromMinutes(5) ||
                        result.Elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5)) || now - result.EndedUtc > TimeSpan.FromMinutes(5) ||
                        !details.Metrics.Any(m => m.ValidSamples > 0))
                    {
                        AbandonFlightRecorderWindow(flightTicket);
                        RetireSteamCooperative();
                        RetireChromeCooperative();
                        StartupObservationStatus = "Фон остановлен: нет пригодных показаний. Пауза → возобновить.";
                        return;
                    }
                    // Retain completed system-wide evidence before optional follow-ups. Never
                    // obtain a game scope or a mutation permission from this aggregate.
                    AcceptFlightRecorderWindow(flightTicket, result);
                    AbandonFlightRecorderWindow(flightTicket);
                    // Offer/compare only the already accepted passive window, before optional follow-ups.
                    // Failure of this optional cooperative card cannot invalidate the normal observation.
                    // Preserve one cooperative card: finish an already accepted Chrome review,
                    // otherwise give the existing Steam route first choice when both offer.
                    if (!HasChromeCooperativeCard)
                    {
                        try { AcceptSteamCooperativeWindow(service, windowOwner, result); }
                        catch (Exception) { RetireSteamCooperative(); }
                    }
                    if (!HasSteamCooperativeCard)
                    {
                        try { AcceptChromeCooperativeWindow(service, windowOwner, result); }
                        catch (Exception) { RetireChromeCooperative(); }
                    }
                    // Fixed-size summary only. Never authorize a fix, infer FPS, or label cause.
                    var cpu = details.Metrics.FirstOrDefault(m => m.Metric == MonitoringMetric.CpuPercent && m.ValidSamples > 0);
                    var ram = details.Metrics.FirstOrDefault(m => m.Metric == MonitoringMetric.MemoryUsedPercent && m.ValidSamples > 0);
                    var systemFacts = new List<string>(2);
                    if (cpu?.Average is double cpuMean) systemFacts.Add($"ЦП {cpuMean:0}% ({cpu.ValidSamples}/{result.ExpectedSamples})");
                    if (ram?.Average is double ramMean) systemFacts.Add($"ОЗУ {ramMean:0}% ({ram.ValidSamples}/{result.ExpectedSamples})");
                    var idle = IdleHardwareTrendEvidence.Assess(result, now);
                    // Present one qualified prioritized cue in the shell; full Brain details remain separate.
                    var factCard = Opti.Workflow.Reports.BrainIdleResolution.Project(idle).FirstOrDefault();
                    // Once per completed window; no security provider on every counter poll or while paused.
                    string? quietNote = null;
                    if (main.Services.SecurityEvidence is { } securitySource)
                    {
                        if (securitySource is IQuietSecurityEvidenceService { IsQuietReadIdle: true } quietSource &&
                            main.Services.QuietForegroundSource is { } foreground)
                        {
                            var quietClock=main.Services.MonitoringClock;
                            var budget=main.TryGetQuietOwnBudget(quietClock);
                            bool SameQuietOwner()=>CanObserve() && ReferenceEquals(main.Session,windowOwner) &&
                                ReferenceEquals(main.Services.SystemMonitoring,service) &&
                                ReferenceEquals(main.Services.SecurityEvidence,securitySource) &&
                                ReferenceEquals(main.Services.QuietForegroundSource,foreground) &&
                                ReferenceEquals(main.Services.MonitoringClock,quietClock) &&
                                budget is not null && main.OwnsQuietBudget(budget,quietClock);
                            if (budget is null)
                                quietNote="Глубокая сводка отложена: предыдущая проверка ещё завершается.";
                            else
                            {
                                StartupObservationStatus = "Фон: проверка возможности глубокой сводки.";
                                var quiet = await budget.RunBackgroundAsync<StartupQuietSecurity>(QuietOwnWorkKind.DeepRead,
                                    foreground, async ct =>
                                    {
                                        var read = await ReadSecurityForWindowAsync(securitySource, result, ct);
                                        return read is { } value ? new(value.Receipt, value.AcceptedUtc) : null;
                                    }, quietSource.WaitForQuietDrainAsync, token, SameQuietOwner);
                                if (!CanObserve() || !ReferenceEquals(main.Session, windowOwner))
                                { await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
                                if (SameQuietOwner() && quiet.Value is { } read &&
                                    Opti.Workflow.Reports.BrainSecurityResolution.Project(read.Receipt, result, read.AcceptedUtc) is { } card)
                                    factCard = card;
                                else quietNote = quiet.Outcome switch
                                {
                                    QuietOwnWorkOutcome.DeferredForegroundGame or QuietOwnWorkOutcome.DeferredCooldown =>
                                        "Глубокая сводка отложена: игра на переднем плане или недавно была активна.",
                                    QuietOwnWorkOutcome.DeferredUnknownForeground or QuietOwnWorkOutcome.Busy =>
                                        "Глубокая сводка отложена: контекст окна неизвестен или предыдущая проверка ещё завершается.",
                                    QuietOwnWorkOutcome.Cancelled => "Глубокая сводка не завершена: контекст изменился или проверка отменена.",
                                    _ => "Глубокая сводка недоступна: подтверждённых данных нет.",
                                };
                            }
                        }
                        else quietNote = "Глубокая сводка отложена: источник занят или контекст окна недоступен.";
                    }
                    if (!CanObserve() || !ReferenceEquals(main.Session, windowOwner))
                    { await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
                    string fact = factCard is not null ? factCard.Observed + " " + factCard.NextTest
                        : (systemFacts.Count > 0 ? "Среднее: " + string.Join(" · ", systemFacts) + "." : "ЦП/ОЗУ: данных нет.");
                    StartupObservationSummary = $"{result.EndedUtc.ToLocalTime():HH:mm} · {result.AttemptedSamples}/{result.ExpectedSamples} опросов. {fact}" +
                        (quietNote is null ? "" : " " + quietNote);
                    StartupObservationStatus = "Фон: следующее окно скоро.";
                }
                else if (CanObserve() && result is { Cancelled: true } && !window.IsCancellationRequested)
                {
                    AbandonFlightRecorderWindow(flightTicket);
                    RetireSteamCooperative();
                    RetireChromeCooperative();
                    StartupObservationStatus = "Фон остановлен источником. Пауза → возобновить.";
                    return;
                }
                else { RetireSteamCooperative(); RetireChromeCooperative(); } // cancelled or rejected window cannot keep a stale cooperative review
                AbandonFlightRecorderWindow(flightTicket);
                // No retry storm or tight native acquisition loop. Even fast synthetic providers
                // and cancelled/busy windows have a minimum interval; no catch-up polling.
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrent()) StartupObservationStatus = "Фон остановлен: ошибка чтения. Пауза → возобновить.";
        }
        finally
        {
            if (ReferenceEquals(_startupLifetime, lifetime))
            {
                RetireSteamCooperative();
                RetireChromeCooperative();
                _startupLifetime = null;
                _startupTask = null;
                IsStartupObservationRunning = false;
                StartupObservationProgress = 0;
                if (!_shutdown && !StartupObservationEnabled) StartupObservationStatus = "Фон: пауза.";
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
        RetireSteamCooperative();
        RetireChromeCooperative();
        var hold = new StartupHold(this);
        _startupHolds++;
        bool success = false;
        try
        {
            var pending = _startupTask;
            _startupLifetime?.Cancel();
            if (!_startupOpened && pending is null) { success = true; return hold; }
            if (StartupObservationEnabled) StartupObservationStatus = "Фон: пауза на время операции.";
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
        CloseFlightRecorder();
        RetireSteamCooperative();
        RetireChromeCooperative();
        _startupLifetime?.Cancel();
        StartupObservationStatus = "Фон остановлен.";
        NotifyStartupObservationControls();
        StartupObservationProgress = 0;
    }
}
