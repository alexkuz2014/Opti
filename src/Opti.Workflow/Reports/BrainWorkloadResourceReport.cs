using System.Globalization;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Immutable, fixed-category, separately timed follow-up receipt. Validated/copy-only;
/// raw process identity, per-process records, arbitrary names and action authority never enter reports.</summary>
public sealed class BrainWorkloadResourceReport
{
    public enum Quality { CompleteInitialCohort, Partial, Unavailable, Busy, Cancelled, ClockUncertain, BudgetExceeded, Rejected }
    public enum ObservationScope { PostWindow, FollowingCoveredPressurePolls }
    public sealed record PairCount(WorkloadPairOutcome Outcome, int Count);
    public sealed record CpuMetric(int Covered, double? CapacityPercent, bool InconsistentAggregate);
    public sealed record IoMetric(int Covered, long? TransferBytes);
    public sealed record MemoryMetric(int Covered, long? FirstBytes, long? LastBytes);
    public sealed record Group(WorkloadResourceClass Class, int InitialCandidates, int PairedProcesses, IReadOnlyList<PairCount> Outcomes,
        double? MinimumPairedMilliseconds, double? MaximumPairedMilliseconds, CpuMetric Cpu,
        IoMetric ReadIo, IoMetric WriteIo, IoMetric OtherIo, MemoryMetric PrivateResident, MemoryMetric PrivateCommit);

    private const int MaximumSnapshotEntries = 4096, MaximumPairs = 128;
    private const long MaximumBytesPerPair = 16L * 1024 * 1024 * 1024 * 1024;
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private readonly MonitoringResult _exactFinal;
    private BrainWorkloadResourceReport(MonitoringResult final, Quality state, DateTimeOffset? start, DateTimeOffset? end, double? elapsed,
        bool? enumerationComplete, bool? limitReached, int? logicalProcessorCount, IReadOnlyList<Group>? groups,
        ObservationScope scope = ObservationScope.PostWindow, BrainPressureTrigger? pressureTrigger = null)
    {
        _exactFinal = final;
        (Scope, PressureTrigger) = (scope, pressureTrigger);
        (State, StartedUtc, EndedUtc, ElapsedMilliseconds, EnumerationComplete, LimitReached, LogicalProcessorCount, Groups) =
            (state, start, end, elapsed, enumerationComplete, limitReached, logicalProcessorCount, groups);
    }
    public Quality State { get; }
    public ObservationScope Scope { get; }
    public BrainPressureTrigger? PressureTrigger { get; }
    public DateTimeOffset? StartedUtc { get; }
    public DateTimeOffset? EndedUtc { get; }
    public double? ElapsedMilliseconds { get; }
    public bool? EnumerationComplete { get; }
    public bool? LimitReached { get; }
    public int? LogicalProcessorCount { get; }
    public IReadOnlyList<Group>? Groups { get; }
    internal bool Matches(MonitoringResult final) => ReferenceEquals(_exactFinal, final);

    public static BrainWorkloadResourceReport Capture(WorkloadResourceEvidence? source, MonitoringResult exactFinal,
        DateTimeOffset requestedUtc, DateTimeOffset completedUtc, bool timedOut = false, bool clockUncertain = false) =>
        CaptureCore(source, exactFinal, requestedUtc, completedUtc, timedOut, clockUncertain,
            ObservationScope.PostWindow, null, exactFinal.EndedUtc);

    internal static BrainWorkloadResourceReport? CapturePressure(BrainObservationResult run, MonitoringResult final, DateTimeOffset now)
    {
        if (run.PressureCapture is not { AttemptConsumed: true } p || !ReferenceEquals(run.LastWindow, final) ||
            p.State == BrainPressureCaptureState.ContextCancelled) return null;
        BrainWorkloadResourceReport Empty(Quality q, BrainPressureTrigger? t = null) =>
            new(final, q, null, null, null, null, null, null, null, ObservationScope.FollowingCoveredPressurePolls, t);
        if (p.Trigger is not { } trigger || p.SourceWindow is not { } sourceWindow ||
            !ValidateTrigger(trigger, sourceWindow, run, now)) return Empty(Quality.Rejected);
        if (p.State is not (BrainPressureCaptureState.Accepted or BrainPressureCaptureState.Unavailable) || p.Evidence is null ||
            p.RequestedUtc is not DateTimeOffset requested || p.CompletedUtc is not DateTimeOffset completed)
            return Empty(p.State == BrainPressureCaptureState.LateDiscarded ? Quality.BudgetExceeded : Quality.Unavailable, trigger);
        return CaptureCore(p.Evidence, final, requested, completed, false, false,
            ObservationScope.FollowingCoveredPressurePolls, trigger, trigger.TriggeredAtUtc);
    }

    private static bool ValidateTrigger(BrainPressureTrigger t, MonitoringResult w, BrainObservationResult run, DateTimeOffset now)
    {
        if (w.Cancelled || w.Duration != MonitoringDuration.Minutes5 || w.StartedUtc != t.WindowStartedUtc ||
            w.EndedUtc != t.WindowEndedUtc || w.Elapsed < TimeSpan.FromMinutes(5) || w.Elapsed > TimeSpan.FromSeconds(305) ||
            run.OverallStartedUtc is not DateTimeOffset start || run.OverallEndedUtc is not DateTimeOffset end ||
            w.StartedUtc < start || w.EndedUtc > end || w.EndedUtc > now ||
            t.FirstSlot is < 0 or > 57 || t.TriggerSlot != t.FirstSlot + 2 || t.CoveredPolls != 3 ||
            t.CpuPressurePolls is < 0 or > 3 || t.MemoryPressurePolls is < 0 or > 3 ||
            t.PressureAndPageInputPolls < 0 || t.PressureAndPageInputPolls > t.MemoryPressurePolls ||
            t.TriggeredAtUtc < w.StartedUtc + TimeSpan.FromSeconds(t.TriggerSlot * 5 - 1) ||
            t.TriggeredAtUtc > w.StartedUtc + TimeSpan.FromSeconds((t.TriggerSlot + 1) * 5 + 1) ||
            !Finite(t.CpuPercent, 0, 100) || !Finite(t.RamUsedPercent, 0, 100) || !Finite(t.CommitUsedPercent, 0, 100) ||
            !Finite(t.PagesInputPerSecond, 0, 1e15) || t.AvailableMemoryMiB is double mib && !Finite(mib, 0, 1_000_000_000) ||
            !(t.CpuPressurePolls >= 2 && t.CpuPercent >= 85 || t.MemoryPressurePolls >= 2 &&
                MemoryReadEvidence.Pressure(t.RamUsedPercent, t.CommitUsedPercent))) return false;
        var d = DiagnosticDecisionEngine.ValidatedDetails(w, null, now);
        if (!d.LedgerValid || !d.ClockAligned) return false;
        bool Backed(MonitoringMetric m, double value) => d.Metrics.SingleOrDefault(r => r.Metric == m) is { } row &&
            row.ValidSamples >= 3 && row.Minimum is double minimum && row.Maximum is double maximum && value >= minimum && value <= maximum;
        return Backed(MonitoringMetric.CpuPercent, t.CpuPercent) && Backed(MonitoringMetric.MemoryUsedPercent, t.RamUsedPercent) &&
            Backed(MonitoringMetric.CommitUsedPercent, t.CommitUsedPercent) && Backed(MonitoringMetric.MemoryPagesInputPerSecond, t.PagesInputPerSecond) &&
            (t.AvailableMemoryMiB is not double available || d.Metrics.Any(r => r.Metric == MonitoringMetric.MemoryAvailableMiB &&
                r.ValidSamples > 0 && r.Minimum <= available && r.Maximum >= available));
    }

    private static BrainWorkloadResourceReport CaptureCore(WorkloadResourceEvidence? source, MonitoringResult exactFinal,
        DateTimeOffset requestedUtc, DateTimeOffset completedUtc, bool timedOut, bool clockUncertain,
        ObservationScope scope, BrainPressureTrigger? pressureTrigger, DateTimeOffset earliest)
    {
        BrainWorkloadResourceReport Empty(Quality q) => new(exactFinal, q, null, null, null, null, null, null, null, scope, pressureTrigger);
        static bool SafeDate(DateTimeOffset t) => t.UtcDateTime.Year is >= 2000 and <= 2100;
        var maxLag = scope == ObservationScope.PostWindow ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(1);
        if (!SafeDate(requestedUtc) || !SafeDate(completedUtc) || !SafeDate(exactFinal.EndedUtc) ||
            exactFinal.Cancelled || exactFinal.Duration != MonitoringDuration.Minutes5 ||
            requestedUtc < earliest || completedUtc < requestedUtc || requestedUtc - earliest > maxLag ||
            (scope == ObservationScope.FollowingCoveredPressurePolls &&
                (pressureTrigger?.WindowEndedUtc is not DateTimeOffset windowEnd || completedUtc > windowEnd)))
            return Empty(Quality.Rejected);
        if (clockUncertain) return Empty(Quality.ClockUncertain);
        if (timedOut) return Empty(Quality.BudgetExceeded);
        if (completedUtc - requestedUtc > TimeSpan.FromSeconds(9)) return Empty(Quality.Rejected);
        if (source is null) return Empty(Quality.Unavailable);
        if (source.State is not (WorkloadResourceState.CompleteInitialCohort or WorkloadResourceState.Partial))
        {
            if (source.Groups is not { Count: 0 } || source.StartedUtc is not null || source.EndedUtc is not null ||
                source.ElapsedMilliseconds is not null || source.LogicalProcessorCount is not null)
                return Empty(Quality.Rejected);
            return Empty(source.State switch
            {
                WorkloadResourceState.Unavailable => Quality.Unavailable, WorkloadResourceState.Busy => Quality.Busy,
                WorkloadResourceState.Cancelled => Quality.Cancelled, WorkloadResourceState.ClockUncertain => Quality.ClockUncertain,
                WorkloadResourceState.BudgetExceeded => Quality.BudgetExceeded, _ => Quality.Rejected,
            });
        }
        if (source.StartedUtc is not DateTimeOffset start || source.EndedUtc is not DateTimeOffset end ||
            !SafeDate(start) || !SafeDate(end) || start < requestedUtc || end < start || end > completedUtc ||
            (scope == ObservationScope.FollowingCoveredPressurePolls && start - earliest > TimeSpan.FromSeconds(2)) ||
            source.ElapsedMilliseconds is not double elapsed || !Finite(elapsed, 0, 7000) ||
            Math.Abs((end - start).TotalMilliseconds - elapsed) > 1000 ||
            source.LogicalProcessorCount is < 1 or > 4096 || source.Groups is not { Count: 5 } rows)
            return Empty(Quality.Rejected);
        var groups = new List<Group>(5);
        var seenClasses = new HashSet<WorkloadResourceClass>();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row is null || !KnownClass(row.Class) || !seenClasses.Add(row.Class) ||
                row.InitialCandidates is < 0 or > MaximumSnapshotEntries || row.Outcomes is not { Count: 8 } outcomes)
                return Empty(Quality.Rejected);
            var pairCounts = new List<PairCount>(8);
            var seenOutcomes = new HashSet<WorkloadPairOutcome>();
            for (int j = 0; j < outcomes.Count; j++)
            {
                var o = outcomes[j];
                if (o is null || !KnownOutcome(o.Outcome) || !seenOutcomes.Add(o.Outcome) ||
                    o.Processes < 0 || o.Processes > row.InitialCandidates) return Empty(Quality.Rejected);
                pairCounts.Add(new(o.Outcome, o.Processes));
            }
            if (pairCounts.Sum(o => o.Count) != row.InitialCandidates) return Empty(Quality.Rejected);
            int paired = pairCounts.Single(o => o.Outcome == WorkloadPairOutcome.Paired).Count;
            if (paired > MaximumPairs ||
                (paired == 0 ? row.MinimumPairedMilliseconds is not null || row.MaximumPairedMilliseconds is not null :
                    row.MinimumPairedMilliseconds is not double lo || row.MaximumPairedMilliseconds is not double hi ||
                    !Finite(lo, 1500, 6000) || !Finite(hi, lo, Math.Min(6000, elapsed + 1))) ||
                row.Cpu is not { } cpu || !Covered(cpu.CoveredProcesses, paired) ||
                (cpu.CoveredProcesses == 0 ? cpu.CapacityPercent is not null :
                    cpu.CapacityPercent is not double percent || !Finite(percent, 0, 100) || cpu.InconsistentAggregate || source.LogicalProcessorCount is null) ||
                (cpu.InconsistentAggregate && (paired < 2 || cpu.CoveredProcesses != 0)) ||
                !ValidIo(row.ReadIo, paired) || !ValidIo(row.WriteIo, paired) || !ValidIo(row.OtherIo, paired) ||
                !ValidMemory(row.PrivateResident, paired) || !ValidMemory(row.PrivateCommit, paired))
                return Empty(Quality.Rejected);
            IoMetric Io(WorkloadResourceDelta d) => new(d.CoveredProcesses, d.TransferBytes);
            MemoryMetric Memory(WorkloadResourceMemory m) => new(m.CoveredProcesses, m.FirstBytes, m.LastBytes);
            groups.Add(new(row.Class, row.InitialCandidates, paired, Array.AsReadOnly(pairCounts.OrderBy(o => o.Outcome).ToArray()),
                row.MinimumPairedMilliseconds, row.MaximumPairedMilliseconds,
                new(cpu.CoveredProcesses, cpu.CapacityPercent, cpu.InconsistentAggregate),
                Io(row.ReadIo), Io(row.WriteIo), Io(row.OtherIo), Memory(row.PrivateResident), Memory(row.PrivateCommit)));
        }
        if (groups.Sum(g => g.InitialCandidates) > MaximumSnapshotEntries || groups.Sum(g => g.PairedProcesses) > MaximumPairs)
            return Empty(Quality.Rejected);
        if (source.State == WorkloadResourceState.CompleteInitialCohort &&
            (!source.EnumerationComplete || source.LimitReached || groups.Any(g => g.PairedProcesses != g.InitialCandidates ||
                g.Cpu.Covered != g.InitialCandidates || g.Cpu.InconsistentAggregate || g.ReadIo.Covered != g.InitialCandidates ||
                g.WriteIo.Covered != g.InitialCandidates || g.OtherIo.Covered != g.InitialCandidates ||
                g.PrivateResident.Covered != g.InitialCandidates || g.PrivateCommit.Covered != g.InitialCandidates)))
            return Empty(Quality.Rejected);
        return new(exactFinal, source.State == WorkloadResourceState.CompleteInitialCohort ? Quality.CompleteInitialCohort : Quality.Partial,
            start.ToUniversalTime(), end.ToUniversalTime(), Math.Round(elapsed, 3), source.EnumerationComplete,
            source.LimitReached, source.LogicalProcessorCount, Array.AsReadOnly(groups.OrderBy(g => g.Class).ToArray()), scope, pressureTrigger);
    }

    private static bool KnownClass(WorkloadResourceClass c) => c is WorkloadResourceClass.Chrome or WorkloadResourceClass.RustDesk
        or WorkloadResourceClass.Obs or WorkloadResourceClass.Steam or WorkloadResourceClass.Spotify;
    private static bool KnownOutcome(WorkloadPairOutcome o) => o is WorkloadPairOutcome.Paired or WorkloadPairOutcome.AccessDenied
        or WorkloadPairOutcome.Exited or WorkloadPairOutcome.LifetimeChangedOrNew or WorkloadPairOutcome.AmbiguousClass
        or WorkloadPairOutcome.Unavailable or WorkloadPairOutcome.LimitSkipped or WorkloadPairOutcome.TimingUncertain;
    private static bool Finite(double x, double lo, double hi) => double.IsFinite(x) && x >= lo && x <= hi;
    private static bool Covered(int count, int paired) => count >= 0 && count <= paired;
    private static bool Bytes(long? b, int covered) => covered == 0 ? b is null : b is >= 0 && b <= covered * MaximumBytesPerPair;
    private static bool ValidIo(WorkloadResourceDelta? d, int paired) =>
        d is not null && Covered(d.CoveredProcesses, paired) && Bytes(d.TransferBytes, d.CoveredProcesses);
    private static bool ValidMemory(WorkloadResourceMemory? m, int paired) =>
        m is not null && Covered(m.CoveredProcesses, paired) && Bytes(m.FirstBytes, m.CoveredProcesses) && Bytes(m.LastBytes, m.CoveredProcesses);

    public static bool NeedsFollowup(DiagnosticDecisionResult? decision) => decision is { StabilityStop: false } &&
        decision.NextSteps.Any(step => (step.Step is DiagnosticDecisionStep.CheckCpuAndBackground or DiagnosticDecisionStep.CheckMemoryAndCommit
            or DiagnosticDecisionStep.CheckActiveStorageIo or DiagnosticDecisionStep.CompareBrowserMemory) &&
            step.Evidence.Any(e => (e.Source is DiagnosticEvidenceSource.PassiveMonitoring or DiagnosticEvidenceSource.JointPollingReceipt) &&
                (e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or DiagnosticEvidenceStrength.CoObservedWithinPolls or DiagnosticEvidenceStrength.RepeatedIndependentWindows)));

    private static string Label(WorkloadResourceClass c) => c switch
    {
        WorkloadResourceClass.Chrome => "Chrome", WorkloadResourceClass.RustDesk => "RustDesk",
        WorkloadResourceClass.Obs => "OBS", WorkloadResourceClass.Steam => "Steam", _ => "Spotify",
    };
    private static string FormatBytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? (bytes / (1024d * 1024 * 1024)).ToString("0.##", Ru) + " ГиБ"
        : bytes >= 1024L * 1024 ? (bytes / (1024d * 1024)).ToString("0.##", Ru) + " МиБ"
        : bytes >= 1024 ? (bytes / 1024d).ToString("0.##", Ru) + " КиБ" : bytes.ToString(Ru) + " Б";
    private static string Coverage(int covered, int total) => $" ({covered} из {total})";
    private static string CpuText(Group g) => g.Cpu.CapacityPercent is double p
        ? "CPU ≈ " + (p is > 0 and < 0.01 ? "<0,01" : p.ToString("0.##", Ru)) + " % логического времени" + Coverage(g.Cpu.Covered, g.InitialCandidates)
        : g.Cpu.InconsistentAggregate ? "CPU: оценки не согласуются" : "CPU: нет подтверждённого значения";
    private static string IoText(string label, IoMetric m, int n) => label + ": " +
        (m.TransferBytes is long b ? FormatBytes(b) + Coverage(m.Covered, n) : "нет данных");
    private static string MemoryText(string label, MemoryMetric m, int n, bool paired) => label + ": " +
        (m.LastBytes is long last ? (paired ? FormatBytes(m.FirstBytes!.Value) + " → " : "") + FormatBytes(last) + Coverage(m.Covered, n) : "нет данных");
    private static string OutcomeText(PairCount o) => o.Outcome switch
    {
        WorkloadPairOutcome.AccessDenied => "доступ отказан", WorkloadPairOutcome.Exited => "завершились",
        WorkloadPairOutcome.LifetimeChangedOrNew => "смена или новый срок жизни", WorkloadPairOutcome.AmbiguousClass => "неоднозначное имя",
        WorkloadPairOutcome.LimitSkipped => "пропущены по лимиту", WorkloadPairOutcome.TimingUncertain => "время не подтверждено",
        _ => "недоступны",
    };

    public IEnumerable<string> DetailLines()
    {
        if (Scope == ObservationScope.FollowingCoveredPressurePolls)
        {
            if (PressureTrigger is { } t)
            {
                yield return $"Отдельный замер после повторных покрытых системных опросов в ходе окна: {t.TriggeredAtUtc:dd.MM.yyyy HH:mm:ss.fff} UTC; опросы {t.FirstSlot + 1}–{t.TriggerSlot + 1}, CPU выше порога {t.CpuPressurePolls}/{t.CoveredPolls}, RAM/commit выше порога {t.MemoryPressurePolls}/{t.CoveredPolls}, давление и ввод страниц {t.PressureAndPageInputPolls}/{t.CoveredPolls}.";
                yield return $"Последний системный опрос: CPU {t.CpuPercent:0.#} %, RAM {t.RamUsedPercent:0.#} %, commit {t.CommitUsedPercent:0.#} %, ввод страниц {t.PagesInputPerSecond:0.##}/с." +
                    (t.AvailableMemoryMiB is double free ? $" Доступно {free:0.#} МиБ." : "");
                yield return "Показания приложений получены отдельно после этой точки, не в самом системном опросе и не обязательно в момент максимума нагрузки. Причина рывка не установлена.";
            }
            else yield return "Попытка замера ресурсов в ходе наблюдения не подтверждена; повтор после окна не выполнялся.";
        }
        if (Groups is null)
        {
            yield return State switch
            {
                Quality.Busy => "Отдельный замер ресурсов приложений уже занят; повтор не запущен.",
                Quality.Cancelled => "Отдельный замер ресурсов приложений остановлен; числовых результатов нет.",
                Quality.ClockUncertain => "Время отдельного замера ресурсов приложений не подтверждено.",
                Quality.BudgetExceeded => "Время отдельного замера ресурсов приложений истекло; повтор не запущен.",
                Quality.Rejected => "Полученная сводка ресурсов приложений не подтверждена.",
                _ => "Отдельный замер ресурсов приложений недоступен.",
            };
            yield break;
        }
        string label = Scope == ObservationScope.PostWindow ? "Отдельный замер после системного окна" : "Интервал отдельного замера ресурсов после триггера";
        yield return $"{label}: {StartedUtc:dd.MM.yyyy HH:mm:ss.fff}—{EndedUtc:HH:mm:ss.fff} UTC; {ElapsedMilliseconds!.Value / 1000:0.###} с.";
        yield return State == Quality.CompleteInitialCohort
            ? "Покрытие полное только для первоначально найденных групп процессов."
            : "Покрытие неполное; недоступные и пропущенные процессы не заменены нулями.";
        if (LimitReached == true) yield return "Достигнут лимит наблюдения.";
        foreach (var g in Groups)
        {
            if (g.InitialCandidates == 0)
            {
                yield return Label(g.Class) + (EnumerationComplete == true ? ": не встретилось в первоначальном списке; не измерено." : ": в доступной части списка не встречено; наличие неизвестно.");
                continue;
            }
            yield return $"{Label(g.Class)}: первоначальных кандидатов {g.InitialCandidates}, подтверждённых пар {g.PairedProcesses}. " +
                string.Join("; ", CpuText(g), IoText("I/O чтение", g.ReadIo, g.InitialCandidates), IoText("I/O запись", g.WriteIo, g.InitialCandidates),
                    IoText("I/O прочее", g.OtherIo, g.InitialCandidates), MemoryText("частная резидентная RAM", g.PrivateResident, g.InitialCandidates, true),
                    MemoryText("private commit", g.PrivateCommit, g.InitialCandidates, true)) + ".";
            var failures = g.Outcomes.Where(o => o.Outcome != WorkloadPairOutcome.Paired && o.Count > 0).Select(o => OutcomeText(o) + " " + o.Count).ToArray();
            if (failures.Length > 0) yield return "Пары не подтверждены: " + string.Join("; ", failures) + ".";
        }
        yield return "Это совпадения известных имён и отдельные пары счётчиков, не доказанная активность приложения или причина рывка. CPU приблизительный; I/O не разделяет диск и сеть; RAM и commit не складываются. Opti не меняла активные приложения.";
    }

    public PracticalResolutionCard? CompactCard(DiagnosticDecisionResult? decision)
    {
        bool pressure = Scope == ObservationScope.FollowingCoveredPressurePolls && PressureTrigger is not null;
        if (Groups is null || decision?.StabilityStop == true || !pressure && !NeedsFollowup(decision)) return null;
        bool Step(DiagnosticDecisionStep s) => decision?.NextSteps.Any(x => x.Step == s) == true;
        bool memory = pressure ? PressureTrigger!.MemoryPressurePolls >= 2 : Step(DiagnosticDecisionStep.CheckMemoryAndCommit) || Step(DiagnosticDecisionStep.CompareBrowserMemory);
        bool cpu = pressure ? PressureTrigger!.CpuPressurePolls >= 2 : Step(DiagnosticDecisionStep.CheckCpuAndBackground);
        bool io = pressure ? PressureTrigger!.PressureAndPageInputPolls > 0 : Step(DiagnosticDecisionStep.CheckActiveStorageIo);
        Group? Pick(Func<Group,bool> has, WorkloadResourceClass preferred) =>
            Groups.FirstOrDefault(g => g.Class == preferred && has(g)) ?? Groups.FirstOrDefault(has);
        var g = (memory ? Pick(g => g.PrivateResident.Covered > 0 || g.PrivateCommit.Covered > 0, WorkloadResourceClass.Chrome) : null)
            ?? (cpu ? Pick(g => g.Cpu.Covered > 0, WorkloadResourceClass.Obs) : null)
            ?? (io ? Pick(g => g.ReadIo.Covered > 0 || g.WriteIo.Covered > 0, WorkloadResourceClass.Steam) : null);
        if (g is null) return null;
        string facts = memory && (g.PrivateResident.Covered > 0 || g.PrivateCommit.Covered > 0)
            ? MemoryText("частная RAM", g.PrivateResident, g.InitialCandidates, false) + "; " + MemoryText("commit", g.PrivateCommit, g.InitialCandidates, false)
            : cpu && g.Cpu.Covered > 0 ? CpuText(g)
            : IoText("I/O чтение", g.ReadIo, g.InitialCandidates) + "; " + IoText("I/O запись", g.WriteIo, g.InitialCandidates);
        string context = pressure ? "После повторных высоких системных показаний (не тот же опрос)" : "После системного окна";
        return new("Ресурсы приложений: отдельный замер", $"{Label(g.Class)}: {facts}. {context}, {EndedUtc:HH:mm:ss} UTC.",
            "Посмотрите подробности по пяти группам процессов. Повторите тот же участок с рабочими приложениями.",
            "Сравнивайте те же показатели и покрытие. Это отдельное наблюдение, не измерение кадров игры.",
            "Совпадение имени не устанавливает причину рывка; Opti не закрывает приложения, не меняет приоритеты или настройки.");
    }
}
