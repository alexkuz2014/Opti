using System.Diagnostics;
using System.Runtime.InteropServices;
using Opti.Core.Stutter;

namespace Opti.Measure.Capture;

/// <summary>
/// Измеряет паузы в работе тестового потока. Короткие циклы наблюдения чередуются со сном.
/// События во время сна не измеряются. Права администратора не нужны.
/// </summary>
public sealed class SpinStallProbe : IStallProbe
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    public StallSummary Run(TimeSpan duration, CancellationToken ct)
    {
        if (duration <= TimeSpan.Zero || ct.IsCancellationRequested) return new StallSummary();
        var clock = TimeProvider.System;
        var tracker = new StallTracker(clock.TimestampFrequency);
        bool fine = false;
        if (OperatingSystem.IsWindows()) { try { fine = timeBeginPeriod(1) == 0; } catch { } }
        try
        {
            var sw = Stopwatch.StartNew();
            var worker = new Thread(() =>
            {
                while (sw.Elapsed < duration && !ct.IsCancellationRequested)
                {
                    ObserveBurst(tracker, clock);
                    Thread.Sleep(1);
                }
            }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Opti stall probe" };
            worker.Start();
            worker.Join();
            return tracker.Summary(sw.Elapsed.TotalSeconds);
        }
        finally
        {
            if (fine) { try { timeEndPeriod(1); } catch { } }
        }
    }

    internal static void ObserveBurst(StallTracker tracker, TimeProvider clock)
    {
        long spin = Math.Max(1, clock.TimestampFrequency / 2000); // 0,5 мс
        long begin = clock.GetTimestamp();
        tracker.Skip(begin);
        long now;
        do
        {
            // Пауза может закончиться уже за границей цикла. Сначала учитываем отметку,
            // затем по ней же решаем, пора ли спать. Вторая отметка здесь потеряла бы паузу.
            now = clock.GetTimestamp();
            tracker.Observe(now);
        } while (now - begin < spin);
    }
}
