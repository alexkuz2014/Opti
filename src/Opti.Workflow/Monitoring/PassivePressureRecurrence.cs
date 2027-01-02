namespace Opti.Workflow.Monitoring;

public enum PassivePressureRecurrenceState { RepeatedAcrossWindows, LastCoveredWindowNotConfirmed }

/// <summary>Ephemeral trailing-window aggregate, not a diagnosis, event trace or action receipt.
/// A window signal describes only its covered minute subsets, not the entire five minutes.</summary>
public sealed record PassivePressureRecurrence(PassivePressureRecurrenceState State, CongestionSignalKind Kind,
    int ConsecutiveWindows, DateTimeOffset LatestWindowEndedUtc)
{
    public bool CanAuthorizeAction => false;
    public bool CanClaimCause => false;
    public bool HasTargetFrameEvidence => false;
    public string Summary
    {
        get
        {
            string signal = Kind switch
            {
                CongestionSignalKind.RepeatedReadMemoryPressure => "давление памяти, ввод страниц и задержка чтения",
                CongestionSignalKind.RepeatedCpuMemoryPressure => "совместная нагрузка ЦП и памяти",
                _ => "давление ОЗУ/commit",
            };
            return State == PassivePressureRecurrenceState.RepeatedAcrossWindows
                ? $"В {ConsecutiveWindows} последних последовательных фоновых окнах повторился признак: {signal}. Причина не доказана."
                : $"После {ConsecutiveWindows} последовательных окон последний покрытый замер не подтвердил повторение: {signal}. Это не доказательство улучшения.";
        }
    }
}

/// <summary>Consumes existing qualified minute summaries only. Tracks at most the last
/// three contiguous accepted system windows; gaps, invalid reads and pause break custody.</summary>
internal sealed class PassivePressureRecurrenceTracker
{
    private static readonly CongestionSignalKind[] Kinds =
    [CongestionSignalKind.RepeatedReadMemoryPressure, CongestionSignalKind.RepeatedCpuMemoryPressure, CongestionSignalKind.RepeatedMemoryPressure];
    private readonly int[] _streaks = new int[Kinds.Length];
    internal PassivePressureRecurrence? Current { get; private set; }
    internal void Reset() { Array.Clear(_streaks); Current = null; }

    internal void Observe(FlightRecorderWindowSummary window, bool contiguous)
    {
        if (!contiguous) Reset();
        Current = null;
        if (window.Congestion is not { Coverage: CongestionCoverage.Covered, Minutes.Count: >= 2 } congestion)
        { Reset(); return; }
        PassivePressureRecurrence? notConfirmed = null;
        for (int i = 0; i < Kinds.Length; i++)
        {
            var kind = Kinds[i];
            // Absence of the disk signal is meaningful only if the optional
            // read context itself covered both concluding minute subsets.
            bool covered = kind != CongestionSignalKind.RepeatedReadMemoryPressure ||
                CoveredRead(congestion.Minutes![^2]) && CoveredRead(congestion.Minutes[^1]);
            int previous = _streaks[i];
            if (!covered) { _streaks[i] = 0; continue; }
            if (congestion.Signals.Any(s => s.Kind == kind))
            {
                _streaks[i] = Math.Min(3, previous + 1);
                if (_streaks[i] >= 2 && Current is null)
                    Current = new(PassivePressureRecurrenceState.RepeatedAcrossWindows, kind, _streaks[i], window.EndedUtc);
            }
            else
            {
                _streaks[i] = 0;
                if (previous >= 2 && notConfirmed is null)
                    notConfirmed = new(PassivePressureRecurrenceState.LastCoveredWindowNotConfirmed, kind, previous, window.EndedUtc);
            }
        }
        Current ??= notConfirmed;
    }
    private static bool CoveredRead(CongestionMinute minute) => minute.ReadContextSlots >= 10 &&
        (minute.ActiveReadSlots == 0 || minute.ActiveReadLatencySlots * 100 >= minute.ActiveReadSlots * 80);
}
