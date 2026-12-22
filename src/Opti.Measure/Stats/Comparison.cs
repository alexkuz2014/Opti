namespace Opti.Measure.Stats;

public enum Verdict { Better, NoChange, Worse, Insufficient }

public sealed record ConfidenceInterval(double Low, double High)
{
    public bool Overlaps(ConfidenceInterval o) => Low <= o.High && o.Low <= High;
}

public sealed class MetricComparison
{
    public required MetricDef Metric { get; init; }
    public required double Before { get; init; }
    public required double After { get; init; }
    public required ConfidenceInterval BeforeCi { get; init; }
    public required ConfidenceInterval AfterCi { get; init; }
    public required double[] BeforeRuns { get; init; }
    public required double[] AfterRuns { get; init; }
    /// <summary>Разброс между прогонами (максимум размахов «до» и «после»).</summary>
    public required double RunSpread { get; init; }
    public required Verdict Verdict { get; init; }

    /// <summary>Относительное изменение не определено при нулевой базе, даже если оба значения нулевые.</summary>
    public double DeltaPercent => Before == 0 || !double.IsFinite(Before) || !double.IsFinite(After)
        ? double.NaN : (After - Before) / Before * 100.0;

    public string Format()
    {
        string v = Verdict switch
        {
            Verdict.Better => "лучше, достоверно",
            Verdict.Worse => "хуже, достоверно",
            Verdict.NoChange => "в пределах шума",
            _ => "мало данных",
        };
        static string Value(double x) => double.IsFinite(x) ? x.ToString("0.#") : "—";
        string delta = double.IsFinite(DeltaPercent) ? $"{DeltaPercent:+0.#;-0.#;0} %, " : "";
        return $"{Metric.Name}: {Value(Before)} → {Value(After)} {Metric.Unit} ({delta}{v})";
    }
}

public sealed class ComparisonResult
{
    public List<MetricComparison> Metrics { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool Reliable { get; set; }

    internal static bool IsKey(MetricId id) => id is MetricId.AvgFps or MetricId.Low1Fps or MetricId.FrameTimeP99;

    /// <summary>Общий вердикт: хуже, если хоть одна ключевая метрика достоверно хуже; лучше — если есть улучшение и нет ухудшений.</summary>
    public Verdict Overall
    {
        get
        {
            if (!Reliable) return Verdict.Insufficient;
            var key = Metrics.Where(m => IsKey(m.Metric.Id)).ToList();
            if (key.Count == 0 || key.Any(m => m.Verdict == Verdict.Insufficient)) return Verdict.Insufficient;
            if (key.Any(m => m.Verdict == Verdict.Worse)) return Verdict.Worse;
            if (key.Any(m => m.Verdict == Verdict.Better)) return Verdict.Better;
            return Verdict.NoChange;
        }
    }
}

/// <summary>
/// Честное сравнение «до / после»:
///  • среднее по прогонам и разброс между ними;
///  • 95 % доверительный интервал блочным бутстрепом (блоки ≈ 1 с, чтобы учесть автокорреляцию кадров);
///  • «лучше/хуже» только для сопоставимых серий из двух и более надёжных прогонов каждая,
///    если интервалы не пересекаются И разница больше разброса между прогонами.
///    Для ключевых метрик направление такого изменения не должно противоречить интервалам.
/// </summary>
public sealed class Comparer
{
    public int BootstrapIterations { get; init; } = 1000;
    public double BlockMs { get; init; } = 1000;
    public int Seed { get; init; } = 12345;

    public ComparisonResult Compare(IReadOnlyList<MeasurementRun> before, IReadOnlyList<MeasurementRun> after) =>
        Compare(before, after, null);

    /// <summary>Если изменение не вступило в силу, данные остаются видны, но не доказывают его эффект.</summary>
    public ComparisonResult Compare(IReadOnlyList<MeasurementRun> before, IReadOnlyList<MeasurementRun> after,
        string? validationWarning)
    {
        var result = new ComparisonResult();
        if (!string.IsNullOrWhiteSpace(validationWarning)) result.Warnings.Add(validationWarning);
        result.Warnings.AddRange(CheckConditions(before, after));

        var b = SelectRuns(before, "до", result.Warnings);
        var a = SelectRuns(after, "после", result.Warnings);
        var bPerRun = b.Select(r => Metrics.ComputeAll(r.FrameTimesMs)).ToList();
        var aPerRun = a.Select(r => Metrics.ComputeAll(r.FrameTimesMs)).ToList();
        var bCis = BootstrapAll(b);
        var aCis = BootstrapAll(a);
        if (b.Count != 0 && a.Count != 0 &&
            (bPerRun.Concat(aPerRun).Any(m => m.Values.Any(x => !double.IsFinite(x))) ||
             bCis.Values.Concat(aCis.Values).Any(ci => !double.IsFinite(ci.Low) || !double.IsFinite(ci.High))))
            result.Warnings.Add("Не удалось вычислить метрики или доверительные интервалы.");

        var estimates = Metrics.All.Select(def =>
        {
            var bRuns = bPerRun.Select(m => m[def.Id]).ToArray();
            var aRuns = aPerRun.Select(m => m[def.Id]).ToArray();
            double bMean = bRuns.DefaultIfEmpty(double.NaN).Average(), aMean = aRuns.DefaultIfEmpty(double.NaN).Average();
            double spread = Math.Max(Range(bRuns), Range(aRuns));
            return (def, bRuns, aRuns, bMean, aMean, spread);
        }).ToArray();

        // Среднее метрик отдельных прогонов и метрика по объединённым кадрам — разные оценки.
        // Например, редкие длинные кадры могут развернуть 1 % low. Такое расхождение по ключевой
        // метрике нельзя трактовать ни как доказанный эффект, ни как отсутствие эффекта.
        if (result.Warnings.Count == 0)
        {
            foreach (var (def, _, _, bMean, aMean, spread) in estimates)
            {
                if (!ComparisonResult.IsKey(def.Id) || Math.Abs(aMean - bMean) <= spread) continue;
                var bCi = bCis[def.Id];
                var aCi = aCis[def.Id];
                if (aMean > bMean && aCi.High < bCi.Low || aMean < bMean && bCi.High < aCi.Low)
                    result.Warnings.Add($"{def.Name}: средние по прогонам и интервалы по объединённым кадрам показывают противоположные изменения. Повторите проверку в одной и той же сцене.");
            }
        }
        result.Reliable = result.Warnings.Count == 0;

        foreach (var (def, bRuns, aRuns, bMean, aMean, spread) in estimates)
        {
            var bCi = bCis[def.Id];
            var aCi = aCis[def.Id];
            double diff = aMean - bMean;
            bool significant = !bCi.Overlaps(aCi) && Math.Abs(diff) > spread;
            bool improved = def.HigherIsBetter ? diff > 0 : diff < 0;
            var verdict = !result.Reliable ? Verdict.Insufficient
                : !significant ? Verdict.NoChange : improved ? Verdict.Better : Verdict.Worse;

            result.Metrics.Add(new MetricComparison
            {
                Metric = def, Before = bMean, After = aMean, BeforeCi = bCi, AfterCi = aCi,
                BeforeRuns = bRuns, AfterRuns = aRuns, RunSpread = spread, Verdict = verdict,
            });
        }
        return result;
    }

    /// <summary>Проверка одной серии до применения варианта B. Не требует второго замера или бутстрепа.</summary>
    public static IReadOnlyList<string> CheckSeries(IReadOnlyList<MeasurementRun> runs, string label)
    {
        var warnings = CheckConditions(runs, []).ToList();
        var selected = SelectRuns(runs, label, warnings);
        if (warnings.Count == 0 && selected.Any(r => Metrics.ComputeAll(r.FrameTimesMs).Values.Any(v => !double.IsFinite(v))))
            warnings.Add($"Для «{label}» не удалось вычислить метрики.");
        return warnings;
    }

    private static List<MeasurementRun> SelectRuns(IReadOnlyList<MeasurementRun> runs, string label, List<string> warnings)
    {
        var usable = new List<MeasurementRun>();
        var reliable = new List<MeasurementRun>();
        foreach (var r in runs)
        {
            if (r.IsReliable)
            {
                reliable.Add(r);
                continue;
            }
            if (r.FrameTimesMs.Any(x => !double.IsFinite(x) || x <= 0))
            {
                warnings.Add($"Прогон «{r.Label}» исключён: некорректные интервалы между кадрами.");
                continue;
            }
            if (r.FrameTimesMs.Count > 0) usable.Add(r);
            var reason = r.ThermalThrottled ? "был троттлинг" : r.Warnings.Count > 0 ? string.Join("; ", r.Warnings) : "слишком мало кадров";
            warnings.Add($"Прогон «{r.Label}» ненадёжен: {reason}.");
        }
        if (reliable.Count < 2)
            warnings.Add($"Для «{label}» меньше двух надёжных прогонов — разброс между прогонами не оценить.");
        // Если надёжных прогонов нет, показываем измеренные величины только для справки, без вердикта.
        return reliable.Count > 0 ? reliable : usable;
    }

    public static IEnumerable<string> CheckConditions(IReadOnlyList<MeasurementRun> before, IReadOnlyList<MeasurementRun> after)
    {
        var all = before.Concat(after).ToList();
        if (all.Count == 0) yield break;
        string? Diff(string name, Func<MeasurementRun, string?> sel, bool required = false)
        {
            var vals = all.Select(sel).Select(v => string.IsNullOrWhiteSpace(v) ? null : v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (vals.Count > 1)
                return $"Разные условия замера: {name} ({string.Join(" / ", vals.Select(v => v ?? "нет данных"))})";
            return required && vals[0] is null ? $"Не удалось проверить условия замера: {name}." : null;
        }
        // Одинаковая сумма интервалов возможна при разных заданиях: допуски захвата
        // пересекаются, а прогрев уже отброшен. У старых записей оба поля отсутствуют.
        string? Timing(string name, Func<MeasurementRun, double?> select, bool allowZero)
        {
            if (all.Any(r => select(r) is { } s && (!double.IsFinite(s) || s < 0 || !allowZero && s == 0)))
                return $"Некорректные условия замера: {name}.";
            return Diff(name, r => select(r) is { } s ? $"{s} с" : null);
        }
        // Совпадение произвольных меток не подтверждает способ записи. Если источник
        // не указывали во всей старой серии, сохраняем прежнее поведение.
        var sourceWarning = Diff("источник данных", r => r.Source);
        if (sourceWarning is null && all[0].Source?.Trim().ToUpperInvariant()
            is not (null or "" or "ETW" or "PRESENTMON" or "OPTI.BENCH"))
            sourceWarning = "Неизвестный источник данных. Для сравнения используйте ETW, PresentMon или Opti.Bench.";

        var checks = new[]
        {
            sourceWarning,
            Diff("процесс", r => r.Conditions.ProcessName, required: true),
            Diff("сценарий", r => r.Conditions.Scenario),
            Timing("заданная длительность прогона", r => r.Conditions.RequestedDurationSec, allowZero: false),
            Timing("прогрев", r => r.Conditions.WarmupSec, allowZero: true),
            Diff("разрешение", r => r.Conditions is { Width: { } w, Height: { } h } ? $"{w}×{h}" : null),
            Diff("экран", r => r.Conditions.DisplayDevice),
            Diff("частота экрана", r => r.Conditions.RefreshHz?.ToString()),
            Diff("схема питания", r => r.Conditions.PowerScheme),
            Diff("питание от сети в момент проверки", r => r.Conditions.OnAcPower switch { true => "есть", false => "нет", null => null }, required: true),
        };
        foreach (var c in checks) if (c is not null) yield return c;

        // Старые записи без обоих полей допустимы. Если во всех прогонах пропущено
        // только одно и то же поле, проверка различий выше не заметит неполной пары.
        if (all.Any(r => r.Conditions.RequestedDurationSec.HasValue != r.Conditions.WarmupSec.HasValue))
            yield return "Параметры замера записаны не полностью: заданная длительность и прогрев должны быть указаны вместе.";

        // Даже при одном задании запись могла закончиться раньше (например, закрыли окно теста).
        // Сверяем каждый прогон с тем же допуском ±10 %, что при захвате игры, в том числе после чтения JSON.
        foreach (var run in all)
        {
            if (run.Conditions.RequestedDurationSec is not { } planned || !double.IsFinite(planned) || planned <= 0
                || !run.IsReliable) continue; // для повреждённых записей уже будет указана причина
            var recorded = run.DurationSec;
            if (!double.IsFinite(recorded) || Math.Abs(recorded - planned) > planned * 0.10)
                yield return $"Прогон «{run.Label}»: длительность записи не соответствует заданной ({planned} с, допуск ±10 %).";
        }
        if (all.Any(r => r.Conditions.OnAcPower == false)) yield return "Хотя бы в одном прогоне отмечено отсутствие питания от сети в момент проверки. По отметке нельзя судить о наличии батареи, питании в остальное время и влиянии на кадры.";
    }

    public ConfidenceInterval BootstrapCi(MetricId id, IReadOnlyList<MeasurementRun> runs) => BootstrapAll(runs)[id];

    /// <summary>
    /// Блочный бутстреп по объединённым прогонам: блоки ≈ 1 с выбираются с возвращением, пока не наберётся
    /// исходное число кадров. Детерминирован (фиксированный seed). Возвращает 95 % интервал для каждой метрики.
    /// </summary>
    public Dictionary<MetricId, ConfidenceInterval> BootstrapAll(IReadOnlyList<MeasurementRun> runs)
    {
        var blocks = runs.SelectMany(r => MakeBlocks(r.FrameTimesMs)).ToList();
        if (blocks.Count < 2)
        {
            var point = Metrics.ComputeAll(runs.SelectMany(r => r.FrameTimesMs).ToList());
            return point.ToDictionary(kv => kv.Key, kv => new ConfidenceInterval(kv.Value, kv.Value));
        }
        int totalFrames = blocks.Sum(b => b.Length);
        int maxBlock = blocks.Max(b => b.Length);
        var rng = new Random(Seed);
        var stats = Metrics.All.ToDictionary(m => m.Id, _ => new double[BootstrapIterations]);
        var buffer = new double[totalFrames + maxBlock];
        var values = new Dictionary<MetricId, double>(Metrics.All.Count);
        for (int i = 0; i < BootstrapIterations; i++)
        {
            int count = 0;
            while (count < totalFrames)
            {
                var blk = blocks[rng.Next(blocks.Count)];
                blk.Frames.CopyTo(blk.Start, buffer, count, blk.Length);
                count += blk.Length;
            }
            // Последний блок берём целиком, как и раньше. Хвост прошлой итерации не сортируем и не учитываем.
            var sample = buffer.AsSpan(0, count);
            sample.Sort();
            Metrics.ComputeAllSorted(sample, values);
            foreach (var (id, v) in values) stats[id][i] = v;
        }
        return stats.ToDictionary(kv => kv.Key, kv =>
        {
            Array.Sort(kv.Value);
            return new ConfidenceInterval(Metrics.PercentileSorted(kv.Value, 2.5), Metrics.PercentileSorted(kv.Value, 97.5));
        });
    }

    private readonly record struct Block(List<double> Frames, int Start, int Length);

    private IEnumerable<Block> MakeBlocks(List<double> frames)
    {
        int start = 0;
        double acc = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            acc += frames[i];
            if (acc >= BlockMs)
            {
                yield return new Block(frames, start, i + 1 - start);
                start = i + 1;
                acc = 0;
            }
        }
        if (start < frames.Count) yield return new Block(frames, start, frames.Count - start);
    }

    private static double Range(double[] v) => v.Length < 2 ? 0 : v.Max() - v.Min();
}
