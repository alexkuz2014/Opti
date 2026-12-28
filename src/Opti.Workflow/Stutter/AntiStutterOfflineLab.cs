using Opti.Core.Stutter;
using Opti.Measure.Capture;

namespace Opti.Workflow.Stutter;

public enum AntiStutterLabMode { Game = 1, Application, MonitorAll }
public enum AntiStutterLabStep { Prepare, Capture, Correlate, Review }

/// <summary>Fixed, safe presentation of an explicit synthetic example, not a PC measurement.</summary>
public sealed class AntiStutterLabResult
{
    internal AntiStutterLabResult(AntiStutterLabMode mode, int reportedObservations, int? observedIntervals,
        int? syntheticGpuAlignedWindows, int? syntheticLongEpisodeCount, string title, string summary, string recommendation)
        => (Mode, ReportedObservations, ObservedIntervals, SyntheticGpuAlignedWindows, SyntheticLongEpisodeCount, Title, Summary, Recommendation)
            = (mode, reportedObservations, observedIntervals, syntheticGpuAlignedWindows, syntheticLongEpisodeCount, title, summary, recommendation);

    public AntiStutterLabMode Mode { get; }
    public int ReportedObservations { get; }
    public int? ObservedIntervals { get; }
    public int? SyntheticGpuAlignedWindows { get; }
    public int? SyntheticLongEpisodeCount { get; }
    public string Title { get; }
    public string Summary { get; }
    public string Recommendation { get; }
    public bool HasNativeEvidence => false;
    public bool IsComparable => false;
}

/// <summary>Available from Opti itself. This facade has no system, provider, process or action dependency.</summary>
public sealed class AntiStutterOfflineLab
{
    /// <summary>Live capture stays unavailable until a native, owned implementation is validated.</summary>
    public static bool NativeCaptureAvailable => false;

    /// <summary>A compile-time engineering dependency check, never a switch for running a native trace.</summary>
    public static bool ExperimentalNativeControlCompiledIn =>
#if OPTI_EXPERIMENTAL_CAPTURE
        Opti.AntiStutterCapture.Experimental.ExperimentalCaptureBuild.OwnedControlCodeIncluded;
#else
        false;
#endif

    /// <summary>Only fixed in-memory observations; no files, network, player data, process discovery or settings.</summary>
    public async Task<AntiStutterLabResult> RunDemoAsync(AntiStutterLabMode mode,
        IProgress<AntiStutterLabStep>? progress, CancellationToken cancellationToken = default)
    {
        if (mode is not (AntiStutterLabMode.Game or AntiStutterLabMode.Application or AntiStutterLabMode.MonitorAll))
            throw new ArgumentOutOfRangeException(nameof(mode));
        async Task Stage(AntiStutterLabStep step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(step);
            // Gives a UI a cancellation/feedback opportunity, not a measurement of hardware time.
            await Task.Delay(step == AntiStutterLabStep.Capture ? TimeSpan.FromSeconds(4) : TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);
        }

        await Stage(AntiStutterLabStep.Prepare);
        await Stage(AntiStutterLabStep.Capture);
        var replay = CaptureFixture(mode, cancellationToken);
        await Stage(AntiStutterLabStep.Correlate);
        var result = Describe(mode, replay, cancellationToken);
        await Stage(AntiStutterLabStep.Review);
        return result;
    }

    private sealed record LabFixture(ReplayCaptureEvidence Replay,
        IReadOnlyList<ReplayObservation> Observations, IReadOnlyList<(long Start, long End)> LongIntervals,
        ReplayStreamIdentity Selected);

    private static LabFixture CaptureFixture(AntiStutterLabMode mode, CancellationToken ct)
    {
        var clock = new ReplayClock(1, 1_000); // Declared synthetic milliseconds, arbitrary local domain.
        var selected = new ReplayStreamIdentity(new ReplayProcessIdentity(100, 1), ReplayPresentSource.DxgiPresentCall, 1);
        var other = new ReplayStreamIdentity(new ReplayProcessIdentity(200, 1), ReplayPresentSource.D3d9PresentCall, 2);
        var target = mode == AntiStutterLabMode.MonitorAll ? (ReplayStreamIdentity?)null : selected;
        var replayMode = mode switch
        {
            AntiStutterLabMode.Game => ReplayMode.Game,
            AntiStutterLabMode.Application => ReplayMode.Application,
            _ => ReplayMode.MonitorAll,
        };
        var collector = new CaptureReplayCollector(new(replayMode, target, clock, 0, 6_000, 20,
            MaxObservations: 500, MaxIntervals: 500));
        var observations = new List<ReplayObservation>();
        var longIntervals = new List<(long Start, long End)>();
        long tick = 0, sequence = 0;
        while (tick < 6_000)
        {
            ct.ThrowIfCancellationRequested();
            var stream = mode == AntiStutterLabMode.MonitorAll && sequence % 2 == 0 ? other : selected;
            var activity = mode == AntiStutterLabMode.Application && tick is >= 2_500 and < 3_500
                ? ReplayActivity.Inactive : ReplayActivity.ActiveFocused;
            var observation = new ReplayObservation(stream, clock, tick, sequence, activity);
            observations.Add(observation);
            if (!collector.TryRecord(observation, ct)) break;
            // Three deterministic synthetic longer intervals. They are not measurements of the device.
            int advance = sequence is 35 or 85 or 125 ? 65 : 16;
            if (advance > 33 && tick + advance < 6_000) longIntervals.Add((tick, tick + advance));
            tick += advance;
            sequence++;
        }
        ct.ThrowIfCancellationRequested();
        var replay = collector.Complete(new(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0), ct);
        return new(replay, observations, longIntervals, selected);
    }

    // Both replay and GPU observations are generated from the same declared fixture timebase.
    // We never recover a QPC origin or adapter from a relative interval or from an imported report.
    private static GpuReplayEvidenceResult CorrelateGpu(AntiStutterLabMode mode, LabFixture fixture)
    {
        var clock = new GpuReplayQpcClock(1, 1_000);
        GpuReplayTime Range(long start, long end) => new(clock, start, end);
        var domain = new GpuReplayMemoryDomain(new GpuReplayAdapterNode(1, 0),
            GpuReplayArchitecture.Discrete, GpuReplaySegment.Local);
        var policy = new GpuReplayPolicy(GpuReplayPressureRule.CurrentUsageAbovePositiveBudget, 34);
        var drained = new ReplayCompletion(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0);
        var request = new GpuReplayRequest(fixture.Replay.Mode,
            mode == AntiStutterLabMode.MonitorAll ? null : fixture.Selected,
            mode == AntiStutterLabMode.MonitorAll ? null : domain, Range(0, 6_000), policy);
        if (mode != AntiStutterLabMode.Game) return GpuReplayEvidenceGate.Evaluate(request, null);

        // The educational scenario expressly supplies fabricated render and budget observations, including
        // complete synthetic coverage; this is intentionally a controlled example, not inference about the PC.
        var windows = fixture.LongIntervals.Select((span, index) =>
        {
            var window = Range(span.Start - 16, span.End + 16);
            var coverage = new GpuReplayCoverage(window, GpuReplayCoverageState.Complete,
                GpuReplayContinuity.ContinuousInFixture, drained);
            const GpuReplayAlternativeState checkedInFixture = GpuReplayAlternativeState.CheckedNotObserved;
            var alternatives = new GpuReplayAlternatives(checkedInFixture, checkedInFixture, checkedInFixture,
                checkedInFixture, checkedInFixture, checkedInFixture);
            GpuReplayBudgetSnapshot Budget(long tick) => new(GpuReplayScope.TargetProcess, fixture.Selected.Process,
                domain, GpuReplayBudgetOrigin.TargetProcessBudgetQuery, clock, tick, 900, 800);
            return new GpuReplayWindow(window,
                new(fixture.Selected, Range(span.Start, span.End), GpuReplaySymptomKind.ConsecutivePresentInterval, GpuReplayContext.ActiveFocused),
                new(fixture.Selected, domain.Adapter, domain.Architecture, GpuReplayAdapterRole.VerifiedRender, window),
                coverage, coverage, coverage, coverage, alternatives,
                [Budget(window.StartTick), Budget(window.EndTick - 1)],
                [new((ulong)index + 1, GpuReplayScope.TargetProcess, fixture.Selected, domain,
                    Range(span.Start + 5, span.Start + 40), GpuReplayResidencyKind.Paging, GpuReplayResidencyState.ObservedCompleted)]);
        }).ToArray();
        return GpuReplayEvidenceGate.Evaluate(request, windows);
    }

    private static FramePacingEvidence AnalyzeCadence(AntiStutterLabMode mode, LabFixture fixture,
        GpuReplayEvidenceResult gpu, CancellationToken ct)
    {
        var clock = new FramePacingClock(1, 1_000);
        FramePacingRange Range(long start, long end) => new(clock, start, end);
        var quality = new FramePacingCaptureQuality(true, true, 0, 0, 0,
            new(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0));
        var capture = Range(0, 6_000);
        FramePacingSegment[] segments = mode switch
        {
            AntiStutterLabMode.MonitorAll => [],
            // These activity intervals are actual declared parameters of the synthetic fixture,
            // not inferred from whether Present calls arrived.
            AntiStutterLabMode.Application => [new(fixture.Selected, Range(0, 2_500), FramePacingActivity.ActiveFocused),
                new(fixture.Selected, Range(2_500, 3_500), FramePacingActivity.Inactive),
                new(fixture.Selected, Range(3_500, 6_000), FramePacingActivity.ActiveFocused)],
            _ => [new(fixture.Selected, capture, FramePacingActivity.ActiveFocused)],
        };
        var observations = fixture.Observations.Select(o => new FramePacingObservation(o.Stream, clock, o.Tick, o.Sequence)).ToArray();
        FramePacingContextEvidence[]? context = gpu.Conclusion == GpuReplayConclusion.RepeatedAlignedReplayEvidence
            ? fixture.LongIntervals.Select((span, i) => new FramePacingContextEvidence((ulong)i + 1,
                FramePacingContextKind.GpuResidency, FramePacingContextScope.ExactTarget, fixture.Selected,
                Range(span.Start + 5, span.Start + 40), FramePacingQualification.QualifiedByIndependentSource, quality)).ToArray()
            : null;
        var policy = new FramePacingPolicy(FramePacingLongRule.StrictAbove33Ms, MaxObservations: 500);
        var selected = mode == AntiStutterLabMode.MonitorAll ? (ReplayStreamIdentity?)null : fixture.Selected;
        var ingress = new FramePacingIngress(FramePacingOrigin.OfflineReplay, fixture.Replay.Mode, selected, capture, policy);
        // All metadata in this path is fixture-declared, never an actual provider/clock/lifetime receipt.
        // Monitor-All is a count-only Replay result and is never admitted to a target frame stream.
        foreach (var segment in segments)
        {
            ct.ThrowIfCancellationRequested();
            _ = ingress.TryRecordActivity(segment, ct);
        }
        foreach (var observation in observations)
        {
            ct.ThrowIfCancellationRequested();
            _ = ingress.TryRecord(observation, ct);
        }
        var frozen = ingress.Close(new(quality, LogBuffersLost: 0, FinalProcessIdentity: selected?.Process,
            ActivitySourceConfirmed: selected is not null), ct);
        ct.ThrowIfCancellationRequested();
        FramePacingEvidence result;
        if (mode == AntiStutterLabMode.MonitorAll)
        {
            if (frozen.LocalContract is not null || frozen.RetainedObservations != 0)
                throw new InvalidOperationException("Monitor-All fixture must not admit a target stream.");
            result = FramePacingAnalyzer.Analyze(new(FramePacingOrigin.OfflineReplay, fixture.Replay.Mode,
                null, capture, quality, policy, null, null), ct);
        }
        else
        {
            // Fixed demo data must remain complete or refuse to publish the synthetic result. The
            // independently declared GPU context is still evaluated by the analyzer, not by custody.
            if (frozen.State != FramePacingIngressState.FrozenCandidate || frozen.LocalContract is not { } frozenInput)
                throw new InvalidOperationException("The built-in normalized fixture is incomplete.");
            result = FramePacingAnalyzer.Analyze(frozenInput with { Context = context }, ct);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static AntiStutterLabResult Describe(AntiStutterLabMode mode, LabFixture fixture, CancellationToken ct)
    {
        var replay = fixture.Replay;
        var gpu = CorrelateGpu(mode, fixture);
        var cadence = AnalyzeCadence(mode, fixture, gpu, ct);
        string title = mode switch
        {
            AntiStutterLabMode.Game => "Пример: игра",
            AntiStutterLabMode.Application => "Пример: приложение",
            _ => "Пример: весь ПК",
        };
        var prefix = "Синтетические данные Opti. Это не измерение вашего ПК. ";
        string summary = replay.Target is not null
            ? prefix + $"Доступно наблюдений: {replay.Observations}; пригодных интервалов между вызовами Present: {cadence.EligibleIntervals}. "
                + (replay.Status == ReplayStatus.CompleteReplay ? "Проверки структуры примера пройдены." : "Часть контекста не подтверждена или исключена.")
            : prefix + $"Наблюдений в примере: {replay.Observations}. Целевой процесс и его кадровые интервалы не определяются.";
        int? intervals = mode != AntiStutterLabMode.MonitorAll && cadence.EligibleIntervals > 0 ? cadence.EligibleIntervals : null;
        int? episodes = cadence.ObservedEpisodeCount;
        if (episodes is { } count) summary += $" Длинных эпизодов в доступных интервалах (>33 мс, условный порог): {count}.";
        int? aligned = mode != AntiStutterLabMode.Game ? null : gpu.IndependentlyAlignedWindows;
        if (gpu.Conclusion == GpuReplayConclusion.RepeatedAlignedReplayEvidence)
            summary += $" В вымышленном сценарии повторно совпали интервалы задержки и сигналы памяти ({aligned} окна). Причина реальных фризов не доказана.";
        string recommendation = mode switch
        {
            AntiStutterLabMode.MonitorAll => "Следующий шаг: выбрать конкретную цель для проверки. Общего FPS компьютера нет.",
            AntiStutterLabMode.Application => "Следующий шаг: проверить активность цели и отделить простой от рывков.",
            _ => "Следующий шаг: проверить целевой адаптер и память в одной сцене после приёмки нативного захвата; не применять изменения по этому примеру.",
        };
        return new(mode, replay.Observations, intervals, aligned, episodes, title, summary, recommendation);
    }
}
