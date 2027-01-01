using System.Globalization;
using System.Text;

namespace Opti.Measure.Capture;

// Имена заголовков, не утверждение о версии сборщика или единицах его часов.
public enum PresentMonV2ClockColumn { CPUStartTime, CPUStartQPC, CPUStartQPCTime, CPUStartDateTime }

public enum PresentMonV2DisplayStatus { NotTracked, Missing, Incomplete, Zero, Measured }

// Release builds may label NotSet and Repeated as Application. These are CSV labels,
// never independently established rendered/generated/displayed frame identities.
public enum PresentMonV2FrameLabel { NotTracked, Unknown, ApplicationOrUnclassified, DriverOrSdkGenerated, Repeated }
public enum PresentMonV2LossStatus { NotTracked, Unknown, SampledZerosOnly, ReportedPositive }

/// <summary>Session-wide *reported samples* only. Repeated counter values are not summed;
/// zero snapshots do not establish terminal drain or complete capture.</summary>
public sealed record PresentMonV2LossCoverage(PresentMonV2LossStatus Status, int RowsReportingPositive,
    int RowsWithAllThreeCountersZero, int RowsUnknown);

/// <summary>Detached row counts for one local ordinal stream. No frame rate, identity or capture authority.</summary>
public sealed record PresentMonV2StreamCoverage(int Stream, int RowCount, int ApplicationOrUnclassifiedRows,
    int DriverOrSdkGeneratedRows, int RepeatedRows, int UnknownFrameLabelRows, int FrameLabelNotTrackedRows,
    int RowsWithMeasuredDisplayTiming);

/// <summary>Одна строка в исходном порядке. Stream — локальный номер, не PID и не адрес swap chain.</summary>
public sealed record PresentMonV2EvidenceRow(int Stream, decimal CpuFrameTimeMs, decimal CpuBusyMs, decimal CpuWaitMs,
    PresentMonV2DisplayStatus DisplayStatus, decimal? CpuStartToDisplayMs, decimal? DisplayedTimeMs)
{
    public PresentMonV2FrameLabel ReportedFrameLabel { get; init; }
}

/// <summary>Наблюдения из внешнего CSV. Не MeasurementRun и не вход для сравнения Opti.</summary>
public sealed class PresentMonV2Evidence
{
    internal PresentMonV2Evidence(PresentMonV2ClockColumn clock, int streamCount, List<PresentMonV2EvidenceRow> rows,
        PresentMonV2LossCoverage lossCoverage)
    {
        (CpuClockColumn, StreamCount, Rows, ReportedLossCoverage) = (clock, streamCount, rows.AsReadOnly(), lossCoverage);
        var counters = new int[streamCount, 6];
        foreach (var row in rows)
        {
            int stream = row.Stream - 1;
            counters[stream, (int)row.ReportedFrameLabel]++;
            if (row.DisplayStatus == PresentMonV2DisplayStatus.Measured) counters[stream, 5]++;
        }
        var coverage = new PresentMonV2StreamCoverage[streamCount];
        for (int i = 0; i < streamCount; i++)
        {
            int untracked = counters[i, (int)PresentMonV2FrameLabel.NotTracked], unknown = counters[i, (int)PresentMonV2FrameLabel.Unknown];
            int application = counters[i, (int)PresentMonV2FrameLabel.ApplicationOrUnclassified];
            int generated = counters[i, (int)PresentMonV2FrameLabel.DriverOrSdkGenerated], repeated = counters[i, (int)PresentMonV2FrameLabel.Repeated];
            coverage[i] = new(i + 1, untracked + unknown + application + generated + repeated, application,
                generated, repeated, unknown, untracked, counters[i, 5]);
        }
        StreamCoverage = Array.AsReadOnly(coverage);
    }

    public string Kind => "opti-presentmon-v2-evidence";
    public int SchemaVersion => 1;
    public PresentMonV2ClockColumn CpuClockColumn { get; }
    public int StreamCount { get; }
    public int RowCount => Rows.Count;
    public int ZeroCpuFrameTimeRows => Rows.Count(r => r.CpuFrameTimeMs == 0);
    public int RowsWithoutDisplayTiming => Rows.Count(r => r.DisplayStatus != PresentMonV2DisplayStatus.Measured);
    public int ZeroDisplayTimingRows => Rows.Count(r => r.DisplayStatus == PresentMonV2DisplayStatus.Zero);
    public IReadOnlyList<PresentMonV2EvidenceRow> Rows { get; }
    public IReadOnlyList<PresentMonV2StreamCoverage> StreamCoverage { get; }
    public PresentMonV2LossCoverage ReportedLossCoverage { get; }
}

/// <summary>Читает только CSV с ядром формата PresentMon --v2_metrics. Не запускает сборщик.</summary>
public static class PresentMonV2Csv
{
    public const int MaxFileBytes = 32 * 1024 * 1024;
    public const int MaxRows = 100_000;
    private const int MaxColumns = 128;
    private const int MaxLineChars = 16_384;
    private static readonly string[] IncompatibleColumns =
    [
        "MsBetweenPresents", "MsUntilDisplayed", "MsDisplayLatency", "Dropped", "CPUFrameTime",
        "TimeInSeconds", "TimeInMs", "TimeInQPC", "TimeInDateTime", "CPUStartTimeInSeconds",
        "CPUStartTimeInMs", "CPUStartQPCTimeInMs", "MsBetweenAppStart", "MsBetweenDisplayChange"
    ];

    public static PresentMonV2Evidence Parse(TextReader reader)
    {
        var header = reader.ReadLine() ?? throw Error(1, "пустой файл.");
        var names = ReadFields(header.TrimStart('\uFEFF'), 1);
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Count; i++)
        {
            var name = names[i].Trim();
            if (name.Length == 0 || !columns.TryAdd(name, i))
                throw Error(1, "пустое или повторяющееся имя столбца.");
        }

        if (IncompatibleColumns.Any(columns.ContainsKey))
            throw Error(1, "есть классические или несовместимые метрики. Нужен отдельный CSV формата --v2_metrics.");

        int Required(string name) => columns.TryGetValue(name, out int index) ? index
            : throw Error(1, $"отсутствует обязательный столбец {name}.");
        int application = Required("Application"), process = Required("ProcessID"), swap = Required("SwapChainAddress");
        int frameTime = Required("FrameTime"), busy = Required("CPUBusy"), wait = Required("CPUWait");
        var clocks = Enum.GetValues<PresentMonV2ClockColumn>().Where(c => columns.ContainsKey(c.ToString())).ToArray();
        if (clocks.Length != 1)
            throw Error(1, "нужен один столбец CPUStartTime, CPUStartQPC, CPUStartQPCTime или CPUStartDateTime.");

        bool tracksDisplay = columns.TryGetValue("DisplayLatency", out int latencyColumn);
        if (tracksDisplay != columns.TryGetValue("DisplayedTime", out int displayedColumn))
            throw Error(1, "DisplayLatency и DisplayedTime должны присутствовать вместе.");

        int frameLabelColumn = columns.GetValueOrDefault("FrameType", -1);
        int eventsLostColumn = columns.GetValueOrDefault("EtwEventsLost", -1);
        int buffersLostColumn = columns.GetValueOrDefault("EtwBuffersLost", -1);
        int overflowColumn = columns.GetValueOrDefault("OverflowedPresents", -1);
        bool lossTracked = eventsLostColumn >= 0 || buffersLostColumn >= 0 || overflowColumn >= 0;
        int lossPositiveRows = 0, lossZeroRows = 0, lossUnknownRows = 0;

        var rows = new List<PresentMonV2EvidenceRow>();
        var streams = new Dictionary<(string Application, uint Process, ulong SwapChain), int>();
        string? line;
        int lineNumber = 1;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            if (rows.Count >= MaxRows)
                throw Error(lineNumber, $"больше {MaxRows} строк данных. Выберите более короткую запись.");

            var fields = ReadFields(line, lineNumber);
            if (fields.Count != names.Count)
                throw Error(lineNumber, "число полей не совпадает с заголовком.");

            var app = fields[application].Trim();
            var swapToken = fields[swap].AsSpan().Trim();
            if (app.Length is 0 or > 260
                || !uint.TryParse(fields[process].AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint pid)
                || swapToken.Length is < 3 or > 18 || !swapToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || !ulong.TryParse(swapToken[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong chain))
                throw Error(lineNumber, "не удалось определить цепочку Application, ProcessID, SwapChainAddress.");

            var key = (app, pid, chain);
            if (!streams.TryGetValue(key, out int stream))
            {
                stream = streams.Count + 1;
                streams.Add(key, stream);
            }

            var cpuFrameMs = ReadDuration(fields[frameTime], lineNumber, "FrameTime");
            var cpuBusyMs = ReadDuration(fields[busy], lineNumber, "CPUBusy");
            var cpuWaitMs = ReadDuration(fields[wait], lineNumber, "CPUWait");
            var state = PresentMonV2DisplayStatus.NotTracked;
            decimal? cpuToDisplayMs = null, displayedTimeMs = null;
            if (tracksDisplay)
            {
                decimal? latency = ReadOptionalDuration(fields[latencyColumn], lineNumber, "DisplayLatency");
                decimal? displayed = ReadOptionalDuration(fields[displayedColumn], lineNumber, "DisplayedTime");
                if (latency is > 0 && displayed is > 0)
                {
                    state = PresentMonV2DisplayStatus.Measured;
                    cpuToDisplayMs = latency;
                    displayedTimeMs = displayed;
                }
                else
                {
                    state = latency == 0 || displayed == 0 ? PresentMonV2DisplayStatus.Zero
                        : latency is null && displayed is null ? PresentMonV2DisplayStatus.Missing
                        : PresentMonV2DisplayStatus.Incomplete;
                }
            }

            var frameLabel = frameLabelColumn < 0 ? PresentMonV2FrameLabel.NotTracked : ReadFrameLabel(fields[frameLabelColumn]);
            uint? eventsLost = ReadOptionalCounter(fields, eventsLostColumn), buffersLost = ReadOptionalCounter(fields, buffersLostColumn);
            uint? overflow = ReadOptionalCounter(fields, overflowColumn);
            // A positive known channel is informative even if another channel is absent or
            // malformed. Neither missing counters nor partial zero snapshots become zero loss.
            if (eventsLost is > 0 || buffersLost is > 0 || overflow is > 0) lossPositiveRows++;
            else if (eventsLost == 0 && buffersLost == 0 && overflow == 0) lossZeroRows++;
            else lossUnknownRows++;

            rows.Add(new(stream, cpuFrameMs, cpuBusyMs, cpuWaitMs, state, cpuToDisplayMs, displayedTimeMs)
                { ReportedFrameLabel = frameLabel });
        }

        if (rows.Count == 0) throw Error(1, "нет строк измерений.");
        var lossStatus = !lossTracked ? PresentMonV2LossStatus.NotTracked
            : lossPositiveRows > 0 ? PresentMonV2LossStatus.ReportedPositive
            : lossUnknownRows > 0 ? PresentMonV2LossStatus.Unknown : PresentMonV2LossStatus.SampledZerosOnly;
        return new(clocks[0], streams.Count, rows, new(lossStatus, lossPositiveRows, lossZeroRows, lossUnknownRows));
    }

    private static PresentMonV2FrameLabel ReadFrameLabel(string token) => token.Trim() switch
    {
        "Application" => PresentMonV2FrameLabel.ApplicationOrUnclassified,
        "Intel XeSS-FG" or "AMD AFMF" or "AMD FSR-FG" => PresentMonV2FrameLabel.DriverOrSdkGenerated,
        "Repeated" => PresentMonV2FrameLabel.Repeated,
        _ => PresentMonV2FrameLabel.Unknown,
    };

    private static uint? ReadOptionalCounter(IReadOnlyList<string> fields, int column) =>
        column >= 0 && uint.TryParse(fields[column].AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint value)
            ? value : null;

    private static decimal? ReadOptionalDuration(string field, int row, string column) =>
        field.AsSpan().Trim().Equals("NA", StringComparison.OrdinalIgnoreCase) ? null : ReadDuration(field, row, column);

    private static decimal ReadDuration(string field, int row, string column)
    {
        // PresentMon 2.3.1 печатает эти поля с четырьмя знаками; лишнюю точность не округляем.
        var value = field.AsSpan().Trim();
        int decimalPoint = value.IndexOf('.');
        if (value.IsEmpty || value.Length > 25
            || decimalPoint == 0 || decimalPoint >= 0 && value.Length - decimalPoint - 1 is < 1 or > 4)
            throw Error(row, $"недопустимые миллисекунды в {column}.");

        for (int i = 0; i < value.Length; i++)
            if (i != decimalPoint && value[i] is not (>= '0' and <= '9'))
                throw Error(row, $"недопустимые миллисекунды в {column}.");

        return decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var duration)
            ? duration : throw Error(row, $"недопустимые миллисекунды в {column}.");
    }

    // Записи PresentMon однострочные; запятые и удвоенные кавычки внутри поля поддерживаются.
    private static List<string> ReadFields(string line, int row)
    {
        if (line.Length > MaxLineChars || line.Contains('\0'))
            throw Error(row, "недопустимая длина или содержимое строки.");

        var result = new List<string>();
        int position = 0;
        while (true)
        {
            if (result.Count >= MaxColumns)
                throw Error(row, "слишком много столбцов.");

            if (position < line.Length && line[position] == '"')
            {
                var cell = new StringBuilder();
                bool closed = false;
                for (position++; position < line.Length;)
                {
                    char ch = line[position++];
                    if (ch != '"') cell.Append(ch);
                    else if (position < line.Length && line[position] == '"')
                    {
                        cell.Append('"');
                        position++;
                    }
                    else
                    {
                        closed = true;
                        break;
                    }
                }
                if (!closed || position < line.Length && line[position] != ',')
                    throw Error(row, "недопустимые кавычки в CSV.");
                result.Add(cell.ToString());
            }
            else
            {
                int end = line.IndexOf(',', position);
                if (end < 0) end = line.Length;
                var cell = line.AsSpan(position, end - position);
                if (cell.Contains('"')) throw Error(row, "недопустимые кавычки в CSV.");
                result.Add(cell.ToString());
                position = end;
            }

            if (position == line.Length) break;
            position++;
        }
        return result;
    }

    private static InvalidDataException Error(int row, string message) => new($"CSV PresentMon, строка {row}: {message}");
}
