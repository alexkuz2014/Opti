using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Opti.Analysis.Collectors;
using Opti.Core.Software;

namespace Opti.Workflow.Monitoring;

/// <summary>Availability is distinct from a measured zero. CompleteRetained covers only returned retained events, not historical log retention.</summary>
public enum SecurityEvidenceCoverage { Unavailable, Complete, CompleteRetained, Partial, LimitReached, AccessDenied, Failed, Cancelled, BudgetExceeded }
public enum SecurityCenterAntivirusHealth { Good, NotMonitored, Poor, Snoozed }
public sealed record SecurityCenterEvidence(SecurityEvidenceCoverage Coverage, SecurityCenterAntivirusHealth? Health);
public sealed record DefenderCurrentEvidence(SecurityEvidenceCoverage Coverage, bool? Antivirus, bool? RealTime, int? ActiveTypes);
/// <summary>Fixed recent event counts, not unique threats, remediation success, or proof of an infection.</summary>
public sealed record DefenderEventEvidence(SecurityEvidenceCoverage Coverage, int? DetectionRecords,
    int? ActionRecords, int? ActionFailureRecords);
/// <summary>Local security observation only. A high idle load is not an antivirus finding.</summary>
public sealed record SecurityEvidenceReceipt(DateTimeOffset ReadThroughUtc, SecurityCenterEvidence SecurityCenter,
    DefenderCurrentEvidence Defender, DefenderEventEvidence DefenderEvents24h);

public interface ISecurityEvidenceService
{
    Task<SecurityEvidenceReceipt> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>A background admission may hold ownership until real provider drain, even if
/// the caller stopped waiting. No mutation, scan, or restart authority.</summary>
public interface IQuietSecurityEvidenceService : ISecurityEvidenceService
{
    bool IsQuietReadIdle { get; }
    Task WaitForQuietDrainAsync();
}

/// <summary>Bounded read-only Windows security evidence, no product names, raw event content, scans, or system changes.</summary>
public sealed class WindowsSecurityEvidence : IQuietSecurityEvidenceService
{
    internal const int MaximumEventRows = 128;
    internal const string Channel = "Microsoft-Windows-Windows Defender/Operational";
    internal const string Provider = "Microsoft-Windows-Windows Defender";
    // A one-hour query slack tolerates query scheduling delay. Managed code enforces the exact 24h window.
    internal const string Query = "*[System[Provider[@Name='Microsoft-Windows-Windows Defender'] and (EventID=1116 or EventID=1117 or EventID=1118 or EventID=1119) and TimeCreated[timediff(@SystemTime) <= 90000000]]]";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private static readonly OwnedReadDrainGate LocalReadGate = new();
    public bool IsQuietReadIdle => LocalReadGate.IsIdle && !DefenderEvidence.CurrentReadInFlight;
    public async Task WaitForQuietDrainAsync()
    {
        // Only exact release signals wake deferred cleanup, even if a provider hangs.
        // Both independently owned readers must drain; a newly acquired read is rechecked.
        // No periodic collection/timer, no retry and no authority to acquire either reader.
        while (!IsQuietReadIdle)
        {
            await LocalReadGate.WaitUntilIdleAsync().ConfigureAwait(false);
            await DefenderEvidence.WaitForCurrentReadDrainAsync().ConfigureAwait(false);
        }
    }
    internal readonly record struct EventObservation(int Id, DateTimeOffset? At, bool ExpectedProvider);
    internal sealed record LocalEvidence(SecurityCenterEvidence Center, DefenderEventEvidence Events);

    public async Task<SecurityEvidenceReceipt> ReadAsync(CancellationToken cancellationToken = default)
    {
        var through = DateTimeOffset.UtcNow;
        if (cancellationToken.IsCancellationRequested)
            return Empty(through, SecurityEvidenceCoverage.Cancelled);
        if (!OperatingSystem.IsWindows())
            return Empty(through, SecurityEvidenceCoverage.Unavailable);

        // Independent source limits. The existing Defender collector retains its own process-wide WMI lease
        // through a blocked native call, shared with the manual recent-activity page.
        Task<DefenderEvidence?> defender = DefenderEvidence.ReadCurrentWindowsAsync(cancellationToken);
        var local = ReadBoundedAsync(ct => ReadLocalWindows(through, ct), cancellationToken);
        await Task.WhenAll(defender, local).ConfigureAwait(false);
        var value = await local.ConfigureAwait(false);
        return new(through, value.Center, ProjectDefender(await defender.ConfigureAwait(false), cancellationToken.IsCancellationRequested), value.Events);
    }

    private static SecurityEvidenceReceipt Empty(DateTimeOffset through, SecurityEvidenceCoverage state) =>
        new(through, new(state, null), new(state, null, null, null), new(state, null, null, null));
    private static LocalEvidence NoLocal(SecurityEvidenceCoverage state) => new(new(state, null), new(state, null, null, null));

    // Never start a second local native worker while the first is blocked, even after the caller
    // stopped waiting. Synchronous OS operations can outlive the deadline; no forceful native cancellation.
    internal static async Task<LocalEvidence> ReadBoundedAsync(Func<CancellationToken, LocalEvidence> read,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return NoLocal(SecurityEvidenceCoverage.Cancelled);
        var lease = LocalReadGate.TryAcquire();
        if (lease is null) return NoLocal(SecurityEvidenceCoverage.BudgetExceeded);
        CancellationTokenSource? workerCts = null;
        Task<LocalEvidence> worker;
        try
        {
            workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            worker = Task.Run(() =>
            {
                if (workerCts.IsCancellationRequested) return NoLocal(SecurityEvidenceCoverage.Cancelled);
                try { return read(workerCts.Token); }
                catch { return NoLocal(SecurityEvidenceCoverage.Failed); }
            });
        }
        catch
        {
            workerCts?.Dispose();
            lease.Release();
            return NoLocal(SecurityEvidenceCoverage.Failed);
        }
        try { return await worker.WaitAsync(Budget, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { workerCts.Cancel(); return NoLocal(SecurityEvidenceCoverage.BudgetExceeded); }
        catch (OperationCanceledException) { workerCts.Cancel(); return NoLocal(SecurityEvidenceCoverage.Cancelled); }
        finally
        {
            _ = worker.ContinueWith(task =>
            {
                _ = task.Exception;
                workerCts.Dispose();
                lease.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    internal static DefenderCurrentEvidence ProjectDefender(DefenderEvidence? evidence, bool cancelled)
    {
        if (cancelled) return new(SecurityEvidenceCoverage.Cancelled, null, null, null);
        if (evidence is null) return new(SecurityEvidenceCoverage.Unavailable, null, null, null);
        int? active = evidence.ActiveTypes is >= 0 and <= 256 ? evidence.ActiveTypes : null;
        var coverage = evidence.Antivirus.HasValue && evidence.RealTime.HasValue && active.HasValue ? SecurityEvidenceCoverage.Complete :
            evidence.Antivirus.HasValue || evidence.RealTime.HasValue || active.HasValue ? SecurityEvidenceCoverage.Partial : SecurityEvidenceCoverage.Unavailable;
        return new(coverage, evidence.Antivirus, evidence.RealTime, active);
    }

    internal static SecurityCenterEvidence ClassifyCenter(int result, int health)
    {
        // S_FALSE reports a synthetic POOR when the service is not running. Only S_OK
        // with a documented enum value constitutes observed aggregate antivirus health.
        if (result != 0 || health is < 0 or > 3) return new(SecurityEvidenceCoverage.Unavailable, null);
        return new(SecurityEvidenceCoverage.Complete, (SecurityCenterAntivirusHealth)health);
    }

    [SupportedOSPlatform("windows")]
    private static LocalEvidence ReadLocalWindows(DateTimeOffset through, CancellationToken ct)
    {
        SecurityCenterEvidence center;
        try
        {
            ct.ThrowIfCancellationRequested();
            int status = WscGetSecurityProviderHealth(4, out int health); // WSC_SECURITY_PROVIDER_ANTIVIRUS
            center = ClassifyCenter(status, health);
        }
        catch (OperationCanceledException) { return NoLocal(SecurityEvidenceCoverage.Cancelled); }
        catch (UnauthorizedAccessException) { center = new(SecurityEvidenceCoverage.AccessDenied, null); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        { center = new(SecurityEvidenceCoverage.Unavailable, null); }
        catch { center = new(SecurityEvidenceCoverage.Failed, null); }
        if (ct.IsCancellationRequested) return new(center, new(SecurityEvidenceCoverage.Cancelled, null, null, null));
        return new(center, SummarizeEvents(through, () => ReadEvents(ct), ct));
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<EventObservation> ReadEvents(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var config = new EventLogConfiguration(Channel);
        if (!config.IsEnabled) throw new EventLogNotFoundException();
        var query = new EventLogQuery(Channel, PathType.LogName, Query)
        {
            ReverseDirection = true, TolerateQueryErrors = false
        };
        using var reader = new EventLogReader(query) { BatchSize = 8 };
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var record = reader.ReadEvent(TimeSpan.FromMilliseconds(250));
            if (record is null) break;
            // Do not request event payload, messages, properties, XML, user/machine names, or raw threat identifiers.
            yield return new(record.Id,
                record.TimeCreated is DateTime at ? new DateTimeOffset(at.ToUniversalTime()) : null,
                string.Equals(record.ProviderName, Provider, StringComparison.Ordinal));
        }
        if (reader.LogStatus.Any(status => status.StatusCode != 0)) throw new EventLogException();
    }

    internal static DefenderEventEvidence SummarizeEvents(DateTimeOffset through,
        Func<IEnumerable<EventObservation>> source, CancellationToken ct)
    {
        int count = 0, detections = 0, actions = 0, failures = 0;
        var coverage = SecurityEvidenceCoverage.CompleteRetained;
        try
        {
            ct.ThrowIfCancellationRequested();
            foreach (var row in source())
            {
                ct.ThrowIfCancellationRequested();
                if (++count > MaximumEventRows) { coverage = SecurityEvidenceCoverage.LimitReached; break; }
                if (!row.ExpectedProvider || row.At is not { } at || row.Id is not (1116 or 1117 or 1118 or 1119))
                { coverage = SecurityEvidenceCoverage.Partial; continue; }
                if (at < through.AddHours(-24) || at > through) continue;
                if (row.Id == 1116) detections++;
                else if (row.Id == 1117) actions++;
                else failures++;
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { coverage = SecurityEvidenceCoverage.Cancelled; }
        catch (UnauthorizedAccessException) { coverage = SecurityEvidenceCoverage.AccessDenied; }
        catch (EventLogNotFoundException) { coverage = SecurityEvidenceCoverage.Unavailable; }
        catch (EventLogException ex) { coverage = ex.HResult == unchecked((int)0x80070005) ? SecurityEvidenceCoverage.AccessDenied : SecurityEvidenceCoverage.Failed; }
        catch { coverage = SecurityEvidenceCoverage.Failed; }
        // Incomplete data never yields an exact zero. Positive observations survive as lower bounds;
        // the coverage field tells the consumer that they are not exhaustive.
        int? Observed(int value) => coverage == SecurityEvidenceCoverage.CompleteRetained || value > 0 ? value : null;
        return new(coverage, Observed(detections), Observed(actions), Observed(failures));
    }

    [DllImport("wscapi.dll", ExactSpelling = true)]
    private static extern int WscGetSecurityProviderHealth(uint providers, out int health);
}
