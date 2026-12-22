using System.Management;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Opti.Core.Stutter;

[assembly: InternalsVisibleTo("Opti.Tests")]

namespace Opti.Analysis.Collectors;

/// <summary>Секундные счётчики Windows. Сбой одного запроса не обнуляет остальные показатели.</summary>
[SupportedOSPlatform("windows")]
public sealed class WmiStutterSampler : IStutterSampler
{
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
        { "_Total", "Idle", "Opti", "Opti.Dev", "opti-cli", "WmiPrvSE", "powershell", "pwsh", "dotnet", "System" };

    private readonly int _cores;
    private readonly Func<(long? Cpu, long? Dpc, long? Interrupt)> _cpu;
    private readonly Func<(long? Pages, long? Available)> _memory;
    private readonly Func<(long? Busy, long? Queue)> _disk;
    private readonly Func<IEnumerable<(string? Name, long? Cpu, long? Io)>> _processes;

    public WmiStutterSampler() : this(Environment.ProcessorCount,
        () =>
        {
            using var row = Wmi.Query("SELECT PercentProcessorTime, PercentDPCTime, PercentInterruptTime FROM Win32_PerfFormattedData_PerfOS_Processor WHERE Name='_Total'").FirstOrDefault();
            return (Value(row, "PercentProcessorTime"), Value(row, "PercentDPCTime"), Value(row, "PercentInterruptTime"));
        },
        () =>
        {
            using var row = Wmi.Query("SELECT PagesPersec, AvailableMBytes FROM Win32_PerfFormattedData_PerfOS_Memory").FirstOrDefault();
            return (Value(row, "PagesPersec"), Value(row, "AvailableMBytes"));
        },
        () =>
        {
            using var row = Wmi.Query("SELECT PercentDiskTime, AvgDiskQueueLength FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'").FirstOrDefault();
            return (Value(row, "PercentDiskTime"), Value(row, "AvgDiskQueueLength"));
        }, ReadProcesses) { }

    internal WmiStutterSampler(int cores, Func<(long?, long?, long?)> cpu, Func<(long?, long?)> memory,
        Func<(long?, long?)> disk, Func<IEnumerable<(string?, long?, long?)>> processes) =>
        (_cores, _cpu, _memory, _disk, _processes) = (Math.Max(1, cores), cpu, memory, disk, processes);

    private static long? Value(ManagementBaseObject? row, string field)
    {
        try { return row?.Long(field); }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException) { return null; }
    }

    private static IEnumerable<(string?, long?, long?)> ReadProcesses()
    {
        foreach (var row in Wmi.Query("SELECT Name, PercentProcessorTime, IODataBytesPersec FROM Win32_PerfFormattedData_PerfProc_Process"))
        {
            using (row) yield return (row.Str("Name"), Value(row, "PercentProcessorTime"), Value(row, "IODataBytesPersec"));
        }
    }

    private static T Read<T>(Func<T> query) where T : struct
    {
        try { return query(); }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException
            or InvalidOperationException or TimeoutException or IOException or System.Security.SecurityException)
        {
            return default; // Поля всех возвращаемых кортежей допускают null.
        }
    }

    public StutterSample Sample()
    {
        var cpu = Read(_cpu);
        var mem = Read(_memory);
        var disk = Read(_disk);
        var top = Read(TopProcesses);
        static double? Percent(long? value) => value is >= 0 and <= 100 ? value : null;
        var usage = Percent(cpu.Cpu);
        double? busy = disk.Busy is >= 0 ? Math.Min(100, disk.Busy.Value) : null;
        return new StutterSample(
            usage, Percent(cpu.Dpc), Percent(cpu.Interrupt), busy,
            disk.Queue is >= 0 ? disk.Queue : null, mem.Pages is >= 0 ? mem.Pages : null,
            mem.Available is >= 0 ? mem.Available : null,
            usage is not null ? top.Cpu : null, top.Percent,
            busy is not null && disk.Queue is >= 0 ? top.Io : null, top.MBps);
    }

    private (string? Cpu, double? Percent, string? Io, double? MBps) TopProcesses()
    {
        // При одинаковом максимуме у разных имён число известно, но единого лидера нет.
        // Сравниваем исходные счётчики до округления и независимо для ЦП и ввода-вывода.
        static void Rank(string name, long value, ref string? leader, ref long peak)
        {
            if (value > peak) (leader, peak) = (name, value);
            else if (value == peak && !name.Equals(leader, StringComparison.OrdinalIgnoreCase)) leader = null;
        }

        string? cpu = null, io = null;
        long maxCpu = 0, maxIo = 0;
        bool seen = false, cpuKnown = true, ioKnown = true;
        foreach (var row in _processes())
        {
            var name = DiskActivityCollector.Normalize(row.Name ?? "");
            if (Ignored.Contains(name)) continue;
            if (name.Length == 0) return default;
            seen = true;
            // Если недоступен хотя бы один кандидат, нельзя назвать победителя по этому показателю.
            if (row.Cpu is not >= 0 || row.Cpu > 100L * _cores) cpuKnown = false;
            else Rank(name, row.Cpu.Value, ref cpu, ref maxCpu);
            if (row.Io is not >= 0) ioKnown = false;
            else Rank(name, row.Io.Value, ref io, ref maxIo);
        }
        if (!seen) return default;
        return (cpuKnown ? cpu : null, cpuKnown ? Math.Round((double)maxCpu / _cores, 1) : null,
            ioKnown ? io : null, ioKnown ? Math.Round(maxIo / 1e6, 1) : null);
    }
}
