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
    private bool _startupPowerSuspended;
    private bool _startupPowerResumePending;
    private Task? _startupPowerCancellation;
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
            StartupObservationSummary = null;
            RetireSteamCooperative();
            RetireChromeCooperative(); RetireRustDeskCooperative();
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

    /// <summary>Called on the owned UI dispatcher by a documented system power notification.
    /// No synchronous provider drain: revoke acceptance now and request cancellation asynchronously.</summary>
    public void OnSystemSuspending()
    {
        if (_shutdown || _startupPowerSuspended) return;
        _startupPowerSuspended = true;
        _startupPowerResumePending = StartupObservationEnabled && _startupLifetime is not null;
        // CancelAsync marks the token cancelled synchronously, but invokes callbacks asynchronously.
        // Keep this exact lifetime alive until both the provider and callbacks drain.
        if (_startupLifetime is { IsCancellationRequested: false } lifetime)
            _startupPowerCancellation = lifetime.CancelAsync();
        PauseFlightRecorder(); // completed same-owner history remains historical; retire the ticket
        StartupObservationSummary = null;
        RetireSteamCooperative();
        RetireChromeCooperative(); RetireRustDeskCooperative();
        StartupObservationProgress = 0;
        if (_startupPowerResumePending) StartupObservationStatus = "Фон: пауза на время сна.";
    }

    /// <summary>Automatic system resume is not a new opt-in. Ignore duplicate/unmatched events.</summary>
    public void OnSystemResuming()
    {
        if (_shutdown || !_startupPowerSuspended) return;
        _startupPowerSuspended = false;
        bool pending = _startupPowerResumePending;
        _startupPowerResumePending = false;
        if (pending && StartupObservationEnabled) EnsureStartupObservation();
    }

    private void EnsureStartupObservation()
    {
        if (_shutdown || !_startupOpened || !StartupObservationEnabled || _startupHolds != 0 ||
            _active is not null || IsTrialActive || _startupLifetime is not null) return;
        if (_startupPowerSuspended)
        {
            _startupPowerResumePending = true;
            return;
        }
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
        bool IsCurrent() => !_shutdown && !_startupPowerSuspended && ReferenceEquals(_startupLifetime, lifetime) && !token.IsCancellationRequested;
        bool CanObserve() => IsCurrent() && ReferenceEquals(main.Services.SystemMonitoring, service) &&
            StartupObservationEnabled && _startupHolds == 0 && _active is null && main.CanBeginMonitoring();
        bool readFailed = false;
        int softFailures = 0;
        const int MaximumSoftRetries = 2;
        try
        {
            while (IsCurrent())
            {
                RefreshSteamCooperativeContext();
                RefreshChromeCooperativeContext(); RefreshRustDeskCooperativeContext();
                if (!ReferenceEquals(main.Services.SystemMonitoring, service))
                {
                    CloseFlightRecorder();
                    RetireSteamCooperative();
                    RetireChromeCooperative(); RetireRustDeskCooperative();
                    StartupObservationSummary = null;
                    StartupObservationStatus = "Фон: источник изменился. Возобновите вручную.";
                    return;
                }
                if (!CanObserve())
                {
                    BreakFlightRecorderRecurrence();
                    StartupObservationSummary = null;
                    StartupObservationStatus = "Фон: ждёт окончания операции.";
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                    continue;
                }
                if (!await WaitForStartupSourceIdleAsync(service, token))
                {
                    BreakFlightRecorderRecurrence();
                    StartupObservationSummary = null;
                    StartupObservationStatus = "Фон остановлен: источник занят. Пауза → возобновить.";
                    return;
                }
                if (!CanObserve()) continue;
                var windowOwner = main.Session;
                var windowClock = main.Services.MonitoringClock;
                var flightTicket = BeginFlightRecorderWindow(service);
                var windowRecorder = _flightRecorder;
                // The recorder object retires on an observed owner/source/clock
                // mismatch, even if the same references later return. Never
                // accept a prior window or comparison after that round trip.
                bool WindowContextCurrent() => CanObserve() && ReferenceEquals(main.Session, windowOwner) &&
                    ReferenceEquals(main.Services.MonitoringClock, windowClock) && ReferenceEquals(_flightRecorder, windowRecorder);
                using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    _startupWindow = window;
                    IsStartupObservationRunning = true;
                    StartupObservationProgress = 0;
                    StartupObservationStatus = "Фон: системные счётчики (без кадров и изменений).";
                    using var progress = new StartupMonitoringProgress(value =>
                    {
                        if (!IsCurrent() || !ReferenceEquals(_startupWindow, window) || window.IsCancellationRequested) return;
                        if (!WindowContextCurrent()) { RetireSteamCooperative(); RetireChromeCooperative(); RetireRustDeskCooperative(); window.Cancel(); return; }
                        RefreshSteamCooperativeContext();
                        RefreshChromeCooperativeContext(); RefreshRustDeskCooperativeContext();
                        if (value.Duration != MonitoringDuration.Minutes5) return;
                        StartupObservationProgress = Math.Max(StartupObservationProgress, Math.Clamp(value.Elapsed.TotalMinutes / 5 * 100, 0, 100));
                    });
                    MonitoringResult? result = null;
                    try
                    {
                        // A synchronous presentation callback may pause or replace
                        // scope after the window was prepared. Recheck admission
                        // before dispatch, not just during a later progress event.
                        if (WindowContextCurrent() && !window.IsCancellationRequested)
                            result = await Task.Run(() => service.RunAsync(MonitoringDuration.Minutes5, progress, window.Token));
                    }
                    catch (OperationCanceledException) when (window.IsCancellationRequested) { }
                    finally
                    {
                        // Terminal evidence comes from the actual completed result below,
                        // not from queued presentation callbacks. Retire this window's sink.
                        progress.Dispose();
                        if (result is null) AbandonFlightRecorderWindow(flightTicket);
                        if (ReferenceEquals(_startupWindow, window)) _startupWindow = null;
                        IsStartupObservationRunning = false;
                        StartupObservationProgress = 0;
                    }
                    if (!IsCurrent()) { AbandonFlightRecorderWindow(flightTicket); return; }
                    if (WindowContextCurrent() && !window.IsCancellationRequested && (result is null || !result.Cancelled))
                    {
                        var now = windowClock.GetUtcNow();
                        var details = result is null ? default : DiagnosticDecisionEngine.ValidatedDetails(result, null, now);
                        if (!WindowContextCurrent()) { AbandonFlightRecorderWindow(flightTicket); StartupObservationSummary = null; await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
                        if (result is null || result.Duration != MonitoringDuration.Minutes5 || !details.LedgerValid || !details.ClockAligned || result.Elapsed < TimeSpan.FromMinutes(5) ||
                            result.Elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5)) || now - result.EndedUtc > TimeSpan.FromMinutes(5) ||
                            !details.Metrics.Any(m => m.ValidSamples > 0))
                        {
                            AbandonFlightRecorderWindow(flightTicket);
                            RetireSteamCooperative();
                            RetireChromeCooperative(); RetireRustDeskCooperative();
                            StartupObservationSummary = null;
                            // A completed but unusable window is not a calm one.
                            // Give transient missing counters at most two paced
                            // additional attempts, on the same live lifetime.
                            // Provider cancellation, busy drain and exceptions
                            // retain their explicit-restart semantics below.
                            if (softFailures >= MaximumSoftRetries)
                            {
                                StartupObservationStatus = "Фон остановлен: нет пригодных показаний. Пауза → возобновить.";
                                return;
                            }
                            softFailures++;
                            StartupObservationStatus = $"Фон: нет пригодных показаний; повтор {softFailures}/{MaximumSoftRetries}.";
                            await Task.Delay(TimeSpan.FromSeconds(5 * softFailures), token);
                            continue;
                        }
                        softFailures = 0;
                        // Retain completed system-wide evidence before optional follow-ups. Never
                        // obtain a game scope or a mutation permission from this aggregate.
                        AcceptFlightRecorderWindow(flightTicket, result);
                        AbandonFlightRecorderWindow(flightTicket);
                        if (!WindowContextCurrent()) { StartupObservationSummary = null; await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
                        // Offer/compare only the already accepted passive window, before optional follow-ups.
                        // Failure of this optional cooperative card cannot invalidate the normal observation.
                        // Preserve one cooperative card: finish any active Chrome or RustDesk review.
                        // For a fresh offer, keep existing Steam/Chrome priority; then RustDesk.
                        if (!HasChromeCooperativeCard && !HasRustDeskCooperativeCard)
                        {
                            try { AcceptSteamCooperativeWindow(service, windowOwner, result); }
                            catch (Exception) { RetireSteamCooperative(); }
                        }
                        if (!WindowContextCurrent()) { BreakFlightRecorderRecurrence(); StartupObservationSummary = null; await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
                        if (!HasSteamCooperativeCard && !HasRustDeskCooperativeCard)
                        {
                            try { AcceptChromeCooperativeWindow(service, windowOwner, result); }
                            catch (Exception) { RetireChromeCooperative(); }
                        }
                        if (!WindowContextCurrent()) { BreakFlightRecorderRecurrence(); StartupObservationSummary = null; await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
                        if (!HasSteamCooperativeCard && !HasChromeCooperativeCard)
                        {
                            try { AcceptRustDeskCooperativeWindow(service, windowOwner, result); }
                            catch (Exception) { RetireRustDeskCooperative(); }
                        }
                        if (!WindowContextCurrent()) { BreakFlightRecorderRecurrence(); StartupObservationSummary = null; await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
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
                                bool SameQuietOwner()=>WindowContextCurrent() &&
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
                                    if (!WindowContextCurrent())
                                    { BreakFlightRecorderRecurrence(); StartupObservationSummary = null; await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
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
                        if (!WindowContextCurrent())
                        { BreakFlightRecorderRecurrence(); StartupObservationSummary = null; await Task.Delay(TimeSpan.FromSeconds(5), token); continue; }
                        string fact = factCard is not null ? factCard.Observed + " " + factCard.NextTest
                            : (systemFacts.Count > 0 ? "Среднее: " + string.Join(" · ", systemFacts) + "." : "ЦП/ОЗУ: данных нет.");
                        // Use the already accepted recorder aggregate; never run
                        // another poll or infer absence of pressure from a gap.
                        var recurrence = RecentFlightRecorderRecurrenceForBrain();
                        string recurringFact = recurrence is { } currentRecurrence && currentRecurrence.LatestWindowEndedUtc == result.EndedUtc ? " " + currentRecurrence.Summary : "";
                        StartupObservationSummary = $"{result.EndedUtc.ToLocalTime():HH:mm} · {result.AttemptedSamples}/{result.ExpectedSamples} опросов. {fact}" +
                            recurringFact + (quietNote is null ? "" : " " + quietNote);
                        StartupObservationStatus = "Фон: следующее окно скоро.";
                    }
                    else if (WindowContextCurrent() && result is { Cancelled: true } && !window.IsCancellationRequested)
                    {
                        AbandonFlightRecorderWindow(flightTicket);
                        RetireSteamCooperative();
                        RetireChromeCooperative(); RetireRustDeskCooperative();
                        StartupObservationSummary = null;
                        StartupObservationStatus = "Фон остановлен источником. Пауза → возобновить.";
                        return;
                    }
                    else { StartupObservationSummary = null; RetireSteamCooperative(); RetireChromeCooperative(); RetireRustDeskCooperative(); } // cancelled or rejected window cannot keep a stale cooperative review
                    AbandonFlightRecorderWindow(flightTicket);
                    // No retry storm or tight native acquisition loop. Even fast synthetic providers
                    // and cancelled/busy windows have a minimum interval; no catch-up polling.
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
                finally
                {
                    // The linked source stays alive while asynchronous parent cancellation may
                    // still be invoking its callbacks. The outer finally handles any failure.
                    if (_startupPowerCancellation is { } powerCancellation)
                    {
                        try { await powerCancellation; }
                        catch (Exception) { }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // An unexpected provider fault is not normal cancellation, even when suspend has
            // revoked this window. Never convert it into an automatic post-resume retry.
            readFailed = true;
        }
        finally
        {
            // The suspend notification may cancel asynchronously. Wait for callback completion
            // here (not in the notification) before disposing the exact CTS or replacing its generation.
            bool cancellationFailed = false;
            if (ReferenceEquals(_startupLifetime, lifetime) && _startupPowerCancellation is { } powerCancellation)
            {
                try { await powerCancellation; }
                catch (Exception) { cancellationFailed = true; }
                _startupPowerCancellation = null;
            }
            if (ReferenceEquals(_startupLifetime, lifetime))
            {
                RetireSteamCooperative();
                RetireChromeCooperative(); RetireRustDeskCooperative();
                if (readFailed || cancellationFailed) _startupPowerResumePending = false;
                _startupLifetime = null;
                _startupTask = null;
                IsStartupObservationRunning = false;
                StartupObservationProgress = 0;
                // Presentation notifications may re-enter explicit controls. Do not overwrite a
                // new generation's status; revoke failed auto-resume before releasing ownership.
                if (!_shutdown && _startupLifetime is null && !StartupObservationEnabled) StartupObservationStatus = "Фон: пауза.";
                else if (!_shutdown && _startupLifetime is null && (readFailed || cancellationFailed))
                    StartupObservationStatus = !ReferenceEquals(main.Services.SystemMonitoring, service)
                        ? "Фон: источник изменился. Возобновите вручную."
                        : cancellationFailed ? "Фон остановлен: ошибка отмены. Пауза → возобновить."
                        : "Фон остановлен: ошибка чтения. Пауза → возобновить.";
            }
            bool restartAfterCancelledDrain = !readFailed && !cancellationFailed && token.IsCancellationRequested && !_shutdown && StartupObservationEnabled;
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
        _startupHolds++; // own admission before any reentrant presentation notification
        bool success = false;
        try
        {
            RetireSteamCooperative();
            RetireChromeCooperative(); RetireRustDeskCooperative();
            BreakFlightRecorderRecurrence();
            StartupObservationSummary = null;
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
        RetireChromeCooperative(); RetireRustDeskCooperative();
        _startupLifetime?.Cancel();
        StartupObservationStatus = "Фон остановлен.";
        NotifyStartupObservationControls();
        StartupObservationProgress = 0;
    }
}
