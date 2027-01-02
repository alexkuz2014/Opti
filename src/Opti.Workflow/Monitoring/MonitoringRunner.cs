using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Opti.Workflow.Game;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Opti.Tests")]

namespace Opti.Workflow.Monitoring;

/// <summary>One passive x64 Windows monitoring session at a time.</summary>
public sealed class WindowsMonitoringService : IBrainPressureMonitoringService, IBrainForegroundEligibilityMonitoringService, IMonitoringLeaseObserver
{
    private static readonly MonitoringLeaseGate Gate = new();
    // Result identity, not record equality; a clone/import cannot confer this local
    // source attestation. Only the exact existing ordinary worker path stamps it.
    private sealed record OrdinaryResultStamp(WindowsMonitoringService Source, MonitoringReadDomain Domain);
    private static readonly ConditionalWeakTable<MonitoringResult, OrdinaryResultStamp> OrdinaryResultStamps = new();
    internal MonitoringReadDomain? OrdinaryReadDomainFor(MonitoringResult result, TimeProvider clock) =>
        OrdinaryResultStamps.TryGetValue(result, out var stamp) && ReferenceEquals(stamp.Source, this) &&
        ReferenceEquals(stamp.Domain.Clock, clock) ? stamp.Domain : null;
    public bool CanObserveForegroundEligibility => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // Existing read-only foreground/candidate source. New trial/action provider is not constructed.
    private IProcessControl? CreateForegroundSource() => CanObserveForegroundEligibility ? new SystemProcessControl() : null;

    public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        MonitoringRunner.Validate(duration);
        return WithWorker(worker => RunOrdinaryCoreAsync(worker, duration, progress, cancellationToken));
    }

    // Same exact ordinary worker path for the disposable managed fixture. There is
    // no direct stamp injection or outward result/domain provider. No extra sample.
    internal async Task<MonitoringResult> RunOrdinaryCoreAsync(MonitoringWorker worker, MonitoringDuration duration,
        IProgress<MonitoringProgress>? progress, CancellationToken token,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var domain = worker.ReadDomain;
        var result = await new MonitoringRunner(domain.Clock, delay, readDomain: domain)
            .RunAsync(duration, worker.TryStart, progress, token).ConfigureAwait(false);
        if (!token.IsCancellationRequested && !result.Cancelled &&
            MonitoringTimingLedger.ForExactResult(result) is { } ledger && ledger.MatchesClockOwner(domain))
        {
            // Optional provenance cannot change the mandatory passive result or trigger a retry.
            try
            {
                OrdinaryResultStamps.Add(result, new(this, domain));
                // The result has not left this method yet; a late cancellation must
                // not grant a cooperative review even if sampling just completed.
                if (token.IsCancellationRequested) OrdinaryResultStamps.Remove(result);
            }
            catch (ArgumentException) { }
        }
        return result;
    }

    public Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget,
        IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return WithWorker(worker => RunBrainCoreAsync(TimeProvider.System, budget, worker.TryStart, progress, cancellationToken,
            ownProcessSource: () => new CurrentOptiProcessCounterSource(budget.ExtensionApproved), gameEligibilitySource: CreateForegroundSource,
            readDomain: worker.ReadDomain));
    }

    public Task<BrainObservationResult> RunBrainWithPressureAsync(BrainObservationBudget budget, BrainPressureCaptureRequest request,
        IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(request);
        return WithWorker(worker => RunBrainCoreAsync(TimeProvider.System, budget, worker.TryStart, progress, cancellationToken, request,
            ownProcessSource: () => new CurrentOptiProcessCounterSource(budget.ExtensionApproved), gameEligibilitySource: CreateForegroundSource,
            readDomain: worker.ReadDomain));
    }

    // Same production runner path for disposable synthetic sample providers; the real Windows
    // worker supplies its existing passive probe under exactly the original lease.
    internal static async Task<BrainObservationResult> RunBrainCoreAsync(TimeProvider clock, BrainObservationBudget budget,
        Func<Task<MonitoringSample>?> tryStart, IProgress<BrainObservationProgress>? progress, CancellationToken cancellationToken,
        BrainPressureCaptureRequest? request = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<IOwnProcessCounterSource>? ownProcessSource = null, Func<IProcessControl?>? gameEligibilitySource = null,
        MonitoringReadDomain? readDomain = null)
    {
        // Production supplies this source only inside WithWorker's accepted exclusive lease.
        // Pre-cancelled attempts and ordinary/synthetic fallback sources do not read our process.
        using var overhead = ownProcessSource is null || cancellationToken.IsCancellationRequested
            ? null : new BrainOwnProcessRecorder(clock, budget, ownProcessSource);
        using var capture = request is null ? null : new BrainPressureCaptureCoordinator(clock, request, cancellationToken);
        // Optional source is constructed only inside the accepted passive Brain call. It must not
        // prevent the ordinary system observation if a platform/provider is unavailable.
        IProcessControl? source = null;
        if (!cancellationToken.IsCancellationRequested && gameEligibilitySource is not null)
            try { source = gameEligibilitySource(); } catch (Exception) { }
        using var eligibility = source is null ? null : new BrainGameEligibilityObserver(clock, source,
            cancellationToken, request?.OwnerLifetimeToken ?? cancellationToken);
        var run = await RunBrainWithCoordinatorAsync(clock, budget, tryStart, progress, cancellationToken, capture, delay, overhead, eligibility, readDomain).ConfigureAwait(false);
        return overhead is null ? run : run.WithOwnProcessOverhead(overhead.Complete(run, cancellationToken.IsCancellationRequested));
    }

    internal static async Task<BrainObservationResult> RunBrainWithCoordinatorAsync(TimeProvider clock, BrainObservationBudget budget,
        Func<Task<MonitoringSample>?> tryStart, IProgress<BrainObservationProgress>? progress, CancellationToken cancellationToken,
        BrainPressureCaptureCoordinator? capture, Func<TimeSpan, CancellationToken, Task>? delay = null,
        BrainOwnProcessRecorder? overhead = null, BrainGameEligibilityObserver? eligibility = null, MonitoringReadDomain? readDomain = null)
    {
        BrainOwnWindowCpu? latestOwnCpu = null;
        BrainOwnExtensionSkipReceipt? evaluatedSkip = null;
        Action<MonitoringResult>? acceptedWindow = capture is null && overhead is null && eligibility is null ? null : window =>
        {
            capture?.ConfirmAcceptedWindow(window);
            if (eligibility is not null) try { eligibility.ConfirmAcceptedWindow(window); } catch (Exception) { }
            latestOwnCpu = cancellationToken.IsCancellationRequested ? null : overhead?.Checkpoint();
        };
        var run = await new BrainObservationRunner(clock).RunAsync(budget,
            (windowProgress, token) => new MonitoringRunner(clock, delay, readDomain: readDomain).RunAsync(MonitoringDuration.Minutes5, tryStart, windowProgress, token, capture, eligibility),
            progress, cancellationToken, acceptedWindow,
            window =>
            {
                evaluatedSkip = ReferenceEquals(readDomain?.Clock, clock) ? BrainOwnExtensionBudget.Evaluate(window, readDomain, latestOwnCpu) : null;
                return evaluatedSkip is not null;
            }).ConfigureAwait(false);
        if (run.Reason == BrainObservationReason.OwnResourceBudgetReached && run.ExtensionApproved &&
            evaluatedSkip is { } skipped && skipped.Matches(run.LastWindow))
            overhead?.RecordActualExtensionSkip(skipped);
        // Consume only an allowlisted historical aggregate. The private local identity capability
        // is deliberately retired before enrichment/UI; this path cannot approve or start a trial.
        if (eligibility is not null)
        {
            try
            {
                var outcome = eligibility.Complete(run);
                using (outcome.Candidate) run = run.WithGameEligibility(outcome.Receipt);
            }
            catch (Exception) { /* optional evidence cannot invalidate the passive result */ }
        }
        return capture is null ? run : run.WithPressureCapture(capture.Complete(run));
    }

    // Observe the process-wide lease, including delayed native cleanup, without
    // waking an idle timer every 100ms. This is not permission to acquire a worker.
    public Task WaitUntilIdleAsync(CancellationToken cancellationToken) => Gate.WaitUntilIdleAsync(cancellationToken);

    private static async Task<T> WithWorker<T>(Func<MonitoringWorker, Task<T>> run)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Windows x64 monitoring is not available on this platform.");
        var lease = Gate.TryAcquire() ??
            throw new InvalidOperationException("A monitoring session or its previous native read is still active.");
        // One process-wide lease through the real provider's completion, even if an observer times out.
        MonitoringWorker worker;
        try { worker = new MonitoringWorker(new WindowsMonitoringProbe(), lease.Release); }
        catch { lease.Release(); throw; }
        try { return await run(worker).ConfigureAwait(false); }
        finally { worker.Finish(); }
    }
}

internal sealed class MonitoringWorker(IMonitoringProbe probe, Action released, TimeProvider? clock = null)
{
    private readonly CancellationTokenSource _stop = new();
    private Task<MonitoringSample>? _active;
    private int _finished;
    internal MonitoringReadDomain ReadDomain { get; } = new(clock ?? TimeProvider.System);

    // Called only by one runner; if a platform provider unexpectedly blocks, no new work is queued.
    public Task<MonitoringSample>? TryStart()
    {
        if (Volatile.Read(ref _finished) != 0 || _active is { IsCompleted: false }) return null;
        var stamp = new MonitoringTaskTiming(ReadDomain);
        var task = Task.Run(() =>
        {
            long start = ReadDomain.Clock.GetTimestamp();
            bool probeReturned = false;
            try { var sample = probe.Read(_stop.Token); probeReturned = true; return sample; }
            catch (Exception) { return MonitoringSample.Failed(); } // no exception message or raw data leaves the worker
            finally { stamp.Complete(start, ReadDomain.Clock.GetTimestamp(), probeReturned); }
        });
        stamp.Attach(task);
        return _active = task;
    }

    public void Finish()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0) return;
        _stop.Cancel();
        if (_active is { IsCompleted: false } inFlight)
        {
            // Caller returns promptly. A late value is discarded, and the next session is blocked until cleanup.
            _ = inFlight.ContinueWith(_ => Close(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        else _ = Task.Run(Close);
    }

    private void Close()
    {
        try { probe.Dispose(); }
        catch (Exception) { /* best-effort closure of an owned read-only query; no raw exception output */ }
        finally { _stop.Dispose(); released(); }
    }
}

internal sealed class MonitoringRunner(TimeProvider clock,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<Task<MonitoringSample>, TimeSpan, CancellationToken, Task<MonitoringSample>>? wait = null,
    MonitoringReadDomain? readDomain = null, MonitoringTimingRunClaim? fixtureRunClaim = null)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan SampleBudget = TimeSpan.FromSeconds(4);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((d, ct) => Task.Delay(d, clock, ct));
    private readonly Func<Task<MonitoringSample>, TimeSpan, CancellationToken, Task<MonitoringSample>> _wait =
        wait ?? ((task, timeout, ct) => task.WaitAsync(timeout, clock, ct));

    internal static TimeSpan Validate(MonitoringDuration duration) => duration switch
    {
        MonitoringDuration.Minutes5 or MonitoringDuration.Minutes20 or MonitoringDuration.Minutes30 or MonitoringDuration.Minutes60
            => TimeSpan.FromMinutes((int)duration),
        _ => throw new ArgumentOutOfRangeException(nameof(duration))
    };

    internal async Task<MonitoringResult> RunAsync(MonitoringDuration duration, Func<Task<MonitoringSample>?> tryStart,
        IProgress<MonitoringProgress>? progress, CancellationToken cancellationToken, BrainPressureCaptureCoordinator? pressure = null,
        BrainGameEligibilityObserver? eligibility = null)
    {
        var requested = Validate(duration);
        var startUtc = clock.GetUtcNow();
        var start = clock.GetTimestamp();
        var pressureWindow = pressure?.BeginWindow(startUtc, start);
        BrainGameEligibilityObserver.Window? eligibilityWindow = null;
        if (eligibility is not null && duration == MonitoringDuration.Minutes5)
            try { eligibilityWindow = eligibility.BeginWindow(start); } catch (Exception) { }
        int expected = (int)(requested.Ticks / Interval.Ticks), attempted = 0, skipped = 0, slot = 0;
        bool cancelled = cancellationToken.IsCancellationRequested;
        var accumulators = Enum.GetValues<MonitoringMetric>().Select(m => new MetricAccumulator(m)).ToArray();
        var memoryReadSlots = new MemoryReadSlotAccumulator();
        var powerSource = new PowerSourceAccumulator();
        var radar = new CongestionRadarAccumulator(expected);
        var idleTrend = new IdleHardwareTrendAccumulator(expected);
        var link = new LinkCounterAccumulator();
        var timingDomain = readDomain is not null && ReferenceEquals(readDomain.Clock, clock) ? readDomain : new MonitoringReadDomain(clock);
        var timing = new MonitoringTimingLedger.Builder(timingDomain, start, expected, fixtureRunClaim?.TryBegin(timingDomain));
        TimeSpan Elapsed() => clock.GetElapsedTime(start, clock.GetTimestamp());
        async Task WaitUntil(TimeSpan due)
        {
            // Timers can return before the requested boundary because of granularity. Recheck the
            // monotonic clock, avoiding early samples/falsely completed windows and zero-delay spinning.
            var minimumDelay = TimeSpan.FromMilliseconds(1);
            while (due - Elapsed() is var remaining && remaining > TimeSpan.Zero)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _delay(remaining < minimumDelay ? minimumDelay : remaining, cancellationToken).ConfigureAwait(false);
            }
        }
        IReadOnlyList<MonitoringMetricSummary> Snapshot() => Array.AsReadOnly(accumulators.Select(a => a.Snapshot(expected)).ToArray());
        void Report()
        {
            // Only explicit internal counter-only sinks for the UI omit interim metric
            // records. Final aggregate and timing ledger remain intact; arbitrary progress
            // consumers retain their original detailed snapshots.
            try
            {
                if (progress is ICounterOnlyMonitoringProgress)
                    progress.Report(new(duration, Elapsed(), expected, attempted, skipped, Array.Empty<MonitoringMetricSummary>()));
                else
                    progress?.Report(new(duration, Elapsed(), expected, attempted, skipped, Snapshot()));
            }
            catch (Exception) { /* a faulty observer cannot alter or restart the session */ }
        }
        void Record(int acceptedSlot, MonitoringSample sample)
        {
            foreach (var accumulator in accumulators) accumulator.Add(sample[accumulator.Metric]);
            memoryReadSlots.Record(sample);
            powerSource.Record(acceptedSlot, sample.PowerSource);
            radar.Record(acceptedSlot, sample);
            idleTrend.Record(acceptedSlot, sample);
        }

        try
        {
            while (slot < expected && !cancellationToken.IsCancellationRequested)
            {
                var due = Interval * slot;
                var elapsed = Elapsed();
                // No catch-up bursts after a slow read, suspension or scheduling delay.
                if (elapsed < due) await WaitUntil(due).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                elapsed = Elapsed();
                if (elapsed >= requested) { timing.Skip(slot, expected); skipped += expected - slot; slot = expected; break; }
                int currentSlot = Math.Min(expected - 1, Math.Max(slot, (int)(elapsed.Ticks / Interval.Ticks)));
                timing.Skip(slot, currentSlot);
                skipped += currentSlot - slot;
                slot = currentSlot + 1;
                long dispatchedAt = clock.GetTimestamp();
                // One deadline for dispatch plus observation, capped by the exact
                // nominal window. A slow synchronous dispatch must not grant a
                // fresh four seconds to the same worker after it returns.
                var budget = requested - clock.GetElapsedTime(start, dispatchedAt);
                if (budget > SampleBudget) budget = SampleBudget;
                if (budget <= TimeSpan.Zero) { timing.Skip(currentSlot, currentSlot + 1); skipped++; break; }
                Task<MonitoringSample>? task;
                bool dispatchFailed = false;
                try { task = tryStart(); }
                catch (Exception) { task = Task.FromResult(MonitoringSample.Failed()); dispatchFailed = true; }
                if (task is null) { timing.Skip(currentSlot, currentSlot + 1); skipped++; Report(); continue; }
                attempted++;
                MonitoringSample sample;
                var timingState = dispatchFailed ? MonitoringSlotState.Failed : MonitoringSlotState.Completed;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remaining = budget - clock.GetElapsedTime(dispatchedAt, clock.GetTimestamp());
                    if (remaining < TimeSpan.Zero || remaining == TimeSpan.Zero && !task.IsCompleted)
                    {
                        // Do not wait again on an exhausted slot. The existing worker
                        // still owns its in-flight read and drain/cleanup lease.
                        sample = MonitoringSample.Failed();
                        timingState = MonitoringSlotState.Failed;
                    }
                    else
                    {
                        sample = await _wait(task, remaining, cancellationToken).ConfigureAwait(false);
                        // The observer can wake late, even when the wait was correctly
                        // limited. No value outside the shared budget is accepted.
                        if (clock.GetElapsedTime(dispatchedAt, clock.GetTimestamp()) > budget)
                        { sample = MonitoringSample.Failed(); timingState = MonitoringSlotState.Failed; }
                    }
                    if (cancellationToken.IsCancellationRequested) { sample = MonitoringSample.Unknown(); timingState = MonitoringSlotState.Unknown; cancelled = true; }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                { sample = MonitoringSample.Unknown(); timingState = MonitoringSlotState.Unknown; cancelled = true; }
                catch (Exception) { sample = MonitoringSample.Failed(); timingState = MonitoringSlotState.Failed; }
                long observedAt = clock.GetTimestamp();
                // The exact nominal observation window is half-open. Dispatch overhead can
                // exhaust it even when the subsequent wait is within its original budget.
                if (timingState == MonitoringSlotState.Completed && clock.GetElapsedTime(start, observedAt) >= requested)
                { sample = MonitoringSample.Failed(); timingState = MonitoringSlotState.Failed; }
                var readReceipt = timingState == MonitoringSlotState.Completed ? MonitoringTaskTiming.ReadAccepted(task, sample, timingDomain) : null;
                if (readReceipt is { ProbeReturned: false }) timingState = MonitoringSlotState.Failed;
                timing.Attempt(currentSlot, dispatchedAt, observedAt, readReceipt?.Bracket, timingState, sample);
                // A failed exact probe must not supply a hidden counter baseline, even if a future
                // provider returns a populated sample alongside its failure stamp.
                link.Record(currentSlot, timingState == MonitoringSlotState.Completed ? sample.LinkCounters :
                    sample.LinkCounters is null ? null : LinkCounterSample.Unknown);
                Record(currentSlot, sample);
                if (!cancelled && !cancellationToken.IsCancellationRequested && eligibilityWindow is not null)
                {
                    try { eligibility!.ObserveAcceptedSlot(eligibilityWindow, currentSlot, sample, clock.GetTimestamp()); }
                    catch (Exception) { eligibilityWindow = null; } // no optional failure can discard the passive poll
                }
                if (!cancelled && !cancellationToken.IsCancellationRequested && pressureWindow is not null)
                {
                    try { pressure!.Observe(pressureWindow, currentSlot, sample, clock.GetUtcNow(), clock.GetTimestamp()); }
                    catch (Exception) { pressure!.FailClosed(); } // optional gate cannot fail the system poll
                }
                Report();
                if (cancelled) break;
            }
            if (!cancelled && !cancellationToken.IsCancellationRequested)
            {
                await WaitUntil(requested).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { cancelled = true; }
        cancelled |= cancellationToken.IsCancellationRequested;
        // On normal completion, every planned slot is accounted for. Cancellation leaves future slots unscheduled.
        if (!cancelled) skipped = expected - attempted;
        Report();
        long finishedAt = clock.GetTimestamp();
        var result = new MonitoringResult(duration, startUtc, clock.GetUtcNow(), clock.GetElapsedTime(start, finishedAt), Interval, expected, attempted, skipped, cancelled, Snapshot())
        { MemoryReadSlots = memoryReadSlots.Snapshot(), CongestionRadar = radar.Snapshot(), PowerSourceSlots = powerSource.Snapshot(), IdleHardwareTrend = idleTrend.Snapshot(), LinkCounters = link.Snapshot() };
        MonitoringTimingLedger.Attach(result, timing.Seal(finishedAt, attempted, skipped, cancelled));
        if (pressureWindow is not null) pressure!.RecordWindowResult(pressureWindow, result);
        if (eligibilityWindow is not null) try { eligibility!.RecordWindowResult(eligibilityWindow, result); } catch (Exception) { }
        return result;
    }
}

internal sealed class MetricAccumulator(MonitoringMetric metric)
{
    public MonitoringMetric Metric { get; } = metric;
    private int _valid, _unknown, _unavailable, _failed;
    private double _minimum, _maximum, _mean;
    internal static bool IsPercentage(MonitoringMetric value) => value is MonitoringMetric.CpuPercent or
        MonitoringMetric.DpcPercent or MonitoringMetric.InterruptPercent or MonitoringMetric.MemoryUsedPercent or
        MonitoringMetric.CommitUsedPercent or MonitoringMetric.GpuUtilizationPercent;

    internal static bool IsValidValue(MonitoringMetric metric, double value) => double.IsFinite(value) && value >= 0 &&
        (!IsPercentage(metric) || value <= 100) &&
        (metric != MonitoringMetric.CpuUtilityPercentOfNominalCapacity || value <= 1000);

    public void Add(MetricReading reading)
    {
        switch (reading.Availability)
        {
            case MonitoringAvailability.Available when reading.Value is double x && IsValidValue(Metric, x):
                if (++_valid == 1) _minimum = _maximum = _mean = x;
                else
                {
                    _minimum = Math.Min(_minimum, x);
                    _maximum = Math.Max(_maximum, x);
                    _mean += (x - _mean) / _valid;
                }
                break;
            case MonitoringAvailability.Unavailable: _unavailable++; break;
            case MonitoringAvailability.Failed: _failed++; break;
            default: _unknown++; break;
        }
    }

    public MonitoringMetricSummary Snapshot(int expected)
    {
        var availability = _valid > 0
            ? (_valid == expected ? MonitoringAvailability.Available : MonitoringAvailability.Partial)
            : _failed > 0 ? MonitoringAvailability.Failed : _unknown > 0 ? MonitoringAvailability.Unknown
            : _unavailable > 0 ? MonitoringAvailability.Unavailable : MonitoringAvailability.Unknown;
        return new(Metric, availability, _valid, _unavailable, _unknown, _failed,
            _valid == 0 ? null : _minimum, _valid == 0 ? null : _mean, _valid == 0 ? null : _maximum,
            100.0 * _valid / expected);
    }
}
