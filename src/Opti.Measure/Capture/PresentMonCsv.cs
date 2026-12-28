using System.Globalization;
using Opti.Measure.Stats;

namespace Opti.Measure.Capture;

public sealed class PresentMonProcessData
{
    public required string Application { get; init; }
    public int ProcessId { get; init; }
    public List<double> FrameTimesMs { get; } = new();
    public Dictionary<string, int> PresentModes { get; } = new();
    public List<double> PcLatencyMs { get; } = new();
    public List<double> FrameStartToDisplayMs { get; } = new();
    public List<double> PresentCallToDisplayMs { get; } = new();
    public PresentMonDisplayTimingColumns? DisplayColumns { get; internal init; }

    public double? IndependentFlipShare => FlipShare(PresentModes);

    private static double? FlipShare(Dictionary<string, int> modes)
    {
        int total = modes.Values.Sum();
        if (total == 0) return null;
        return modes.Where(kv => kv.Key.Contains("Independent Flip", StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value) / (double)total;
    }

    private int _validIntervals;
    private int _beforeLastGap;
    private bool _pendingGap;

    internal void RecordInterval(double? ms)
    {
        // Сохраняем прежний исходный список, включая переполнение, которое отдельно проверяет исполнитель.
        if (ms is > 0) FrameTimesMs.Add(ms.Value);
        if (ms is not (> 0 and < double.PositiveInfinity))
        {
            _pendingGap = true;
            return;
        }
        // Только следующий пригодный интервал в той же цепочке даёт правую границу пропуска.
        // После прогрева остаётся хвост записи, поэтому достаточно помнить последний такой пропуск.
        if (_pendingGap) _beforeLastGap = _validIntervals;
        _pendingGap = false;
        _validIntervals++;
    }

    /// <summary>Есть ли пропуск между двумя интервалами, оставшимися после прогрева?</summary>
    public bool HasGapInTail(int retainedCount) =>
        retainedCount > 1 && retainedCount <= _validIntervals && _beforeLastGap > _validIntervals - retainedCount;

    // Исходные списки выше пропускают пустые значения независимо друг от друга.
    // Для привязки к фреймтаймам сохраняем и строки с пропусками в отдельных столбцах.
    private readonly List<(double FrameMs, string? Mode, double Pc, double FrameStart, double PresentCall)> _rows = new();

    internal void RecordMetadata(double frameMs, string? mode, double pc, double frameStart, double presentCall) =>
        _rows.Add((frameMs, mode, pc, frameStart, presentCall));

    /// <summary>
    /// Только хвост пригодных интервалов после прогрева. Для каждого показателя отдельно
    /// нужны данные всех кадров: иначе в отчёте нельзя отличить среднее по части кадров от полного.
    /// </summary>
    public (Dictionary<string, int> Modes, double? IndependentFlipShare, double? AvgPcLatencyMs,
        double? AvgFrameStartToDisplayMs, double? AvgPresentCallToDisplayMs) MetadataFor(IReadOnlyList<double> activeFrames)
    {
        int count = activeFrames.Count;
        int start = _rows.Count - count;
        if (start < 0 || count == 0) return (new(), null, null, null, null);

        var modes = new Dictionary<string, int>();
        double? pc = 0, frameStart = 0, presentCall = 0;
        for (int i = 0; i < count; i++)
        {
            var row = _rows[start + i];
            if (row.FrameMs != activeFrames[i]) return (new(), null, null, null, null);
            if (row.Mode is { } mode) modes[mode] = modes.GetValueOrDefault(mode) + 1;
            pc += Latency(row.Pc);
            frameStart += Latency(row.FrameStart);
            presentCall += Latency(row.PresentCall);
        }
        if (modes.Values.Sum() != count) modes.Clear();
        return (modes, FlipShare(modes), Mean(pc), Mean(frameStart), Mean(presentCall));

        static double? Latency(double ms) => ms is > 0 and < double.PositiveInfinity ? ms : null;
        double? Mean(double? sum) => sum is > 0 and < double.PositiveInfinity ? sum / count : null;
    }
}

/// <summary>
/// Разбор CSV PresentMon с интервалами между вызовами Present() (MsBetweenPresents).
/// DisplayLatency измеряется от начала кадра на ЦП, MsUntilDisplayed — от вызова Present().
/// Эти показатели хранятся отдельно, даже если CSV содержит оба.
/// </summary>
public static class PresentMonCsv
{
    private const int MissingColumn = -1;
    private const int DuplicateColumn = -2;
    private static readonly HashSet<string> MissingModes = new(StringComparer.OrdinalIgnoreCase)
        { "", "NA", "N/A", "Unknown", "?", "-" };

    /// <summary>Отдельный результат для каждой цепочки вывода процесса. Сам адрес в результат не попадает.</summary>
    public static List<PresentMonProcessData> Parse(TextReader reader)
    {
        var header = reader.ReadLine() ?? throw new InvalidDataException("Пустой CSV PresentMon");
        var cols = SplitCsv(header).Select(name => name.Trim()).ToArray();
        int FindColumn(string name)
        {
            int found = MissingColumn;
            for (int i = 0; i < cols.Length; i++)
            {
                if (!name.Equals(cols[i], StringComparison.OrdinalIgnoreCase)) continue;
                if (found != MissingColumn) return DuplicateColumn;
                found = i;
            }
            return found;
        }

        int FindUnambiguousColumn(string name)
        {
            int index = FindColumn(name);
            if (index == DuplicateColumn)
                throw new InvalidDataException($"В CSV PresentMon повторяется столбец {name}. Нельзя однозначно определить интервалы или цепочки вывода.");
            return index;
        }

        int iFrame = FindUnambiguousColumn("MsBetweenPresents");
        if (iFrame == MissingColumn)
        {
            if (FindColumn("FrameTime") != MissingColumn)
                throw new InvalidDataException("В CSV PresentMon есть FrameTime, но нет MsBetweenPresents. Opti пока не поддерживает этот формат CSV: время кадра на ЦП не заменяет интервалы между вызовами Present().");
            throw new InvalidDataException("В CSV PresentMon нет столбца MsBetweenPresents");
        }
        // Missing identifiers retain the legacy grouping fallback. A duplicated identifier cannot
        // supply a trustworthy grouping key; ambiguous optional evidence is simply unavailable.
        int iApp = FindUnambiguousColumn("Application"), iPid = FindUnambiguousColumn("ProcessID"), iChain = FindUnambiguousColumn("SwapChainAddress");
        int iMode = FindColumn("PresentMode"), iPc = FindColumn("MsPCLatency");
        // В официальном CSV имя DisplayLatency. Старое имя Opti MsDisplayLatency
        // само по себе не подтверждает начальную точку измерения.
        int iFrameStart = FindColumn("DisplayLatency"), iPresentCall = FindColumn("MsUntilDisplayed");
        int iDropped = FindColumn("Dropped");
        bool hasDropped = iDropped != MissingColumn;
        var displayColumns = iFrameStart >= 0 || iPresentCall >= 0
            ? new PresentMonDisplayTimingColumns(iFrameStart >= 0, iPresentCall >= 0) : null;

        // Интервалы относятся к конкретной цепочке вывода, а не ко всем окнам процесса.
        // Если столбца нет, как и раньше группируем только по приложению и PID.
        var byProcess = new Dictionary<(string, int), Dictionary<string, PresentMonProcessData>>();
        bool hasMetadata = iMode >= 0 || iPc >= 0 || iFrameStart >= 0 || iPresentCall >= 0;
        var modeNames = new HashSet<string>(StringComparer.Ordinal);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            var f = SplitCsv(line);
            string app = iApp >= 0 && iApp < f.Count ? f[iApp] : "?";
            int pid = iPid >= 0 && iPid < f.Count && int.TryParse(f[iPid], out var p) ? p : 0;
            if (!byProcess.TryGetValue((app, pid), out var chains))
                byProcess[(app, pid)] = chains = new(StringComparer.OrdinalIgnoreCase);
            string chain = iChain >= 0 && iChain < f.Count ? f[iChain].Trim() : "";
            if (!chains.TryGetValue(chain, out var data))
                chains[chain] = data = new PresentMonProcessData
                    { Application = app, ProcessId = pid, DisplayColumns = displayColumns };

            data.RecordInterval(TryNum(f, iFrame, out var ft) ? ft : null);
            string? mode = iMode >= 0 && iMode < f.Count && f[iMode].Length > 0 && f[iMode] != "NA" ? f[iMode] : null;
            if (mode is not null) data.PresentModes[mode] = data.PresentModes.GetValueOrDefault(mode) + 1;
            if (TryNum(f, iPc, out var pc) && pc > 0) data.PcLatencyMs.Add(pc);
            // В старом CSV с Dropped только однозначный 0 допускает данные о показе.
            // Отсутствие/неясность показа не отменяет сам вызов Present().
            bool mayHaveDisplayed = !hasDropped
                || (iDropped >= 0 && iDropped < f.Count && f[iDropped].Trim() == "0");
            double frameStart = 0, presentCall = 0;
            if (mayHaveDisplayed)
            {
                if (TryNum(f, iFrameStart, out frameStart) && frameStart is > 0 and < double.PositiveInfinity)
                    data.FrameStartToDisplayMs.Add(frameStart);
                if (TryNum(f, iPresentCall, out presentCall) && presentCall is > 0 and < double.PositiveInfinity)
                    data.PresentCallToDisplayMs.Add(presentCall);
            }

            // Записываем в том же порядке, в каком пригодные интервалы попадают в замер.
            if (hasMetadata && ft is > 0 and < double.PositiveInfinity)
            {
                mode = mode?.Trim();
                if (mode is not null)
                {
                    if (MissingModes.Contains(mode)) mode = null;
                    else if (modeNames.TryGetValue(mode, out var shared)) mode = shared;
                    else modeNames.Add(mode); // Не храним отдельную копию строки для каждого кадра.
                }
                data.RecordMetadata(ft, mode, pc, frameStart, presentCall);
            }
        }
        // Для автоопределения сохраняем прежний порядок процессов по общему числу
        // интервалов. Внутри процесса сначала показываем самую полную по числу записей цепочку.
        return byProcess.Values
            .OrderByDescending(chains => chains.Values.Sum(d => (long)d.FrameTimesMs.Count))
            .SelectMany(chains => chains.Values.OrderByDescending(d => d.FrameTimesMs.Count))
            .ToList();
    }

    private static bool TryNum(List<string> f, int i, out double v)
    {
        v = 0;
        return i >= 0 && i < f.Count && double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>CSV с поддержкой кавычек (имена приложений могут содержать запятые).</summary>
    public static List<string> SplitCsv(string line)
    {
        var result = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (q)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else if (c == '"') q = false;
                else cur.Append(c);
            }
            else if (c == '"') q = true;
            else if (c == ',') { result.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        result.Add(cur.ToString());
        return result;
    }
}
