namespace Opti.Workflow.Monitoring;

/// <summary>Explicitly agreed passive observation budget. No setting changes, external model,
/// background service, process action or performance-measurement permission is included.</summary>
public sealed record BrainObservationBudget(bool ExtensionApproved)
{
    public TimeSpan MaximumDuration => ExtensionApproved ? TimeSpan.FromMinutes(60) : TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5));
    public int MaximumWindows => ExtensionApproved ? 12 : 1;
}

public enum BrainObservationReason
{
    InitialObservation, RecoverableCoverageGap, VerifyEmergingTrend, QualifiedSystemEvidence,
    NeedSelectedTarget, RepeatedTrendObserved, TrendNotRepeated, CoverageUnavailable, RadarUnavailable,
    InvalidWindow, ExtensionNotApproved, BudgetReached, Cancelled, TimedOut, ProviderUnavailable,
    OwnResourceBudgetReached,
}

public sealed record BrainObservationPlan(bool ContinueObservation, BrainObservationReason Reason);

public sealed record BrainObservationProgress(int WindowIndex, int MaximumWindows, BrainObservationReason Reason,
    MonitoringProgress? WindowProgress, TimeSpan Elapsed, TimeSpan MaximumDuration);

public sealed class BrainObservationResult
{
    internal BrainObservationResult(BrainObservationReason reason, int completedWindows, TimeSpan? elapsed,
        MonitoringResult? lastWindow, IReadOnlyList<MonitoringResult> priorWindows, bool extensionApproved,
        DateTimeOffset? overallStartedUtc = null, DateTimeOffset? overallEndedUtc = null, BrainPressureCaptureResult? pressureCapture = null,
        BrainOwnProcessOverhead? ownProcessOverhead = null, BrainGameEligibilityReceipt? gameEligibility = null, BrainIdleHardwareTrendSummary? overallIdleHardwareTrend = null)
        => (Reason, CompletedWindows, Elapsed, LastWindow, PriorWindows, ExtensionApproved, OverallStartedUtc, OverallEndedUtc, PressureCapture, OwnProcessOverhead, GameEligibility, OverallIdleHardwareTrend) =
           (reason, completedWindows, elapsed, lastWindow, priorWindows, extensionApproved, overallStartedUtc, overallEndedUtc, pressureCapture, ownProcessOverhead, gameEligibility, overallIdleHardwareTrend);
    public BrainObservationReason Reason { get; }
    public int CompletedWindows { get; }
    public TimeSpan? Elapsed { get; }
    public MonitoringResult? LastWindow { get; }
    public IReadOnlyList<MonitoringResult> PriorWindows { get; }
    public bool ExtensionApproved { get; }
    // Exact bounds of the completed windows, including handoff gaps; not continuous valid coverage.
    public DateTimeOffset? OverallStartedUtc { get; }
    public DateTimeOffset? OverallEndedUtc { get; }
    public BrainPressureCaptureResult? PressureCapture { get; }
    public BrainOwnProcessOverhead? OwnProcessOverhead { get; }
    public BrainGameEligibilityReceipt? GameEligibility { get; }
    public BrainIdleHardwareTrendSummary? OverallIdleHardwareTrend { get; }
    internal BrainObservationResult WithPressureCapture(BrainPressureCaptureResult capture) =>
        new(Reason, CompletedWindows, Elapsed, LastWindow, PriorWindows, ExtensionApproved, OverallStartedUtc, OverallEndedUtc, capture, OwnProcessOverhead, GameEligibility, OverallIdleHardwareTrend);
    internal BrainObservationResult WithOwnProcessOverhead(BrainOwnProcessOverhead? overhead) =>
        new(Reason, CompletedWindows, Elapsed, LastWindow, PriorWindows, ExtensionApproved, OverallStartedUtc, OverallEndedUtc, PressureCapture, overhead, GameEligibility, OverallIdleHardwareTrend);
    internal BrainObservationResult WithGameEligibility(BrainGameEligibilityReceipt? receipt) =>
        new(Reason, CompletedWindows, Elapsed, LastWindow, PriorWindows, ExtensionApproved, OverallStartedUtc, OverallEndedUtc, PressureCapture, OwnProcessOverhead, receipt, OverallIdleHardwareTrend);
    public BrainObservationResult DiscardGameEligibility() => GameEligibility is null ? this : WithGameEligibility(null);
    public BrainObservationResult DiscardOwnProcessOverhead() =>
        OwnProcessOverhead is null ? this : WithOwnProcessOverhead(null);
    public BrainObservationResult DiscardPressureCapture() => WithPressureCapture(BrainPressureCaptureResult.Cancelled());
    public bool AllowsCurrentConfigurationReview => LastWindow is { Cancelled: false } &&
        (Reason is BrainObservationReason.QualifiedSystemEvidence or BrainObservationReason.NeedSelectedTarget or
            BrainObservationReason.RepeatedTrendObserved or BrainObservationReason.TrendNotRepeated ||
         // An ordinary provider may furnish fully qualified core counters without minute receipts.
         // This permits only the separate current configuration review; DEC revalidates the full
         // actual core/setting/reliability receipt. It cannot infer a trend or trial from that absence.
         Reason == BrainObservationReason.RadarUnavailable && !ExtensionApproved && CompletedWindows == 1 &&
            LastWindow.CongestionRadar is null);
    public bool CanClaimNativeTargetFrames => false;
    public bool CanApplyAutomatically => false;
    public string Summary => $"Завершено пятиминутных окон: {CompletedWindows}. " +
        (Reason == BrainObservationReason.OwnResourceBudgetReached && ExtensionApproved && CompletedWindows > 0 &&
            LastWindow is { Cancelled: false } final && OverallEndedUtc == final.EndedUtc &&
            OwnProcessOverhead?.ExtensionSkip is { } skip && skip.Matches(final)
            ? skip.ShortText + " Настройки не изменены. Причина фризов не доказана."
            : BrainObservationPlanner.ReasonText(Reason));
}

/// <summary>Optional continuous-lease Brain capability. The Windows service uses one existing worker
/// for all bounded windows; ordinary providers need not implement it.</summary>
public interface IBrainForegroundEligibilityMonitoringService
{
    // Read-only capability; never a trial/action capability.
    bool CanObserveForegroundEligibility { get; }
}

public interface IBrainMonitoringService : IMonitoringService
{
    Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget, IProgress<BrainObservationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Compatibility for an ordinary source: use the same validated bounded Brain runner for exactly
/// one five-minute read. Never reopen an ordinary native provider to simulate extension capability.</summary>
public static class BrainObservationFallback
{
    public static Task<BrainObservationResult> RunSingleAsync(IMonitoringService service, TimeProvider clock,
        IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(clock);
        return new BrainObservationRunner(clock).RunAsync(new(false),
            (p, ct) => service.RunAsync(MonitoringDuration.Minutes5, p, ct), progress, cancellationToken);
    }
}


/// <summary>Deterministic local decision, not an external AI, target detection or action authorization.
/// A transient coverage gap or an emerging trend can justify another complete passive window;
/// repeating a source incapable of recording the target cannot prove FPS.</summary>
public static class BrainObservationPlanner
{
    internal static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);

    private enum WindowQuality { Invalid, Partial, AbsentCore, TransientCoreGap, CoreCovered }
    private static WindowQuality Quality(MonitoringResult window, DateTimeOffset now)
    {
        if (window.Duration != MonitoringDuration.Minutes5) return WindowQuality.Invalid;
        var d = DiagnosticDecisionEngine.ValidatedDetails(window, null, now);
        if (!d.LedgerValid || !d.ClockAligned || now < window.EndedUtc || now - window.EndedUtc > TimeSpan.FromMinutes(2))
            return WindowQuality.Invalid;
        if (window.Cancelled || window.Elapsed < WindowDuration || window.Elapsed > WindowDuration.Add(ClockTolerance))
            return WindowQuality.Partial;
        var core = new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent }
            .Select(m => d.Metrics.FirstOrDefault(r => r.Metric == m)).ToArray();
        if (core.Any(r => r is null || r.ValidSamples == 0)) return WindowQuality.AbsentCore;
        return core.All(r => r!.ValidSamples * 100 >= window.ExpectedSamples * 80) ? WindowQuality.CoreCovered : WindowQuality.TransientCoreGap;
    }

    public static BrainObservationPlan Decide(IReadOnlyList<MonitoringResult> completed, BrainObservationBudget budget,
        DateTimeOffset now, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(completed);
        ArgumentNullException.ThrowIfNull(budget);
        BrainObservationPlan Stop(BrainObservationReason r) => new(false, r);
        BrainObservationPlan Extend(BrainObservationReason reason)
        {
            if (!budget.ExtensionApproved) return Stop(BrainObservationReason.ExtensionNotApproved);
            if (completed.Count >= budget.MaximumWindows || elapsed < TimeSpan.Zero || budget.MaximumDuration - elapsed < WindowDuration)
                return Stop(BrainObservationReason.BudgetReached);
            return new(true, reason);
        }

        if (completed.Count == 0) return new(true, BrainObservationReason.InitialObservation);
        if (completed.Count > 12 || elapsed < TimeSpan.Zero || elapsed > budget.MaximumDuration ||
            completed.Any(r => r is null || r.Duration != MonitoringDuration.Minutes5) ||
            completed.Zip(completed.Skip(1)).Any(p => p.First.EndedUtc > p.Second.StartedUtc))
            return Stop(BrainObservationReason.InvalidWindow);
        var last = completed[^1];
        var quality = Quality(last, now);
        if (last.Cancelled) return Stop(BrainObservationReason.Cancelled);
        if (quality == WindowQuality.Invalid || quality == WindowQuality.Partial) return Stop(BrainObservationReason.InvalidWindow);
        if (quality == WindowQuality.AbsentCore) return Stop(BrainObservationReason.CoverageUnavailable);
        var radar = CongestionRadar.Evaluate(last, now);
        if (radar.Coverage == CongestionCoverage.Invalid) return Stop(BrainObservationReason.InvalidWindow);
        if (quality == WindowQuality.TransientCoreGap || radar.Coverage == CongestionCoverage.Partial)
        {
            // At most one extra window after a recoverable gap. If the preceding window
            // also failed the qualification, repeating more would consume time without proof.
            if (completed.Count > 1)
            {
                var previous = completed[^2];
                var previousQuality = Quality(previous, previous.EndedUtc);
                var previousRadar = CongestionRadar.Evaluate(previous);
                if (previousQuality != WindowQuality.CoreCovered || previousRadar.Coverage == CongestionCoverage.Partial)
                    return Stop(BrainObservationReason.CoverageUnavailable);
            }
            return Extend(BrainObservationReason.RecoverableCoverageGap);
        }
        if (radar.Coverage == CongestionCoverage.NotRecorded)
            return Stop(BrainObservationReason.RadarUnavailable);

        // A qualified repeated pressure pattern is sufficient for the next measurement,
        // not an attribution or proof that the proposed settings improve anything.
        if (radar.Signals.Any(s => s.Kind is CongestionSignalKind.RepeatedMemoryPressure or
            CongestionSignalKind.RepeatedCpuMemoryPressure or CongestionSignalKind.RepeatedReadMemoryPressure))
            return Stop(BrainObservationReason.QualifiedSystemEvidence);

        if (radar.EmergingOnly)
        {
            if (completed.Count > 1)
            {
                var previousRadar = CongestionRadar.Evaluate(completed[^2]);
                if (previousRadar.EmergingOnly)
                {
                    bool same = radar.Signals.Any(a => previousRadar.Signals.Any(b => a.Kind == b.Kind));
                    if (same) return Stop(BrainObservationReason.RepeatedTrendObserved);
                    // Changing trend is not reproduced evidence; one more bounded window can clarify.
                    if (completed.Count >= 3) return Stop(BrainObservationReason.TrendNotRepeated);
                }
            }
            return Extend(BrainObservationReason.VerifyEmergingTrend);
        }
        if (completed.Count > 1 && CongestionRadar.Evaluate(completed[^2]).EmergingOnly)
            return Stop(BrainObservationReason.TrendNotRepeated);

        // Strong global observations can still route a useful next measurement when the
        // latest minute-level trend is flat. No pressure observed is NOT proof of a healthy game's frames.
        var decision = DiagnosticDecisionEngine.Evaluate(new(last, null, null, now, DiagnosticDecisionScope.SystemMonitorAll));
        bool qualified = decision.NextSteps.Any(s => s.Priority == DiagnosticStepPriority.NextMeasurement &&
            s.Evidence.Any(e => e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or
                DiagnosticEvidenceStrength.CoObservedWithinPolls or DiagnosticEvidenceStrength.RepeatedIndependentWindows));
        return Stop(qualified ? BrainObservationReason.QualifiedSystemEvidence : BrainObservationReason.NeedSelectedTarget);
    }

    public static string ReasonText(BrainObservationReason reason) => reason switch
    {
        BrainObservationReason.InitialObservation => "Первичное системное наблюдение.",
        BrainObservationReason.RecoverableCoverageGap => "Нужны дополнительные опросы для совместного покрытия счётчиков.",
        BrainObservationReason.VerifyEmergingTrend => "Нужно проверить, повторится ли растущая нагрузка.",
        BrainObservationReason.QualifiedSystemEvidence => "Получены достаточные системные наблюдения для выбора следующей проверки.",
        BrainObservationReason.NeedSelectedTarget => "Продление системного наблюдения не заменит подтверждённую запись кадров выбранной игры. Причина фризов не установлена.",
        BrainObservationReason.RepeatedTrendObserved => "Тенденция повторилась в разных окнах. Это повод для проверки, не доказанная причина.",
        BrainObservationReason.TrendNotRepeated => "Тенденция не повторилась однозначно; эффект или причина не подтверждены.",
        BrainObservationReason.CoverageUnavailable => "Совместное покрытие не подтверждено; дальнейшее продление не запускается.",
        BrainObservationReason.RadarUnavailable => "Источник не предоставил сведения о тенденции нагрузки.",
        BrainObservationReason.InvalidWindow => "Время или качество окна не подтверждено; дальнейшее наблюдение остановлено.",
        BrainObservationReason.ExtensionNotApproved => "Дополнительное наблюдение не было разрешено.",
        BrainObservationReason.BudgetReached => "Достигнута согласованная граница времени наблюдения.",
        BrainObservationReason.OwnResourceBudgetReached => "Продление остановлено по бюджету процесса Opti. Причина фризов не доказана.",
        BrainObservationReason.Cancelled => "Наблюдение остановлено пользователем.",
        BrainObservationReason.TimedOut => "Время чтения истекло; повтор не запущен.",
        _ => "Источник наблюдения недоступен; автоматический повтор не запускается.",
    };
}

internal sealed class BrainObservationRunner(TimeProvider clock)
{
    private sealed class InlineProgress(Action<MonitoringProgress> callback) : IProgress<MonitoringProgress>
    { public void Report(MonitoringProgress value) => callback(value); }
    private sealed class CounterOnlyInlineProgress(Action<MonitoringProgress> callback) : ICounterOnlyMonitoringProgress
    { public void Report(MonitoringProgress value) => callback(value); }

    internal async Task<BrainObservationResult> RunAsync(BrainObservationBudget budget,
        Func<IProgress<MonitoringProgress>?, CancellationToken, Task<MonitoringResult>> windowProvider,
        IProgress<BrainObservationProgress>? progress, CancellationToken token, Action<MonitoringResult>? acceptedWindow = null, Func<MonitoringResult, bool>? stopOptionalExtension = null)
    {
        var completed = new List<MonitoringResult>(12);
        var startUtc = clock.GetUtcNow();
        var startTick = clock.GetTimestamp();
        MonitoringResult? last = null;
        TimeSpan Elapsed() => clock.GetElapsedTime(startTick);
        BrainObservationResult Finish(BrainObservationReason reason)
        {
            var elapsed = Elapsed();
            var prior = completed.Where(w => !ReferenceEquals(w, last)).TakeLast(3).ToArray();
            return new(reason, completed.Count, elapsed >= TimeSpan.Zero && elapsed <= budget.MaximumDuration ? elapsed : null, last,
                Array.AsReadOnly(prior), budget.ExtensionApproved, completed.FirstOrDefault()?.StartedUtc, completed.LastOrDefault()?.EndedUtc,
                overallIdleHardwareTrend: IdleHardwareTrendEvidence.Combine(completed,clock.GetUtcNow()));
        }
        BrainObservationReason next = BrainObservationReason.InitialObservation;
        for (int i = 0; i < budget.MaximumWindows; i++)
        {
            if (token.IsCancellationRequested) return Finish(BrainObservationReason.Cancelled);
            var elapsed = Elapsed();
            if (elapsed < TimeSpan.Zero || (clock.GetUtcNow() - startUtc - elapsed).Duration() > TimeSpan.FromSeconds(5))
                return Finish(BrainObservationReason.InvalidWindow);
            var remaining = budget.MaximumDuration - elapsed;
            if (remaining < BrainObservationPlanner.WindowDuration) return Finish(BrainObservationReason.BudgetReached);
            int windowIndex = i + 1;
            var phase = next;
            int phaseOpen = 1;
            var requestedUtc = clock.GetUtcNow();
            var requestedAt = clock.GetTimestamp();
            void Report(MonitoringProgress? value)
            {
                if (Volatile.Read(ref phaseOpen) == 0 || token.IsCancellationRequested || value is not null && value.Duration != MonitoringDuration.Minutes5) return;
                try { progress?.Report(new(windowIndex, budget.MaximumWindows, phase, value, Elapsed(), budget.MaximumDuration)); }
                catch (Exception) { }
            }
            Report(null);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<MonitoringResult>? task = null;
            MonitoringResult result;
            try
            {
                // Only our exact UI sink (or no downstream consumer) requests counters only.
                // The public generic progress contract still receives every detailed snapshot.
                IProgress<MonitoringProgress> windowSink = progress is null or BrainMonitoringUiProgress
                    ? new CounterOnlyInlineProgress(Report) : new InlineProgress(Report);
                task = Task.Run(() => windowProvider(windowSink, cts.Token), CancellationToken.None);
                result = await task.WaitAsync(remaining, clock, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { cts.Cancel(); return Finish(BrainObservationReason.Cancelled); }
            catch (TimeoutException)
            { cts.Cancel(); return Finish(BrainObservationReason.TimedOut); }
            catch (Exception)
            { cts.Cancel(); return Finish(BrainObservationReason.ProviderUnavailable); }
            finally
            {
                Volatile.Write(ref phaseOpen, 0);
                if (task is null) cts.Dispose();
                else _ = task.ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            // No fake completion: do not count an invalid/cancelled or overlapping window as a complete one,
            // and do not accept data returned after a changed clock/budget.
            if (token.IsCancellationRequested || result.Cancelled) { last = result; return Finish(BrainObservationReason.Cancelled); }
            if (Elapsed() > budget.MaximumDuration || (clock.GetUtcNow() - startUtc - Elapsed()).Duration() > TimeSpan.FromSeconds(5))
                return Finish(BrainObservationReason.InvalidWindow);
            var details = DiagnosticDecisionEngine.ValidatedDetails(result, null, clock.GetUtcNow());
            if (result.Duration != MonitoringDuration.Minutes5 || !details.LedgerValid || !details.ClockAligned ||
                result.StartedUtc < requestedUtc || (clock.GetElapsedTime(requestedAt) - result.Elapsed).Duration() > TimeSpan.FromSeconds(5) ||
                result.Elapsed < BrainObservationPlanner.WindowDuration || result.Elapsed > BrainObservationPlanner.WindowDuration.Add(TimeSpan.FromSeconds(5)) ||
                completed.LastOrDefault() is { } earlier && earlier.EndedUtc > result.StartedUtc)
                return Finish(BrainObservationReason.InvalidWindow);
            last = result;
            completed.Add(result);
            acceptedWindow?.Invoke(result);
            var plan = BrainObservationPlanner.Decide(completed, budget, clock.GetUtcNow(), Elapsed());
            if (!plan.ContinueObservation) return Finish(plan.Reason);
            // Do not cancel the accepted window or deny a mandatory observation. The
            // planner has requested another explicitly approved, optional whole window.
            if (token.IsCancellationRequested) return Finish(BrainObservationReason.Cancelled);
            if (budget.ExtensionApproved && stopOptionalExtension?.Invoke(result) == true)
                return Finish(BrainObservationReason.OwnResourceBudgetReached);
            next = plan.Reason;
        }
        return Finish(BrainObservationReason.BudgetReached);
    }
}
