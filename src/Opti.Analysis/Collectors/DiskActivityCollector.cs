using System.Runtime.Versioning;
using Opti.Core.Profile;

namespace Opti.Analysis.Collectors;

/// <summary>Общие счётчики дисков и отдельный показатель ввода-вывода процессов, включая сеть.</summary>
public sealed record DiskSample(double BusyPercent, double QueueLength, double BytesPerSec, IReadOnlyDictionary<string, double> ProcessBytesPerSec);

/// <summary>
/// Три наблюдения во время анализа. Общие счётчики не определяют нагрузку на конкретный диск
/// и не связывают её с конкретным процессом.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DiskActivityCollector : ICollector
{
    public string Name => "Нагрузка на диск";

    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
        { "_Total", "Idle", "Opti", "Opti.Dev", "opti-cli", "WmiPrvSE", "powershell", "pwsh", "dotnet", "conhost", "cmd", "nvidia-smi" };

    public void Collect(SystemProfile p)
    {
        var samples = new List<DiskSample>();
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) Thread.Sleep(1000);
            var disk = Wmi.Query("SELECT PercentDiskTime, AvgDiskQueueLength, DiskBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'").FirstOrDefault();
            var procs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Wmi.Query("SELECT Name, IODataBytesPersec FROM Win32_PerfFormattedData_PerfProc_Process WHERE IODataBytesPersec > 500000"))
            {
                var name = Normalize(r.Str("Name") ?? "");
                if (name.Length == 0 || Ignored.Contains(name)) continue;
                var io = r.Long("IODataBytesPersec");
                // Неизвестный вклад одного экземпляра делает сумму для этого имени неполной.
                procs[name] = io is >= 0 ? procs.GetValueOrDefault(name) + io.Value : double.NaN;
            }
            samples.Add(CreateSample(disk?.Long("PercentDiskTime"), disk?.Long("AvgDiskQueueLength"),
                disk?.Long("DiskBytesPersec"), procs));
        }
        p.DiskActivity = Summarize(samples);
    }

    internal static DiskSample CreateSample(long? busy, long? queue, long? rate, IReadOnlyDictionary<string, double> processes)
    {
        // В профиле нет признака частичной серии: сообщаем о неполном сборе через SystemAnalyzer.
        if (busy is not >= 0 || queue is not >= 0 || rate is not >= 0)
            throw new InvalidOperationException("Не удалось прочитать все счётчики нагрузки на диски.");
        return new DiskSample(busy.Value, queue.Value, rate.Value, processes);
    }

    /// <summary>«chrome#12» → «chrome».</summary>
    public static string Normalize(string wmiName)
    {
        int i = wmiName.IndexOf('#');
        return (i > 0 ? wmiName[..i] : wmiName).Trim();
    }

    public static DiskActivityInfo? Summarize(IReadOnlyList<DiskSample> samples)
    {
        // Исходные счётчики читаются как Int64. Не подставляем нули и не выдаём часть серии за всю.
        static bool Valid(double value) => value is >= 0 and <= long.MaxValue;
        if (samples.Count == 0 || samples.Any(s => !Valid(s.BusyPercent) || !Valid(s.QueueLength) || !Valid(s.BytesPerSec)))
            return null;
        var top = samples.SelectMany(s => s.ProcessBytesPerSec).GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => !string.IsNullOrWhiteSpace(g.Key) && g.All(kv => Valid(kv.Value)))
            .Select(g => new DiskWriter { Name = g.Key, MbPerSec = Math.Round(g.Sum(kv => kv.Value) / samples.Count / 1e6, 1) })
            .Where(w => w.MbPerSec >= 1).OrderByDescending(w => w.MbPerSec).Take(5).ToList();
        return new DiskActivityInfo
        {
            // Нормализуем каждое наблюдение отдельно: пик 300 и два нуля не означают 100 % в среднем.
            BusyPercent = Math.Round(samples.Average(s => Math.Min(100, s.BusyPercent)), 0),
            QueueLength = Math.Round(samples.Average(s => s.QueueLength), 1),
            ThroughputMBs = Math.Round(samples.Average(s => s.BytesPerSec) / 1e6, 1),
            Top = top,
        };
    }
}
