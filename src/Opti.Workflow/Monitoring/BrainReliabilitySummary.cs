namespace Opti.Workflow.Monitoring;

public enum BrainReliabilityCoverage { NotRecorded, Invalid, Partial, CompleteRetained }

/// <summary>Retained records in the overall interval and BEFORE the exact final window. Counted
/// records are not unique failures, causal evidence or events during the final window.</summary>
public sealed record BrainEarlierReliabilityCount(ReliabilitySource Source, int EventId, ReliabilityQueryState State,
    int EarlierRecords, int FinalWindowRecords, int OverallRecords);

public sealed class BrainReliabilitySummary
{
    private readonly BrainObservationResult? _observation;
    private readonly ReliabilityResult? _final;

    private BrainReliabilitySummary(BrainReliabilityCoverage coverage, DateTimeOffset? start, DateTimeOffset? lastStart,
        DateTimeOffset? end, int? completeSources, IReadOnlyList<BrainEarlierReliabilityCount>? earlier,
        BrainObservationResult? observation = null, ReliabilityResult? final = null)
    {
        (Coverage, OverallStartedUtc, LastWindowStartedUtc, EndedUtc, CompleteSources, Earlier) =
            (coverage, start, lastStart, end, completeSources, earlier);
        (_observation, _final) = (observation, final);
    }

    internal bool MatchesSource(BrainObservationResult observation, ReliabilityResult? final) =>
        ReferenceEquals(_observation, observation) && ReferenceEquals(_final, final);

    public BrainReliabilityCoverage Coverage { get; }
    public DateTimeOffset? OverallStartedUtc { get; }
    public DateTimeOffset? LastWindowStartedUtc { get; }
    public DateTimeOffset? EndedUtc { get; }
    public int? CompleteSources { get; }
    public IReadOnlyList<BrainEarlierReliabilityCount>? Earlier { get; }
    public bool HasEarlierStabilityCue => Earlier?.Any(r => r.Source is ReliabilitySource.Hardware or
        ReliabilitySource.Disk or ReliabilitySource.StorageController or ReliabilitySource.FileSystem) == true;

    public static BrainReliabilitySummary Project(BrainObservationResult observation, BrainReliabilityResult? paired, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(observation);
        BrainReliabilitySummary Empty(BrainReliabilityCoverage state) => new(state, null, null, null, null, null);
        if (observation.CompletedWindows < 2 || paired is null) return Empty(BrainReliabilityCoverage.NotRecorded);
        if (observation.CompletedWindows > 12 || !observation.ExtensionApproved ||
            observation.OverallStartedUtc is not DateTimeOffset start || observation.OverallEndedUtc is not DateTimeOffset end ||
            observation.LastWindow is not { Cancelled: false, Duration: MonitoringDuration.Minutes5 } last ||
            end != last.EndedUtc || start >= last.StartedUtc || last.StartedUtc >= end ||
            end - start > TimeSpan.FromMinutes(60).Add(TimeSpan.FromSeconds(5)) ||
            end - start < TimeSpan.FromMinutes(observation.CompletedWindows * 5).Subtract(TimeSpan.FromSeconds(5)) ||
            last.Elapsed < TimeSpan.FromMinutes(5) || last.Elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5)) ||
            paired.Overall is not { } overall)
            return Empty(BrainReliabilityCoverage.Invalid);
        var lastWindow = DiagnosticDecisionEngine.ValidatedDetails(last, null, now);
        if (!lastWindow.LedgerValid || !lastWindow.ClockAligned) return Empty(BrainReliabilityCoverage.Invalid);

        var final = DiagnosticDecisionEngine.ValidatedReliabilityScope(paired.LastWindow, last.StartedUtc, end, now);
        var whole = DiagnosticDecisionEngine.ValidatedReliabilityScope(overall, start, end, now);
        if (!final.Aligned || !whole.Aligned || final.Sources.Count != paired.LastWindow.Sources.Count ||
            whole.Sources.Count != overall.Sources.Count || !final.Sources.Keys.ToHashSet().SetEquals(whole.Sources.Keys))
            return Empty(BrainReliabilityCoverage.Invalid);

        var earlier = new List<BrainEarlierReliabilityCount>();
        foreach (var (source, row) in final.Sources.OrderBy(pair => pair.Key))
        {
            var all = whole.Sources[source];
            if (row.State != all.State || row.Events.Count != all.Events.Count) return Empty(BrainReliabilityCoverage.Invalid);
            var events = all.Events.ToDictionary(e => e.EventId);
            foreach (var e in row.Events)
            {
                if (!events.TryGetValue(e.EventId, out var aggregate) || e.Count7d != aggregate.Count7d ||
                    e.Count24h != aggregate.Count24h || e.LatestUtc != aggregate.LatestUtc ||
                    e.CountDuring > aggregate.CountDuring)
                    return Empty(BrainReliabilityCoverage.Invalid);
                var beforeFinal = aggregate.CountDuring - e.CountDuring;
                if (beforeFinal > 0) earlier.Add(new(source, e.EventId, row.State, beforeFinal, e.CountDuring, aggregate.CountDuring));
            }
        }

        int complete = final.Sources.Values.Count(r => r.State == ReliabilityQueryState.CompleteRetained);
        var state = complete == Enum.GetValues<ReliabilitySource>().Length
            ? BrainReliabilityCoverage.CompleteRetained : BrainReliabilityCoverage.Partial;
        return new(state, start.ToUniversalTime(), last.StartedUtc.ToUniversalTime(), end.ToUniversalTime(), complete,
            Array.AsReadOnly(earlier.ToArray()), observation, paired.LastWindow);
    }

    public IEnumerable<string> DetailLines()
    {
        if (Coverage == BrainReliabilityCoverage.NotRecorded)
        {
            yield return "Отдельное подтверждение всего интервала недоступно; сведения о последнем окне, если получены, приведены отдельно.";
            yield break;
        }
        if (Coverage == BrainReliabilityCoverage.Invalid)
        {
            yield return "Раздельная сводка событий всего интервала и последнего окна не подтверждена. Не используем её для выбора исправлений.";
            yield break;
        }
        yield return $"События всего интервала завершённых окон: {OverallStartedUtc:dd.MM HH:mm:ss}—{EndedUtc:dd.MM HH:mm:ss} UTC, включая промежутки между окнами.";
        yield return $"Начало последнего окна: {LastWindowStartedUtc:dd.MM HH:mm:ss} UTC. Источники с чтением доступных записей: {CompleteSources} из {Enum.GetValues<ReliabilitySource>().Length}. Сохранность всего периода неизвестна.";
        if (HasEarlierStabilityCue)
            yield return "До последнего окна есть записи об оборудовании или накопителе. Сначала проверьте стабильность; причину проблемы эти записи не доказывают.";
        if (Earlier is { Count: 0 })
            yield return "В полученных записях не найдено подходящих событий до начала последнего окна внутри общего интервала; это не подтверждает отсутствие сбоев.";
        foreach (var row in Earlier ?? [])
        {
            string label = row.Source switch
            {
                ReliabilitySource.Hardware => "WHEA", ReliabilitySource.Disk => "диск",
                ReliabilitySource.StorageController => "контроллер накопителя", ReliabilitySource.FileSystem => "файловая система",
                ReliabilitySource.Display => "дисплей", ReliabilitySource.KernelPower => "питание / запуск",
                ReliabilitySource.UnexpectedShutdown => "неожиданное завершение", ReliabilitySource.AppCrash => "сбои приложений",
                ReliabilitySource.AppHang => "зависания", ReliabilitySource.WindowsErrorReporting => "отчёты об ошибках",
                ReliabilitySource.DnsClient => "DNS Client",
                _ => "исчерпание ресурсов",
            };
            yield return $"{label}, код {row.EventId}: до последнего окна {row.EarlierRecords}, в последнем {row.FinalWindowRecords}, во всём интервале {row.OverallRecords}." +
                (row.State == ReliabilityQueryState.CompleteRetained ? "" : " Источник прочитан неполностью.");
        }
        yield return "Это совпадение по времени, не доказательство причины. Записи разных источников могут относиться к одному событию.";
    }
}
