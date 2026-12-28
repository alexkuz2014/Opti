using System.Diagnostics;
using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class ObservedWorkloadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private const string PrivateName = "private_fixture_process_xyz";
    private static readonly ObservedWorkloadClass[] Classes = [ObservedWorkloadClass.Chrome, ObservedWorkloadClass.RustDesk,
        ObservedWorkloadClass.Obs, ObservedWorkloadClass.Steam, ObservedWorkloadClass.Spotify];

    private static ObservedWorkloadSnapshot Observation(params string?[] names)
    {
        var collector = new WorkloadNameObservation(names.Length, Now.AddSeconds(-5));
        foreach (var name in names) collector.Observe(name);
        return collector.Snapshot();
    }

    [Theory]
    [InlineData("ChRoMe", ObservedWorkloadClass.Chrome)]
    [InlineData("rustdesk", ObservedWorkloadClass.RustDesk)]
    [InlineData("OBS64", ObservedWorkloadClass.Obs)]
    [InlineData("obs32", ObservedWorkloadClass.Obs)]
    [InlineData("Steam", ObservedWorkloadClass.Steam)]
    [InlineData("steamwebhelper", ObservedWorkloadClass.Steam)]
    [InlineData("spotify", ObservedWorkloadClass.Spotify)]
    public void ExactNamesOnlyWithDistinctNotSeenState(string name, ObservedWorkloadClass app)
    {
        var snapshot = Observation(name, PrivateName, name.ToUpperInvariant());
        Assert.True(snapshot.IsValid);
        Assert.Equal(WorkloadObservationCoverage.Complete, snapshot.Coverage);
        Assert.Equal(app, snapshot.ObservedClasses);
        Assert.Equal(WorkloadClassPresence.Observed, snapshot.Presence(app));
        Assert.All(Classes.Where(c => c != app), c => Assert.Equal(WorkloadClassPresence.NotObservedInSnapshot, snapshot.Presence(c)));
        Assert.DoesNotContain(PrivateName, JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public void AllUnknownOrNotExactDoNotBecomeProductOrOptionalRole()
    {
        var snapshot = Observation(PrivateName, "chromehelper", "Chrome.exe", "preRustDesk", "obs64-backup", "steamxxx", "spotify background");
        Assert.Equal(WorkloadObservationCoverage.Complete, snapshot.Coverage);
        Assert.Equal(ObservedWorkloadClass.None, snapshot.ObservedClasses);
        Assert.All(Classes, c => Assert.Equal(WorkloadClassPresence.NotObservedInSnapshot, snapshot.Presence(c)));
        var path = Observation("chrome", "C:/private/spotify", @"C:\private\rustdesk", "x\nobs64", null, new string('s', 261));
        Assert.Equal(WorkloadObservationCoverage.Partial, path.Coverage);
        Assert.Equal(ObservedWorkloadClass.Chrome, path.ObservedClasses);
        Assert.All(Classes.Skip(1), c => Assert.Equal(WorkloadClassPresence.Unknown, path.Presence(c)));
    }

    [Fact]
    public void IncompleteOrUnavailableNeverClaimsAbsence()
    {
        foreach (var snapshot in new[] { Observation(), Observation(null, "", "  "),
            new WorkloadNameObservation(2, Now).Snapshot() })
        {
            Assert.Equal(WorkloadObservationCoverage.Unavailable, snapshot.Coverage);
            Assert.All(Classes, c => Assert.Equal(WorkloadClassPresence.Unknown, snapshot.Presence(c)));
        }
        var limited = new WorkloadNameObservation(WorkloadNameObservation.MaximumNames + 1, Now);
        limited.Observe("chrome");
        for (int i = 1; i < WorkloadNameObservation.MaximumNames; i++) limited.Observe(PrivateName);
        limited.Observe("spotify"); // beyond cap
        var partial = limited.Snapshot();
        Assert.Equal(WorkloadObservationCoverage.Partial, partial.Coverage);
        Assert.Equal(WorkloadClassPresence.Observed, partial.Presence(ObservedWorkloadClass.Chrome));
        Assert.Equal(WorkloadClassPresence.Unknown, partial.Presence(ObservedWorkloadClass.Spotify));
        Assert.Equal(WorkloadClassPresence.Unknown, partial.Presence((ObservedWorkloadClass)128));
        Assert.Equal(WorkloadClassPresence.Unknown, partial.Presence(ObservedWorkloadClass.Chrome | ObservedWorkloadClass.Spotify));
    }

    [Fact]
    public void ActualMonitoringFactoryWritesUnavailableAndManualCollectorClearsStaleContext()
    {
        int enumerations = 0;
        Process[] Empty() { enumerations++; return []; }
        // Fully synthetic process source, no access to the actual operating system or registry.
        var monitoring = BackgroundCollector.CreateMonitoringOnly(_ => [], Empty);
        var p = new SystemProfile();
        p.Background.ObservedWorkload = Observation("chrome");
        monitoring.Collect(p);
        Assert.Equal(1, enumerations);
        Assert.Equal(WorkloadObservationCoverage.Unavailable, Assert.IsType<ObservedWorkloadSnapshot>(p.Background.ObservedWorkload).Coverage);
        p.Background.ObservedWorkload = Observation("chrome");
        new BackgroundCollector(_ => [], _ => "", _ => [], Empty).Collect(p);
        Assert.Equal(2, enumerations);
        Assert.Null(p.Background.ObservedWorkload);
        var unavailable = BackgroundCollector.CreateMonitoringOnly(_ => [], () => [new Process()]);
        unavailable.Collect(p); // unattached Process, name access unavailable; never launched
        Assert.Equal(WorkloadObservationCoverage.Unavailable, p.Background.ObservedWorkload!.Coverage);
        var failure = BackgroundCollector.CreateMonitoringOnly(_ => [], () => throw new System.ComponentModel.Win32Exception());
        Assert.Throws<System.ComponentModel.Win32Exception>(() => failure.Collect(p));
        Assert.Equal(WorkloadObservationCoverage.Unavailable, p.Background.ObservedWorkload!.Coverage);
    }

    private static SystemProfile Profile(ObservedWorkloadSnapshot snapshot) => new()
    {
        CollectedAt = Now.AddSeconds(-10), Background = new() { ObservedWorkload = snapshot },
    };

    private static DiagnosticDecisionResult Decision(bool busy = true, bool stability = false)
    {
        var end = Now.AddSeconds(-15);
        MonitoringMetricSummary Row(MonitoringMetric metric, double value) => metric == MonitoringMetric.GpuUtilizationPercent
            ? new(metric, MonitoringAvailability.Unavailable, 0, 60, 0, 0, null, null, null, 0)
            : new(metric, MonitoringAvailability.Available, 60, 0, 0, 0, value, value, value, 100);
        var monitoring = new MonitoringResult(MonitoringDuration.Minutes5, end.AddMinutes(-5), end, TimeSpan.FromMinutes(5),
            TimeSpan.FromSeconds(5), 60, 60, 0, false, Enum.GetValues<MonitoringMetric>().Select(m => Row(m, busy ? m switch
            {
                MonitoringMetric.CpuPercent => 92, MonitoringMetric.MemoryUsedPercent => 91, MonitoringMetric.CommitUsedPercent => 94,
                MonitoringMetric.MemoryPagesInputPerSecond => 52, MonitoringMetric.DiskReadOperationsPerSecond => 60,
                MonitoringMetric.DiskAverageReadLatencyMilliseconds => 30, MonitoringMetric.NetworkReceivedBytesPerSecond => 800_000,
                _ => 0,
            } : m switch { MonitoringMetric.CpuPercent => 45, MonitoringMetric.MemoryUsedPercent => 60,
                MonitoringMetric.CommitUsedPercent => 50, _ => 0 })).ToArray());
        var reliability = new ReliabilityResult(end, monitoring.StartedUtc, end, Enum.GetValues<ReliabilitySource>()
            .Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray());
        var actual = DiagnosticDecisionEngine.Evaluate(new(monitoring, reliability, null, Now, DiagnosticDecisionScope.SystemMonitorAll));
        return actual with { StabilityStop = stability };
    }

    [Fact]
    public void BusyMultitaskingAutomaticContextProvidesConditionalChoicesWithNoApprovalOrAppEvidence()
    {
        var profile = Profile(Observation("chrome", "rustdesk", "obs64", "steam", "spotify", PrivateName));
        var review = GameReservePolicy.ReviewObservedContext(Decision(), profile, Now);
        Assert.Equal(GameReserveEvidenceScope.SystemAndObservedPresence, review.EvidenceScope);
        Assert.Equal(GameReserveState.SourceUnavailable, review.State);
        Assert.False(review.CanActivate);
        Assert.False(review.HasNativeEvidence);
        Assert.Empty(review.Ledger);
        Assert.Empty(review.Rejected);
        Assert.Null(review.Candidate);
        Assert.NotNull(review.ObservedContext);
        Assert.All(new[] { "Chrome", "RustDesk", "OBS", "Steam", "Spotify" }, label => Assert.Contains(label, review.ObservedContextText));
        Assert.Contains("не подтверждает", review.ObservedContextText);
        Assert.Contains("без ограничений", review.ObservedContextText);
        Assert.Equal(new[] { GameReserveAdviceKind.ObsEncoderAndRenderHeadroom, GameReserveAdviceKind.ChromeInactiveTabsOnly,
            GameReserveAdviceKind.RustDeskInteractiveQuality, GameReserveAdviceKind.SteamDownloadControls,
            GameReserveAdviceKind.MemoryAndCommitCheck, GameReserveAdviceKind.StorageActivityCheck,
            GameReserveAdviceKind.PreserveAudio }, review.Advice.Select(a => a.Kind));
        Assert.Equal(5, review.Advice.Count(a => a.BasedOnNameMatch));
        Assert.All(review.Advice.Where(a => a.BasedOnNameMatch), a => Assert.StartsWith("Если", a.Instruction));
        Assert.DoesNotContain(PrivateName, review.ObservedContextText);
        Assert.DoesNotContain(PrivateName, JsonSerializer.Serialize(review));
        Assert.DoesNotContain("ObservedContext", JsonSerializer.Serialize(review));
    }

    [Fact]
    public void PartialContextAndStableLowLoadDoNotInventAdviceForOtherApps()
    {
        var partial = GameReservePolicy.ReviewObservedContext(Decision(), Profile(Observation("chrome", null)), Now);
        Assert.Contains("неполный", partial.ObservedContextText);
        Assert.Contains("Chrome", partial.ObservedContextText);
        Assert.DoesNotContain("RustDesk", partial.ObservedContextText);
        Assert.Single(partial.Advice, a => a.BasedOnNameMatch);
        var low = GameReservePolicy.ReviewObservedContext(Decision(false), Profile(Observation("chrome", "obs64", "steam", "rustdesk")), Now);
        Assert.Empty(low.Advice);
        var stability = GameReservePolicy.ReviewObservedContext(Decision(stability: true), Profile(Observation("chrome", "obs64", "steam", "rustdesk", "spotify")), Now);
        Assert.Equal(GameReserveState.StabilityReviewRequired, stability.State);
        Assert.Equal(GameReserveAdviceKind.PreserveAudio, Assert.Single(stability.Advice).Kind);
    }

    [Theory]
    [InlineData("missing-profile")]
    [InlineData("missing-decision")]
    [InlineData("stale-profile")]
    [InlineData("pre-profile")]
    [InlineData("future")]
    [InlineData("invalid-flags")]
    [InlineData("invalid-coverage")]
    [InlineData("unavailable-with-flags")]
    [InlineData("invalid-clock")]
    [InlineData("serialized")]
    public void NonCurrentOrMalformedContextFailsClosed(string kind)
    {
        var original = Observation("chrome", "obs64");
        SystemProfile? profile = Profile(original);
        DiagnosticDecisionResult? decision = Decision();
        switch (kind)
        {
            case "missing-profile": profile = null; break;
            case "missing-decision": decision = null; break;
            case "stale-profile": profile.CollectedAt = Now.AddMinutes(-3); break;
            case "pre-profile": profile.Background.ObservedWorkload = original with { ObservedAtUtc = Now.AddSeconds(-11) }; break;
            case "future": profile.Background.ObservedWorkload = original with { ObservedAtUtc = Now.AddSeconds(1) }; break;
            case "invalid-flags": profile.Background.ObservedWorkload = original with { ObservedClasses = (ObservedWorkloadClass)128 }; break;
            case "invalid-coverage": profile.Background.ObservedWorkload = original with { Coverage = (WorkloadObservationCoverage)42 }; break;
            case "unavailable-with-flags": profile.Background.ObservedWorkload = original with { Coverage = WorkloadObservationCoverage.Unavailable }; break;
            case "invalid-clock": profile.Background.ObservedWorkload = original with { ObservedAtUtc = original.ObservedAtUtc.ToOffset(TimeSpan.FromHours(2)) }; break;
            case "serialized": profile = JsonSerializer.Deserialize<SystemProfile>(JsonSerializer.Serialize(profile)); break;
        }
        var review = GameReservePolicy.ReviewObservedContext(decision, profile, Now);
        Assert.Null(review.ObservedContext);
        Assert.Contains("недоступен", review.ObservedContextText);
        Assert.DoesNotContain(review.Advice, a => a.BasedOnNameMatch);
        Assert.Null(review.Candidate);
        Assert.False(review.CanActivate);
    }

    [Fact]
    public void ImportedOrStaleEvidenceDoesNotBecomeAppAdviceAndLocalObservationIsNeverExported()
    {
        var profile = Profile(Observation("chrome", "obs64", "rustdesk", "steam"));
        var original = Decision();
        var invalid = original with { NextSteps = original.NextSteps.Select(step => step with
        {
            Evidence = step.Evidence.Select(e => e with { Source = DiagnosticEvidenceSource.ImportedClassifier,
                Strength = DiagnosticEvidenceStrength.ReportedOnly }).ToArray(),
        }).ToArray() };
        Assert.Empty(GameReservePolicy.ReviewObservedContext(invalid, profile, Now).Advice);
        var stale = original with { NextSteps = original.NextSteps.Select(step => step with
        {
            Evidence = step.Evidence.Select(e => e with { FromUtc = Now.AddMinutes(-15), ToUtc = Now.AddMinutes(-6) }).ToArray(),
        }).ToArray() };
        Assert.Empty(GameReservePolicy.ReviewObservedContext(stale, profile, Now).Advice);
        Assert.DoesNotContain("ObservedWorkload", JsonSerializer.Serialize(profile));
        var imported = JsonSerializer.Deserialize<BackgroundInfo>("{\"ObservedWorkload\":{\"ObservedAtUtc\":\"2026-12-31T11:59:55+00:00\",\"Coverage\":2,\"ObservedClasses\":31}}");
        Assert.Null(imported!.ObservedWorkload);
        var json = DevShareReport.Build(new AnalysisResult { Profile = profile, Findings = [] }, DevShareBuildIdentity.Unknown,
            Now, profile.CollectedAt).ToJson();
        Assert.DoesNotContain("observedWorkload", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rustdesk", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("spotify", json, StringComparison.OrdinalIgnoreCase);
    }
}
