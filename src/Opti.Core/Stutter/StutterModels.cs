using System.Text.Json.Serialization;

namespace Opti.Core.Stutter;

/// <summary>Один замер. null — счётчик недоступен, 0 — измеренное нулевое значение.</summary>
public sealed record StutterSample(
    double? CpuPercent, double? DpcPercent, double? InterruptPercent,
    double? DiskBusyPercent, double? DiskQueue, double? PagesPerSec, double? AvailableMb,
    string? TopCpuProcess, double? TopCpuProcessPercent, string? TopDiskProcess, double? TopDiskMBs)
{
    /// <summary>Границы опроса на монотонных часах, а не время кадра игры.</summary>
    [JsonIgnore] public (long Start, long End, long Frequency)? Poll { get; init; }
}

/// <summary>Совпадение по имени и времени, не идентификация экземпляра процесса или причины рывков.</summary>
public sealed record BackgroundCpuOverlap(string Name, int Matches, int IntervalsWithPauses, double MinimumShare);

public sealed class StutterCause
{
    /// <summary>dpc, disk, memory, cpu-background, cpu-game.</summary>
    public string Kind { get; set; } = "";
    /// <summary>Для stall — длительность наблюдения, а не суммарная длительность пауз. Для счётчиков — число срабатываний.</summary>
    public int Seconds { get; set; }
    public string Detail { get; set; } = "";
    public List<string> Culprits { get; set; } = new();
    // У старых профилей нет общей шкалы времени. Их cpu-background означает лишь
    // ведущий процесс, который не распознан как игра, и не даёт основания для совета.
    [JsonIgnore] public BackgroundCpuOverlap? Background { get; internal init; }
}

public sealed class StutterInfo
{
    /// <summary>Замеры, где доступен хотя бы один системный счётчик. Данные процессов сами по себе не заменяют общий замер.</summary>
    public int Seconds { get; set; }
    public List<string> CoverageNotes { get; set; } = new();
    public List<StutterCause> Causes { get; set; } = new();
    public StallSummary? Stalls { get; set; }
}

/// <summary>Шов над счётчиками производительности Windows: в тестах подменяется.</summary>
public interface IStutterSampler
{
    StutterSample Sample();
}

/// <summary>
/// По опросам системы выделяет повторяющиеся наблюдения. Совпадение с паузой
/// тестового потока не доказывает причину рывков и не заменяет запись кадров игры.
/// </summary>
public static class StutterAnalyzer
{
    public const int MinSeconds = 3;
    public const double DpcPercent = 10, DiskBusy = 90, DiskQueue = 3, PagesPerSec = 1500, CpuBusy = 95, LowMemoryPercent = 8;

    public static StutterInfo Analyze(IReadOnlyList<StutterSample> samples, Func<string, bool> isGame,
        double totalRamMb = 0, StallSummary? stalls = null, Func<string, bool>? canReviewBackground = null)
    {
        if (stalls is not null &&
            (stalls.Seconds is not (> 0 and <= int.MaxValue) || !double.IsFinite(stalls.MaxMs)
             || stalls.MaxMs < 0 || stalls.MaxMs > stalls.Seconds * 1000 + 0.05
             || stalls.Over4Ms < 0 || stalls.Over16Ms < 0
             || stalls.Over4Ms > 0 && stalls.MaxMs < 4 || stalls.Over16Ms > 0 && stalls.MaxMs < 16))
            stalls = null;
        samples = samples.Select(Validate).ToList();
        var info = new StutterInfo { Stalls = stalls };
        CollectCoverage(samples, info);
        int need = Math.Max(MinSeconds, (int)Math.Ceiling(samples.Count * 0.05));

        // Достаточно одной длинной паузы тестового потока или нескольких коротких.
        bool repeatedOrLong = stalls is { Over4Ms: >= 5 } or { Over16Ms: >= 1 };
        if (stalls is not null && repeatedOrLong)
        {
            var worst = stalls.Worst.Where(w => w.AtSec >= 0 && w.AtSec <= stalls.Seconds + 0.05 && w.Ms >= 4 && w.Ms <= stalls.MaxMs)
                .OrderByDescending(w => w.Ms).Take(3).OrderBy(w => w.AtSec)
                .Select(w => $"{w.AtSec:0.#} с ({w.Ms:0.#} мс)").ToList();
            info.Causes.Add(new StutterCause
            {
                Kind = "stall", Seconds = (int)Math.Round(stalls.Seconds),
                Detail = $"паузы тестового потока от 4 мс — {Math.Max(stalls.Over4Ms, stalls.Over16Ms)} раз, из них от 16 мс — {stalls.Over16Ms} раз; максимум {stalls.MaxMs:0.#} мс" +
                         (worst.Count > 0 ? "; самые длинные с начала проверки: " + string.Join(", ", worst) : ""),
            });
        }

        var dpc = samples.Where(s => s.DpcPercent >= DpcPercent || s.InterruptPercent >= DpcPercent).ToList();
        if (dpc.Count >= need)
            info.Causes.Add(new StutterCause
            {
                Kind = "dpc", Seconds = dpc.Count,
                Detail = Details(
                    dpc.Max(s => s.DpcPercent) is { } delay ? $"DPC до {delay:0} %" : null,
                    dpc.Max(s => s.InterruptPercent) is { } irq ? $"прерывания до {irq:0} %" : null),
            });

        var disk = samples.Where(s => s.DiskBusyPercent >= DiskBusy || s.DiskQueue >= DiskQueue).ToList();
        if (disk.Count >= need)
        {
            var detail = Details(
                disk.Average(s => s.DiskBusyPercent) is { } busy ? $"занятость дисков в среднем {busy:0} %" : null,
                disk.Max(s => s.DiskQueue) is { } queue ? $"очередь запросов до {queue:0.#}" : null);
            if (disk.Count(s => s.DiskBusyPercent.HasValue) < need)
                info.CoverageNotes.Add($"Диски: {detail}. По одной очереди нельзя установить загрузку диска.");
            else
                info.Causes.Add(new StutterCause
                {
                    Kind = "disk", Seconds = disk.Count, Detail = detail,
                    Culprits = Repeated(disk, need, s => s.DiskBusyPercent.HasValue && s.DiskQueue.HasValue
                        && s.TopDiskMBs.HasValue ? s.TopDiskProcess : null),
                });
        }

        var mem = samples.Where(s => s.PagesPerSec >= PagesPerSec || (double.IsFinite(totalRamMb) && totalRamMb > 0
            && 100 * s.AvailableMb / totalRamMb <= LowMemoryPercent)).ToList();
        if (mem.Count >= need)
        {
            // Лидер по ЦП не обязательно потребляет больше всего памяти.
            var detail = Details(
                mem.Min(s => s.AvailableMb) is { } available ? $"доступно памяти от {available:0} МБ" : null,
                mem.Max(s => s.PagesPerSec) is { } pages ? $"обмен с диском до {pages:0} страниц/с" : null);
            if (mem.Count(s => s.AvailableMb.HasValue && s.PagesPerSec.HasValue) < need)
                info.CoverageNotes.Add($"Память: {detail}.");
            else info.Causes.Add(new StutterCause { Kind = "memory", Seconds = mem.Count, Detail = detail });
        }

        var cpu = samples.Where(s => s.CpuPercent >= CpuBusy).ToList();
        if (cpu.Count >= need)
        {
            var names = Repeated(cpu, need, s => s.TopCpuProcessPercent > 0 ? s.TopCpuProcess : null);
            var detail = $"загрузка ЦП в среднем {cpu.Average(s => s.CpuPercent):0} %";
            if (names.Count == 0)
                info.CoverageNotes.Add($"В {cpu.Count} замерах {detail}. Определить ведущий процесс не удалось.");
            else
            {
                var name = names[0];
                bool game = isGame(name);
                info.Causes.Add(new StutterCause
                {
                    Kind = game ? "cpu-game" : "cpu-background", Seconds = cpu.Count,
                    Detail = detail, Culprits = names,
                    Background = !game && repeatedOrLong && stalls is not null && canReviewBackground?.Invoke(name) == true
                        ? MatchPauses(samples, stalls, name, cpu.Count, need) : null,
                });
            }
        }
        return info;
    }

    // Не считаем лидера с малой долей ЦП подтверждением заметной нагрузки. 10 %
    // — порог отбора Opti для повторной проверки, а не граница «нормы» Windows.
    private static BackgroundCpuOverlap? MatchPauses(IReadOnlyList<StutterSample> samples, StallSummary stalls,
        string name, int busyCount, int need)
    {
        var pauses = stalls.Pauses;
        if (stalls.Frequency <= 0 || pauses.Length != stalls.Over4Ms || pauses.Length < need) return null;
        // Несколько удачных опросов среди пропусков оставляем в отчёте, но не
        // предлагаем менять режим. Для большинства попыток нужны обе доли ЦП.
        if (samples.Count(s => s.CpuPercent is { } total && s.TopCpuProcessPercent is { } share
                && share <= total) <= samples.Count / 2) return null;
        bool High(StutterSample s) => s.CpuPercent >= CpuBusy && s.TopCpuProcessPercent >= 10
            && s.TopCpuProcessPercent <= s.CpuPercent && string.Equals(name, s.TopCpuProcess, StringComparison.OrdinalIgnoreCase);
        if (samples.Count(High) <= busyCount / 2) return null;

        int next = 0, withPauses = 0, matches = 0;
        double minimum = 100;
        for (int i = 1; i < samples.Count; i++)
        {
            var left = samples[i - 1];
            var right = samples[i];
            if (left.Poll is not { } a || right.Poll is not { } b || a.Frequency != stalls.Frequency
                || b.Frequency != stalls.Frequency || a.Start < 0 || a.Start > a.End || a.End > b.Start || b.Start > b.End)
                return null;

            // Обе границы паузы должны лежать между соседними опросами. Даже
            // несколько пауз в этом промежутке дают только одно наблюдение.
            bool paused = false;
            while (next < pauses.Length && pauses[next].End <= b.Start)
                if (pauses[next++].Start >= a.End) paused = true;
            if (!paused) continue;
            withPauses++;
            // Не склеиваем пропущенные опросы, долгие чтения WMI или разные имена.
            if ((b.Start - a.Start) / (double)a.Frequency is < 0.5 or > 1.5 ||
                a.End - a.Start > a.Frequency / 2 || b.End - b.Start > b.Frequency / 2 || !High(left) || !High(right)) continue;
            matches++;
            minimum = Math.Min(minimum, Math.Min(left.TopCpuProcessPercent!.Value, right.TopCpuProcessPercent!.Value));
        }
        return matches >= need && matches > withPauses / 2
            ? new BackgroundCpuOverlap(name, matches, withPauses, minimum) : null;
    }

    private static string Details(params string?[] parts) => string.Join(", ", parts.Where(s => s is not null));

    // Единичное имя в серии неполных замеров не доказывает, что это был главный потребитель.
    private static List<string> Repeated(List<StutterSample> samples, int need, Func<StutterSample, string?> select) =>
        samples.Select(select).Where(n => !string.IsNullOrWhiteSpace(n)).GroupBy(n => n!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= need && g.Count() > samples.Count / 2).Select(g => g.Key).ToList();

    private static StutterSample Validate(StutterSample s)
    {
        static double? Valid(double? x, double max = double.MaxValue) => x >= 0 && x <= max ? x : null;
        return s with
        {
            CpuPercent = Valid(s.CpuPercent, 100), DpcPercent = Valid(s.DpcPercent, 100),
            InterruptPercent = Valid(s.InterruptPercent, 100), DiskBusyPercent = Valid(s.DiskBusyPercent, 100),
            DiskQueue = Valid(s.DiskQueue), PagesPerSec = Valid(s.PagesPerSec), AvailableMb = Valid(s.AvailableMb),
            TopCpuProcessPercent = Valid(s.TopCpuProcessPercent, 100), TopDiskMBs = Valid(s.TopDiskMBs),
        };
    }

    private static void CollectCoverage(IReadOnlyList<StutterSample> samples, StutterInfo info)
    {
        info.Seconds = samples.Count(s => s.CpuPercent.HasValue || s.DpcPercent.HasValue || s.InterruptPercent.HasValue
            || s.DiskBusyPercent.HasValue || s.DiskQueue.HasValue || s.AvailableMb.HasValue || s.PagesPerSec.HasValue);
        if (info.Seconds == 0) return;
        var gaps = new List<string>();
        void Check(string label, Func<StutterSample, double?> counter)
        {
            int count = samples.Count(s => counter(s).HasValue);
            if (count < samples.Count) gaps.Add($"{label} {count}/{samples.Count}");
        }
        Check("ЦП", s => s.CpuPercent);
        Check("DPC", s => s.DpcPercent);
        Check("прерывания", s => s.InterruptPercent);
        Check("занятость дисков", s => s.DiskBusyPercent);
        Check("очередь дисков", s => s.DiskQueue);
        Check("страницы/с", s => s.PagesPerSec);
        Check("свободная память", s => s.AvailableMb);
        Check("ЦП по процессам", s => s.TopCpuProcessPercent);
        Check("ввод-вывод по процессам", s => s.TopDiskMBs);
        if (gaps.Count > 0) info.CoverageNotes.Add("Неполные показания (получено/всего): " + string.Join(", ", gaps) + ".");
    }
}
