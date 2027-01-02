using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

[SupportedOSPlatform("windows")]
public sealed class DeviceCollector : ICollector
{
    public string Name => "Устройство";
    private static readonly int[] LaptopChassis = { 8, 9, 10, 11, 12, 14, 18, 21, 30, 31, 32 };

    public void Collect(SystemProfile p)
    {
        Classify(p, () => ReadFormFactor(p));

        var bios = Wmi.Query("SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS").FirstOrDefault();
        p.Device.BiosVersion = bios?.Str("SMBIOSBIOSVersion");
        p.Device.BiosDate = bios?.Date("ReleaseDate");

        var id = $"{p.Device.Manufacturer} {p.Device.Model}".ToLowerInvariant();
        p.Device.IsVirtualMachine = id.Contains("virtual") || id.Contains("vmware") || id.Contains("qemu") || id.Contains("virtualbox") || id.Contains("kvm");
    }

    internal readonly record struct FormFactor(long? SystemType, ushort[]? Chassis, bool? Lid, bool HasBattery,
        bool NoBatteryConfirmed, bool Unique);

    private static FormFactor ReadFormFactor(SystemProfile p)
    {
        var systems = Wmi.Query("SELECT Manufacturer, Model, PCSystemType, HypervisorPresent FROM Win32_ComputerSystem");
        var cs = systems.FirstOrDefault();
        p.Device.Manufacturer = cs?.Str("Manufacturer");
        p.Device.Model = cs?.Str("Model");
        p.Security.HypervisorPresent = cs?.Bool("HypervisorPresent");

        var enclosures = Wmi.Query("SELECT ChassisTypes FROM Win32_SystemEnclosure");
        var chassis = enclosures.FirstOrDefault()?["ChassisTypes"] as ushort[];
        var systemType = cs?.Long("PCSystemType");
        var (lid, _) = PowerNative.GetCapabilities();
        var (_, hasBattery, _) = PowerNative.GetStatus(out bool absent);
        hasBattery = hasBattery || Wmi.Query("SELECT Name FROM Win32_Battery").Count > 0;
        return new(systemType, chassis, lid, hasBattery, absent, systems.Count == 1 && enclosures.Count == 1);
    }

    internal static void Classify(SystemProfile p, Func<FormFactor> read)
    {
        // Если чтение прервётся, два false по умолчанию не разрешают настройки только для настольного ПК.
        p.Device.FormFactorUnverified = true;
        var data = read();
        p.Device.HasBattery = data.HasBattery;
        p.Device.IsLaptop = data.Chassis?.Any(t => LaptopChassis.Contains(t)) == true || data.SystemType == 2
            || (data.Lid == true && data.HasBattery);
        bool desktop = data.Unique && data.SystemType == 1 && data.Lid == false && data.NoBatteryConfirmed
            && data.Chassis is [3 or 4 or 5 or 6 or 7 or 13 or 15 or 35 or 36];
        p.Device.FormFactorUnverified = !p.Device.IsLaptop && !p.Device.HasBattery && !desktop;
    }
}

[SupportedOSPlatform("windows")]
public sealed class OsCollector : ICollector
{
    public string Name => "Windows";
    private const string Cv = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    private static readonly (string Marker, string Name)[] KnownMods =
    {
        ("revios", "ReviOS"), ("revision", "ReviOS"), ("atlasos", "AtlasOS"), ("atlas", "AtlasOS"),
        ("ghost spectre", "Ghost Spectre"), ("tiny11", "tiny11"), ("x-lite", "X-Lite"), ("kernelos", "KernelOS"), ("ameliorated", "AME"),
    };

    public void Collect(SystemProfile p)
    {
        p.Os.Build = int.TryParse(Reg.Str(Cv, "CurrentBuildNumber"), out var b) ? b : Environment.OSVersion.Version.Build;
        p.Os.Ubr = Reg.Int(Cv, "UBR") ?? 0;
        p.Os.Edition = Reg.Str(Cv, "EditionID");
        p.Os.DisplayVersion = Reg.Str(Cv, "DisplayVersion") ?? Reg.Str(Cv, "ReleaseId");
        var product = Reg.Str(Cv, "ProductName") ?? "Windows";
        // ProductName в Windows 11 по-прежнему «Windows 10 …»
        p.Os.ProductName = p.Os.IsWindows11 ? product.Replace("Windows 10", "Windows 11") : product;
        p.Os.ModifiedBuild = DetectModifiedBuild();
    }

    private static string? DetectModifiedBuild()
    {
        var clues = new List<string?>
        {
            Reg.Str(Cv, "RegisteredOrganization"),
            Reg.Str(Cv, "RegisteredOwner"),
            Reg.Str(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OEMInformation", "Manufacturer"),
            Reg.Str(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OEMInformation", "Model"),
            Reg.Str(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OEMInformation", "SupportURL"),
        };
        try
        {
            var bcd = ProcessRunner.Instance.RunConsoleUtf8("bcdedit /enum {current}");
            var m = Regex.Match(bcd.StdOut, @"^description\s+(.+)$", RegexOptions.Multiline);
            if (m.Success) clues.Add(m.Groups[1].Value);
        }
        catch { /* bcdedit без прав администратора недоступен */ }
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (Directory.Exists(Path.Combine(win, "AtlasModules"))) return "AtlasOS";
        foreach (var c in clues.Where(c => !string.IsNullOrWhiteSpace(c)))
            foreach (var (marker, name) in KnownMods)
                if (c!.Contains(marker, StringComparison.OrdinalIgnoreCase)) return name;
        return null;
    }
}

[SupportedOSPlatform("windows")]
public sealed class CpuCollector : ICollector
{
    public string Name => "Процессор";

    public void Collect(SystemProfile p)
    {
        p.Cpu.Cores = p.Cpu.Threads = 0;
        var cpus = Wmi.Query("SELECT DeviceID, Name, Manufacturer, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, CurrentClockSpeed FROM Win32_Processor");
        MergeTopology(p, cpus.Select(c => (c.Str("DeviceID"), c.Long("NumberOfCores"), c.Long("NumberOfLogicalProcessors"))).ToArray());
        var first = cpus.FirstOrDefault();
        if (first is null) return;
        p.Cpu.Name = first.Str("Name");
        var man = first.Str("Manufacturer") ?? "";
        p.Cpu.Vendor = man.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? CpuVendor.Intel
                     : man.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? CpuVendor.Amd : CpuVendor.Other;
        p.Cpu.MaxClockMhz = (int)(first.Long("MaxClockSpeed") ?? 0);
        p.Cpu.CurrentClockMhz = (int?)first.Long("CurrentClockSpeed");
        var perf = Wmi.Query("SELECT PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'").FirstOrDefault();
        p.Cpu.PerformancePercent = perf?.Long("PercentProcessorPerformance");
    }

    internal static void MergeTopology(SystemProfile p, IReadOnlyList<(string? DeviceId, long? Cores, long? Logical)> rows)
    {
        // Win32_Processor сообщает числа по экземпляру. При нескольких строках
        // DeviceID нужен только для проверки уникальности, в профиль его не записываем.
        bool distinct = rows.Count == 1 || (rows.Count > 1 && rows.All(r => !string.IsNullOrWhiteSpace(r.DeviceId))
            && rows.Select(r => r.DeviceId!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == rows.Count);
        p.Cpu.Cores = distinct ? Total(rows.Select(r => r.Cores)) : 0;
        p.Cpu.Threads = distinct ? Total(rows.Select(r => r.Logical)) : 0;
        if (p.Cpu.Cores == 0 || p.Cpu.Threads == 0)
            p.CollectorErrors.Add("Процессор: не удалось подтвердить общее число ядер или логических процессоров по данным Windows.");

        static int Total(IEnumerable<long?> counts)
        {
            int sum = 0;
            foreach (var count in counts)
            {
                if (count is not { } value || value <= 0 || value > int.MaxValue - sum) return 0;
                sum += (int)value;
            }
            return sum;
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed class GpuDisplayCollector : ICollector
{
    public string Name => "Видеокарты и экраны";

    public void Collect(SystemProfile p)
    {
        var adapters = DxgiNative.GetAdapters();
        var wmi = Wmi.Query("SELECT Name, DriverVersion, DriverDate, PNPDeviceID, AdapterCompatibility FROM Win32_VideoController");
        var outputToAdapter = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var a in adapters.GroupBy(a => a.Luid).Select(g => g.First()))
        {
            var vendor = GpuClassifier.Vendor(a.VendorId, a.Name);
            var w = wmi.FirstOrDefault(x => string.Equals(x.Str("Name"), a.Name, StringComparison.OrdinalIgnoreCase));
            var gpu = new GpuInfo
            {
                Name = a.Name,
                Vendor = vendor,
                DedicatedVramMb = a.DedicatedVramMb,
                IsSoftware = a.IsSoftware || a.VendorId == 0x1414,
                IsIntegrated = !a.IsSoftware && GpuClassifier.IsIntegrated(vendor, a.Name, a.DedicatedVramMb),
                DrivesDisplay = a.OutputDeviceNames.Count > 0,
                Luid = a.Luid,
                DriverVersion = w?.Str("DriverVersion"),
                DriverDate = w?.Date("DriverDate"),
                PnpDeviceId = w?.Str("PNPDeviceID"),
            };
            if (gpu.IsSoftware) continue;
            p.Gpus.Add(gpu);
            foreach (var o in a.OutputDeviceNames) outputToAdapter[o] = a.Name;

            // HAGS — глобальная настройка; поддержка есть, если её заявляет хотя бы один адаптер.
            if (HagsNative.Query(a.Luid) is { } hags)
            {
                if (hags.Supported) { p.Graphics.HagsSupported = true; p.Graphics.HagsEnabled = hags.Enabled; }
                else p.Graphics.HagsSupported ??= false;
            }
        }

        // Видеокарты на «Базовом видеоадаптере Майкрософт»: DXGI показывает их как адаптер Microsoft — берём из WMI
        foreach (var w in wmi)
        {
            var pnp = w.Str("PNPDeviceID") ?? "";
            var name = w.Str("Name") ?? "";
            var compat = w.Str("AdapterCompatibility") ?? "";
            bool basic = name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) || name.Contains("Базовый видеоадаптер", StringComparison.OrdinalIgnoreCase)
                         || compat.Contains("Standard display types", StringComparison.OrdinalIgnoreCase) || compat.Contains("Стандартные видеоадаптеры", StringComparison.OrdinalIgnoreCase);
            if (!basic || !pnp.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) continue;
            var vendor = GpuClassifier.VendorFromPnp(pnp);
            p.Gpus.Add(new GpuInfo
            {
                Name = name, Vendor = vendor, UsingBasicDriver = true, PnpDeviceId = pnp,
                DriverVersion = w.Str("DriverVersion"), DriverDate = w.Date("DriverDate"),
                IsIntegrated = vendor == GpuVendor.Intel, DrivesDisplay = true,
            });
        }

        var targets = DisplayNative.GetTargets();
        foreach (var d in DisplayNative.GetDisplays())
        {
            var refreshPathBefore = DisplayNative.GetSingleActivePathToken(d.DeviceName);
            var mode = DisplayNative.GetCurrentMode(d.DeviceName);
            if (mode is null) continue;
            var modes = DisplayNative.GetModes(d.DeviceName);
            var display = DisplayRefreshObservation.FromModes(d.DeviceName, mode, modes, DisplayNative.GetCurrentMode(d.DeviceName));
            display.CaptureLocalRefreshPathToken(refreshPathBefore, DisplayNative.GetSingleActivePathToken(d.DeviceName));
            var t = targets.FirstOrDefault(x => string.Equals(x.GdiDeviceName, d.DeviceName, StringComparison.OrdinalIgnoreCase));
            display.FriendlyName = t?.FriendlyName;
            display.IsPrimary = d.IsPrimary;
            display.IsInternal = t?.IsInternal;
            display.HdrEnabled = t?.HdrEnabled;
            display.AdapterName = outputToAdapter.GetValueOrDefault(d.DeviceName) ?? d.AdapterName;
            p.Displays.Add(display);
        }

        var igpu = p.IntegratedGpu;
        var dgpu = p.DiscreteGpu;
        p.Hybrid.IsHybrid = igpu is not null && dgpu is not null;
        if (p.Hybrid.IsHybrid)
        {
            var internalDisplay = p.Displays.FirstOrDefault(x => x.IsInternal == true);
            if (internalDisplay is not null)
            {
                bool onIgpu = string.Equals(internalDisplay.AdapterName, igpu!.Name, StringComparison.OrdinalIgnoreCase);
                p.Hybrid.InternalDisplayOnIntegrated = onIgpu;
                // Встроенный экран на dGPU в гибридном ноутбуке возможен только через MUX.
                if (!onIgpu && string.Equals(internalDisplay.AdapterName, dgpu!.Name, StringComparison.OrdinalIgnoreCase))
                    p.Hybrid.HasMux = true;
            }
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed partial class MemoryCollector : ICollector
{
    public string Name => "Память";

    public void Collect(SystemProfile p)
    {
        ReadPressure(p, ReadCurrentPressure, () =>
        {
            using var os = Wmi.Query("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem").SingleOrDefault();
            return (os?.Long("TotalVisibleMemorySize"), os?.Long("FreePhysicalMemory"));
        });

        // A separate bounded read of process counters, not a reconstruction from WorkingSet64 or private commit.
        p.Memory.TopConsumers = [];
        p.Memory.ProcessMemory = ProcessMemoryCollector.Collect(() => OperatingSystem.IsWindows()
            ? ProcessMemoryNative.ReadSnapshot(p.Os.Build, p.Os.Ubr) : null, TimeProvider.System);

        var channels = new HashSet<string>();
        foreach (var m in Wmi.Query("SELECT Capacity, Speed, ConfiguredClockSpeed, DeviceLocator, BankLabel, PartNumber, Manufacturer FROM Win32_PhysicalMemory"))
        {
            var mod = new MemoryModule
            {
                CapacityMb = (m.Long("Capacity") ?? 0) / (1024 * 1024),
                RatedSpeed = (int)(m.Long("Speed") ?? 0),
                ConfiguredSpeed = (int)(m.Long("ConfiguredClockSpeed") ?? 0),
                Slot = m.Str("DeviceLocator"),
                PartNumber = m.Str("PartNumber"),
                Manufacturer = m.Str("Manufacturer"),
            };
            p.Memory.Modules.Add(mod);
            var ch = ChannelOf(m.Str("DeviceLocator")) ?? ChannelOf(m.Str("BankLabel"));
            if (ch is not null) channels.Add(ch);
        }
        p.Memory.ChannelsPopulated = channels.Count > 0 && channels.Count <= p.Memory.Modules.Count ? channels.Count : null;
        p.Memory.TotalSlots = (int?)Wmi.Query("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray").Sum(a => a.Long("MemoryDevices") ?? 0);


    }

    /// <summary>Один локальный замер, без новых запросов WMI и без изменения настроек.</summary>
    public static MemoryPressureSnapshot? ReadCurrentPressure() =>
        ReadPressureSnapshot(MemoryNative.ReadPerformance, TimeProvider.System);

    internal static MemoryPressureSnapshot? ReadPressureSnapshot(Func<MemoryPerformanceReading?> query, TimeProvider clock)
    {
        try
        {
            return query() is { } reading ? new MemoryPressureSnapshot(clock.GetUtcNow(),
                reading.PhysicalTotalBytes, reading.PhysicalAvailableBytes, reading.CommitTotalBytes, reading.CommitLimitBytes)
                {
                    CommitPeakBytes = reading.CommitPeakBytes, SystemCacheBytes = reading.SystemCacheBytes,
                    KernelPagedBytes = reading.KernelPagedBytes, KernelNonpagedBytes = reading.KernelNonpagedBytes,
                }
                : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    internal static void ReadPressure(SystemProfile p, Func<MemoryPressureSnapshot?> query,
        Func<(long? TotalKb, long? FreeKb)> fallback)
    {
        const long mib = 1024 * 1024;
        p.Memory.Pressure = query();
        if (p.Memory.Pressure is { PhysicalAvailablePercent: not null } reading)
        {
            p.Memory.TotalMb = reading.PhysicalTotalBytes!.Value / mib;
            p.Memory.AvailableMb = reading.PhysicalAvailableBytes!.Value / mib;
            return;
        }

        ReadAvailability(p, fallback);
        if (p.Memory.TotalMb <= 0 && p.Memory.Pressure?.PhysicalTotalBytes is > 0 and var physical)
            p.Memory.TotalMb = physical / mib;
    }

    internal static void ReadAvailability(SystemProfile p, Func<(long? TotalKb, long? FreeKb)> query)
    {
        p.Memory.TotalMb = 0;
        p.Memory.AvailableMb = null;
        try
        {
            var (total, free) = query();
            if (total is >= 1024)
            {
                p.Memory.TotalMb = total.Value / 1024;
                // Сверяем исходные КБ до округления: -1 и объём сверх общего не становятся замерами.
                if (free is >= 0 && free <= total)
                {
                    p.Memory.AvailableMb = free.Value / 1024;
                    return;
                }
            }
            p.CollectorErrors.Add("Память: недостаточно данных Windows для расчёта доли доступной ОЗУ.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            p.CollectorErrors.Add($"Память: не удалось проверить доступный объём ({ex.GetType().Name}).");
        }
    }

    public static string? ChannelOf(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var m = ChannelRegex().Match(label);
        if (!m.Success) return null;
        var g = m.Groups[1].Success ? m.Groups[1] : m.Groups[2];
        return g.Value.ToUpperInvariant();
    }

    // «ChannelA-DIMM0», «P0 CHANNEL A», «DIMM_A1», «DIMM A2»
    [GeneratedRegex(@"channel\s*([a-h])(?![a-z])|dimm[_\s]?([a-h])\d", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelRegex();
}
