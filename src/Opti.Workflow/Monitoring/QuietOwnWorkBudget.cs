using Opti.Native;
using Opti.Workflow.Game;

namespace Opti.Workflow.Monitoring;

/// <summary>Only Opti's own scheduling policy. Never an app/process setting or game-performance claim.</summary>
public enum QuietOwnWorkKind { PassiveCounters, DeepRead, ReportPublication, Download, UpdateMetadata }
public enum QuietOwnWorkOutcome { Completed, DeferredForegroundGame, DeferredUnknownForeground, DeferredCooldown, Busy, Cancelled, Failed }
public sealed record QuietOwnWorkResult<T>(QuietOwnWorkOutcome Outcome, T? Value) where T : class;

public interface IQuietForegroundSource
{
    Task<QuietForegroundState> ReadAsync(CancellationToken token);
}

/// <summary>One read-only foreground category, no extra polling when there is no own expensive job.
/// A nonmatching foreground image is not proof no game is running.</summary>
public sealed class WindowsQuietForegroundSource : IQuietForegroundSource
{
    private static int _busy;
    private static readonly HashSet<string> KnownGames = new(BackgroundThrottler.KnownGames, StringComparer.OrdinalIgnoreCase);
    public async Task<QuietForegroundState> ReadAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested || !OperatingSystem.IsWindows() ||
            Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return QuietForegroundState.Unknown;
        Task<QuietForegroundState> work;
        try
        {
            work = Task.Run(() =>
            {
                try { return OperatingSystem.IsWindows() ? ProcessPowerNative.ReadQuietForeground(KnownGames.Contains) : QuietForegroundState.Unknown; }
                catch { return QuietForegroundState.Unknown; }
                finally { Volatile.Write(ref _busy, 0); }
            });
        }
        catch { Volatile.Write(ref _busy, 0); return QuietForegroundState.Unknown; }
        try { return await work.WaitAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false); }
        catch (TimeoutException) { return QuietForegroundState.Unknown; }
        catch (OperationCanceledException) { return QuietForegroundState.Unknown; }
    }
}

/// <summary>One local owner lease, no queued jobs/retries. Expensive background work can be
/// cancelled without releasing ownership early. An explicit task may start during a game,
/// but never concurrently through this scheduler. Passive counters need not be paused.
/// Actual effect on Opti's overhead requires an independent measurement.</summary>
public sealed class QuietOwnWorkBudget(TimeProvider clock)
{
    internal static readonly TimeSpan GameCooldown = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ForegroundPollInterval = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private WorkLease? _active;
    private QuietForegroundState _foreground;
    private long? _observedAt, _lastGameAt;
    private static bool Expensive(QuietOwnWorkKind kind) => kind != QuietOwnWorkKind.PassiveCounters;
    public bool UsesClock(TimeProvider candidate) => ReferenceEquals(clock,candidate);
    public bool IsIdle { get { lock (_gate) return _active is null; } }

    public void Observe(QuietForegroundState state)
    {
        WorkLease? cancel = null;
        lock (_gate)
        {
            long now = clock.GetTimestamp();
            bool regressed = _observedAt is long previous && clock.GetElapsedTime(previous, now) < TimeSpan.Zero;
            if (!Enum.IsDefined(state) || regressed) state = QuietForegroundState.Unknown;
            // Keep the high-water mark if the supplied monotonic clock regresses.
            if (!regressed) _observedAt = now;
            _foreground = state;
            if (state == QuietForegroundState.RecognizedGame) _lastGameAt = now;
            if (_active is { BackgroundExpensive: true } active && Admission(now) != QuietOwnWorkOutcome.Completed)
            {
                active.MarkDeferred(Admission(now));
                cancel = active;
            }
        }
        cancel?.Cancel();
    }

    private QuietOwnWorkOutcome Admission(long now)
    {
        if (_observedAt is not long observed) return QuietOwnWorkOutcome.DeferredUnknownForeground;
        var age = clock.GetElapsedTime(observed, now);
        if (age < TimeSpan.Zero || age > ForegroundPollInterval + TimeSpan.FromSeconds(1))
            return QuietOwnWorkOutcome.DeferredUnknownForeground;
        if (_foreground == QuietForegroundState.RecognizedGame) return QuietOwnWorkOutcome.DeferredForegroundGame;
        if (_foreground != QuietForegroundState.OtherObserved) return QuietOwnWorkOutcome.DeferredUnknownForeground;
        if (_lastGameAt is long last)
        {
            var sinceGame = clock.GetElapsedTime(last, now);
            if (sinceGame < TimeSpan.Zero || sinceGame < GameCooldown) return QuietOwnWorkOutcome.DeferredCooldown;
        }
        return QuietOwnWorkOutcome.Completed;
    }

    internal (WorkLease? Lease, QuietOwnWorkOutcome Outcome) TryBegin(QuietOwnWorkKind kind, bool explicitRequest)
    {
        lock (_gate)
        {
            if (_active is not null) return (null, QuietOwnWorkOutcome.Busy);
            if (!Enum.IsDefined(kind)) return (null, QuietOwnWorkOutcome.Failed);
            bool backgroundExpensive = !explicitRequest && Expensive(kind);
            var outcome = backgroundExpensive ? Admission(clock.GetTimestamp()) : QuietOwnWorkOutcome.Completed;
            if (outcome != QuietOwnWorkOutcome.Completed) return (null, outcome);
            return (_active = new WorkLease(this, backgroundExpensive), QuietOwnWorkOutcome.Completed);
        }
    }

    internal sealed class WorkLease(QuietOwnWorkBudget owner, bool backgroundExpensive)
    {
        private readonly CancellationTokenSource _stop = new();
        private int _deferred = (int)QuietOwnWorkOutcome.Completed;
        internal bool BackgroundExpensive => backgroundExpensive;
        internal CancellationToken Token => _stop.Token;
        internal QuietOwnWorkOutcome Outcome => (QuietOwnWorkOutcome)Volatile.Read(ref _deferred);
        internal void MarkDeferred(QuietOwnWorkOutcome outcome) =>
            Interlocked.CompareExchange(ref _deferred, (int)outcome, (int)QuietOwnWorkOutcome.Completed);
        internal void Cancel()
        {
            try { _stop.Cancel(); } catch (ObjectDisposedException) { } catch (AggregateException) { }
        }
        // Only the worker-completion path, after actual provider drain, may release.
        internal void Complete()
        {
            lock (owner._gate)
                if (ReferenceEquals(owner._active, this)) owner._active = null;
            _stop.Dispose();
        }
    }

    /// <summary>Execute one optional background follow-up. Read categories at admission,
    /// during actual work and before accepting output. A deferral discards this window's
    /// output, rather than relabelling missing data or carrying it to a later window.
    /// The callback owns actual worker/drain completion; it must not return early while
    /// its own work is still active unless `drain` observes that actual lifetime.</summary>
    public Task<QuietOwnWorkResult<T>> RunBackgroundAsync<T>(QuietOwnWorkKind kind,
        IQuietForegroundSource source, Func<CancellationToken,Task<T?>> work, Func<Task> drain,
        CancellationToken token, Func<bool>? stillCurrent = null) where T:class =>
        RunAsync(kind,false,source,work,drain,token,stillCurrent);

    /// <summary>Explicit own task: no foreground acquisition or game/unknown refusal, but it
    /// shares the same actual completion lease. Busy is honest; no duplicate or queued retry.</summary>
    public Task<QuietOwnWorkResult<T>> RunExplicitAsync<T>(QuietOwnWorkKind kind,
        Func<CancellationToken,Task<T?>> work,Func<Task> drain,CancellationToken token,
        Func<bool>? stillCurrent=null) where T:class =>
        RunAsync(kind,true,null,work,drain,token,stillCurrent);

    private async Task<QuietOwnWorkResult<T>> RunAsync<T>(QuietOwnWorkKind kind,bool explicitRequest,
        IQuietForegroundSource? source, Func<CancellationToken,Task<T?>> work, Func<Task> drain,
        CancellationToken token, Func<bool>? stillCurrent) where T:class
    {
        // Preserve the caller's synchronization context across every admission await.
        // The source is already asynchronous/bounded. Do not dispatch its initiation
        // to an unowned worker after the caller's last local ownership verification.
        bool Current()
        {
            try { return !token.IsCancellationRequested && (stillCurrent?.Invoke() ?? true); }
            catch { return false; }
        }
        async Task<QuietForegroundState> Read(CancellationToken ct)
        {
            try { return source is null ? QuietForegroundState.Unknown : await source.ReadAsync(ct); }
            catch { return QuietForegroundState.Unknown; }
        }
        if (!Current()) return new(QuietOwnWorkOutcome.Cancelled, null);
        if (!explicitRequest && Expensive(kind))
        {
            var state=await Read(token);
            if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
            Observe(state);
        }
        if (!Current()) return new(QuietOwnWorkOutcome.Cancelled, null);
        var (lease, admission) = TryBegin(kind,explicitRequest);
        if (lease is null) return new(admission,null);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
        bool workerInvoked=false;
        Task<T?>? worker=null;
        try
        {
            if (lease.BackgroundExpensive && Current())
            {
                var state=await Read(linked.Token);
                if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
                Observe(state);
            }
            if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
            if (lease.Outcome != QuietOwnWorkOutcome.Completed) return new(lease.Outcome,null);
            if (linked.IsCancellationRequested) return new(QuietOwnWorkOutcome.Cancelled,null);
            // No intervening await or dispatcher hop between owning caller check and callback.
            workerInvoked=true;
            worker=work(linked.Token);
            while (!worker.IsCompleted)
            {
                if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
                var delay = Task.Delay(ForegroundPollInterval, clock, linked.Token);
                if (await Task.WhenAny(worker,delay) == worker) break;
                if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
                if (linked.IsCancellationRequested) break;
                if (lease.BackgroundExpensive)
                {
                    var state=await Read(linked.Token);
                    if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
                    Observe(state);
                }
            }
            if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
            if (!linked.IsCancellationRequested && lease.BackgroundExpensive)
            {
                var state=await Read(linked.Token);
                if (!Current()) return new(QuietOwnWorkOutcome.Cancelled,null);
                Observe(state);
            }
            if (lease.Outcome != QuietOwnWorkOutcome.Completed) return new(lease.Outcome,null);
            if (!Current() || linked.IsCancellationRequested) return new(QuietOwnWorkOutcome.Cancelled,null);
            if (!worker.IsCompletedSuccessfully) return new(QuietOwnWorkOutcome.Failed,null);
            var value=await worker;
            if (!Current() || linked.IsCancellationRequested) return new(QuietOwnWorkOutcome.Cancelled,null);
            return value is null ? new(QuietOwnWorkOutcome.Failed,null) : new(QuietOwnWorkOutcome.Completed,value);
        }
        catch (OperationCanceledException) when (!Current() || linked.IsCancellationRequested)
        { return new(QuietOwnWorkOutcome.Cancelled,null); }
        catch { return new(QuietOwnWorkOutcome.Failed,null); }
        finally
        {
            // Cancellation may be cooperative or the provider may be blocked. Do not
            // await unbounded cleanup on the UI; the one lease stays until actual drain.
            try { linked.Cancel(); } catch (AggregateException) { }
            if (!workerInvoked) { linked.Dispose(); lease.Complete(); }
            else _ = ReleaseAfterDrain();
        }
        async Task ReleaseAfterDrain()
        {
            if (worker is not null) try { await worker.ConfigureAwait(false); } catch { }
            try { await drain().ConfigureAwait(false); }
            catch { return; } // unknown drain remains busy; never grants a second lease
            finally { linked.Dispose(); }
            lease.Complete();
        }
    }
}
