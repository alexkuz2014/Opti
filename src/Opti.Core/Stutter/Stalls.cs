namespace Opti.Core.Stutter;

/// <summary>Паузы между отметками тестового потока. Длительность кадра игры не измеряется.</summary>
public sealed class StallSummary
{
    public double Seconds { get; set; }
    /// <summary>Пауз тестового потока на 4 мс и дольше.</summary>
    public int Over4Ms { get; set; }
    /// <summary>Пауз тестового потока на 16 мс и дольше.</summary>
    public int Over16Ms { get; set; }
    public double MaxMs { get; set; }
    /// <summary>Секунды от начала проверки, когда случились самые длинные замирания.</summary>
    public List<(double AtSec, double Ms)> Worst { get; set; } = new();

    // Только для сопоставления в текущем запуске. Округлённые Worst не дают общей
    // шкалы времени с опросами и не содержат всех пауз. Сырые метки не сериализуем.
    internal long Frequency { get; init; }
    internal (long Start, long End)[] Pauses { get; init; } = [];
}

public interface IStallProbe
{
    /// <summary>Наблюдает указанное время; отмена прерывает наблюдение и возвращает то, что накоплено.</summary>
    StallSummary Run(TimeSpan duration, CancellationToken ct);
}

/// <summary>
/// Считает паузы между последовательными отметками времени. Отдельный от потока класс, чтобы проверяться без Windows:
/// по одной паузе нельзя определить её причину или доказать, что остановились другие потоки.
/// </summary>
public sealed class StallTracker
{
    private readonly long _freq;
    private readonly double _minMs;
    private long _last, _start;
    private bool _started;
    private const int MaxTimedPauses = 4096;
    private readonly List<(long Start, long End)> _pauses = [];
    private readonly (long Start, double Ms)[] _worst = new (long, double)[5];
    public int Over4Ms { get; private set; }
    public int Over16Ms { get; private set; }
    public double MaxMs { get; private set; }

    public StallTracker(long ticksPerSecond, double minRecordMs = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerSecond);
        if (minRecordMs < 0 || !double.IsFinite(minRecordMs)) throw new ArgumentOutOfRangeException(nameof(minRecordMs));
        _freq = ticksPerSecond;
        _minMs = minRecordMs;
    }

    /// <summary>Начало наблюдения или возврат после намеренной паузы (сна): сам сон не учитываем.</summary>
    public void Skip(long now)
    {
        if (!_started) { _start = now; _started = true; }
        _last = now;
    }

    public void Observe(long now)
    {
        if (!_started) { Skip(now); return; }
        if (now <= _last) return;
        double ms = (now - _last) * 1000.0 / _freq;
        if (ms >= _minMs)
        {
            if (ms >= 4)
            {
                if (_pauses.Count < MaxTimedPauses) _pauses.Add((_last, now));
                Over4Ms++;
            }
            if (ms >= 16) Over16Ms++;
            MaxMs = Math.Max(MaxMs, ms);
            // Пять самых длинных пауз, при равенстве сохраняем первые. Не копим
            // неограниченный список и не сортируем его после долгого наблюдения.
            if (ms > _worst[^1].Ms)
            {
                int i = _worst.Length - 1;
                while (i > 0 && _worst[i - 1].Ms < ms)
                {
                    _worst[i] = _worst[i - 1];
                    i--;
                }
                _worst[i] = (_last, ms);
            }
        }
        _last = now;
    }

    public StallSummary Summary(double seconds) => new()
    {
        Seconds = seconds, Over4Ms = Over4Ms, Over16Ms = Over16Ms, MaxMs = Math.Round(MaxMs, 1),
        Worst = _worst.Where(x => x.Ms > 0).OrderBy(x => x.Start)
            .Select(x => (Math.Round((x.Start - _start) / (double)_freq, 1), Math.Round(x.Ms, 1))).ToList(),
        Frequency = _freq,
        Pauses = Over4Ms == _pauses.Count ? _pauses.ToArray() : [],
    };
}
