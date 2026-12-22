using Opti.Measure.Stats;
using Opti.Workflow.Reports;

namespace Opti.ViewModels;

/// <summary>
/// Снимок только для отрисовки: один на график. При изменении размера не сортируем все кадры заново.
/// В расчёт метрик и отчёты передаются исходные замеры, а не точки графика.
/// </summary>
public sealed class FrameChartData
{
    public const int Bins = 40;
    private readonly double[] _primary, _secondary;
    public IReadOnlyList<Trace> Series { get; }
    public double DurationSec { get; }
    public double LimitMs { get; }
    public bool ClipsPeaks { get; }
    public double LowMs { get; }
    public double HighMs { get; }

    public static FrameChartData? Refresh(FrameChartData? previous, IReadOnlyList<double>? primary, IReadOnlyList<double>? secondary)
    {
        if (primary is not { Count: > 1 }) primary = null;
        if (secondary is not { Count: > 1 }) secondary = null;
        if (primary is null && secondary is null) return null;
        if (previous is not null && Matches(previous._primary, primary) && Matches(previous._secondary, secondary))
            return previous;

        // Не рисуем некорректные координаты и не сдвигаем шкалу времени, удаляя отдельные кадры.
        var first = primary?.ToArray() ?? [];
        var second = secondary?.ToArray() ?? [];
        if (Array.Exists(first, Invalid) || Array.Exists(second, Invalid)) return null;
        var next = new FrameChartData(first, second);
        return double.IsFinite(next.DurationSec) && next.DurationSec > 0 && double.IsFinite(next.LimitMs) ? next : null;

        static bool Invalid(double value) => value < 0 || !double.IsFinite(value);
    }

    // IReadOnlyList может быть изменяемым List. Ссылка, длина и сумма не обнаружат перестановку пиков.
    private static bool Matches(double[] snapshot, IReadOnlyList<double>? current)
    {
        if (current is null) return snapshot.Length == 0;
        if (current.Count != snapshot.Length) return false;
        for (int i = 0; i < snapshot.Length; i++)
            if (snapshot[i] != current[i]) return false;
        return true;
    }

    private FrameChartData(double[] primary, double[] secondary)
    {
        _primary = primary;
        _secondary = secondary;
        DurationSec = Math.Max(primary.Sum(), secondary.Sum()) / 1000.0;
        double[] sorted = [.. primary, .. secondary];
        Array.Sort(sorted);
        LimitMs = SvgCharts.NiceCeil(Math.Max(Metrics.PercentileSorted(sorted, 99.9) * 1.25, Metrics.PercentileSorted(sorted, 50) * 2));
        ClipsPeaks = sorted[^1] > LimitMs;
        LowMs = Math.Floor(Metrics.PercentileSorted(sorted, 0.5));
        HighMs = Math.Max(LowMs + 4, Math.Ceiling(Metrics.PercentileSorted(sorted, 99)));
        var traces = new List<Trace>(2);
        if (primary.Length > 0) traces.Add(new Trace(primary, false, LowMs, HighMs));
        if (secondary.Length > 0) traces.Add(new Trace(secondary, true, LowMs, HighMs));
        Series = traces.AsReadOnly();
    }

    public sealed class Trace
    {
        private readonly double[] _values;
        private readonly double _lo, _hi;
        private int _columns;
        private IReadOnlyList<(double Sec, double Ms)>? _points;
        private IReadOnlyList<double>? _percentages;

        internal Trace(double[] values, bool secondary, double lo, double hi) =>
            (_values, IsSecondary, _lo, _hi) = (values, secondary, lo, hi);

        public bool IsSecondary { get; }
        public IReadOnlyList<double> Percentages => _percentages ??= Histogram();

        /// <summary>Храним только последнюю ширину. При изменении всегда берём полный ряд, а не предыдущую миниатюру.</summary>
        public IReadOnlyList<(double Sec, double Ms)> Points(int columns)
        {
            if (columns < 1) throw new ArgumentOutOfRangeException(nameof(columns));
            if (_columns == columns && _points is not null) return _points;
            _points = SvgCharts.Decimate(_values, columns).AsReadOnly();
            _columns = columns;
            return _points;
        }

        private IReadOnlyList<double> Histogram()
        {
            var counts = new double[Bins];
            double width = (_hi - _lo) / Bins;
            foreach (double ms in _values)
            {
                // Обе границы видимы. Хвосты за пределами оси не прячем в крайние столбцы;
                // доля всегда считается от всех кадров, поэтому сумма может быть меньше 100 %.
                if (ms < _lo || ms > _hi) continue;
                int bin = Math.Min(Bins - 1, (int)((ms - _lo) / width));
                counts[bin]++;
            }
            for (int i = 0; i < counts.Length; i++) counts[i] = counts[i] * 100 / _values.Length;
            return Array.AsReadOnly(counts);
        }
    }
}
