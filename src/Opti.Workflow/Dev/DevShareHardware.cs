using Opti.Core.Profile;

namespace Opti.Workflow.Dev;

// Internal typed projection; no model/description/identifier strings from a machine are retained.
internal enum ReportedFormFactor { Unknown, Laptop, BatteryDevice, Desktop, VirtualMachine }
internal enum ReportedCpuFamily { Unknown, IntelCoreI3, IntelCoreI5, IntelCoreI7, IntelCoreI9, IntelCoreUltra,
    IntelCore, IntelXeon, IntelPentium, IntelCeleron, AmdRyzen3, AmdRyzen5, AmdRyzen7, AmdRyzen9, AmdRyzen, AmdThreadripper, AmdEpyc }
internal enum ReportedGpuFamily { Unknown, NvidiaGeForceRtx20, NvidiaGeForceRtx30, NvidiaGeForceRtx40, NvidiaGeForceRtx50,
    NvidiaGeForceRtx, NvidiaGeForceGtx, NvidiaWorkstation, AmdRadeonRx, AmdRadeonGraphics, AmdRadeonPro, IntelArc, IntelUhd, IntelHd, IntelIris, BasicDisplay }
internal enum ReportedDiskHealth { Healthy, Warning, Unhealthy }
internal sealed record SafeCpu(CpuVendor Vendor, ReportedCpuFamily Family, int? Cores, int? LogicalProcessors,
    int? MaxClockMhz, int? CurrentClockMhz, double? PerformancePercent);
internal sealed record SafeGpu(int Ordinal, GpuVendor Vendor, ReportedGpuFamily Family, long? DedicatedVramMiB,
    bool? ReportedIntegrated, bool SoftwareAdapter, bool BasicDriverReported, bool? ReportedDrivesDisplay, SafeDriverVersion? DriverVersion);
internal sealed record SafeDriverVersion(int Major, int Minor, int? Build, int? Revision);
internal sealed record SafeDisplay(int Ordinal, int? Width, int? Height, int? RefreshHz, int? MaxRefreshAtResolutionHz,
    bool IsPrimary, bool? IsInternal, bool? HdrEnabled, bool? VrrSupported,
    int? CompatibleModeBitsPerPixel, bool LocalModeEnumerationObserved);
internal sealed record SafeMemory(long? TotalMiB, long? AvailableMiB, double? ReportedCommitUsedPercent,
    int? ModuleRows, int? ChannelsReported, int? TotalSlots, int? MinConfiguredMtS, int? MaxConfiguredMtS,
    int? MinRatedMtS, int? MaxRatedMtS, bool? PageFileDisabled);
internal sealed record SafeDisk(int Ordinal, DiskMediaType MediaType, ReportedDiskHealth? Health, bool IsSystem,
    bool? TrimEnabled, int? WearPercent, int? TemperatureC);
internal sealed record SafeStorage(IReadOnlyList<SafeDisk>? Disks, double? ReportedSystemVolumeGb, double? ReportedSystemVolumeAvailableGb);
internal sealed record SafeNetworkAdapter(int Ordinal, NetAdapterKind Kind, bool ReportedUp, long? LinkSpeedMbps, int? WifiSignalPercent);
internal sealed record SafeCapabilities(bool? OnAcPower, bool? ModernStandby, int? BatteryHealthPercent, int? AcMaxProcessorState,
    bool? HagsSupported, bool? HagsEnabled, bool? GameModeEnabled, bool? GameDvrEnabled, bool? WindowedOptimizationsEnabled,
    bool? VrrOptimizationsEnabled, bool? ReportedResizableBarEnabled, int? ReportedBar1MiB, int? PcieWidthCurrent, int? PcieWidthMax,
    bool? HybridReported, bool? ReportedMuxAvailable, bool? InternalDisplayOnIntegrated, bool? PendingReboot,
    double? CpuTempC, double? GpuTempC, bool? ThrottleObserved, double? WarmestAcpiZoneC, bool? BatteryPresentReported, int? BatteryChargePercent);
internal sealed record SafeHardware(ReportedFormFactor FormFactor, int? OsBuild, int? OsUpdateBuildRevision, SafeCpu? Cpu,
    IReadOnlyList<SafeGpu>? Gpus, SafeMemory? Memory, IReadOnlyList<SafeDisplay>? Displays, SafeStorage Storage,
    SafeCapabilities Capabilities, IReadOnlyList<SafeNetworkAdapter>? NetworkAdapters, bool InventoryLimitReached);

internal static class DevShareHardware
{
    const int MaxGpus = 16, MaxDisplays = 16, MaxDisks = 64, MaxModules = 64, MaxNetworkAdapters = 32;
    const long MaxMemoryMiB = 16 * 1024 * 1024;
    internal static SafeHardware Build(SystemProfile p, bool deviceCollectorReportedSuccess)
    {
        var gpuRows = Project(p.Gpus, MaxGpus, Gpu);
        var displays = Project(p.Displays, MaxDisplays, Display);
        var disks = Project(p.Disks, MaxDisks, Disk);
        var net = Project(p.Network, MaxNetworkAdapters, Net);
        bool limit = TooMany(p.Gpus, MaxGpus) || TooMany(p.Displays, MaxDisplays) || TooMany(p.Disks, MaxDisks)
            || TooMany(p.Memory?.Modules, MaxModules) || TooMany(p.Network, MaxNetworkAdapters);
        var device = p.Device;
        var form = device is null ? ReportedFormFactor.Unknown : device.IsVirtualMachine ? ReportedFormFactor.VirtualMachine
            : device.FormFactorUnverified ? ReportedFormFactor.Unknown : device.IsLaptop ? ReportedFormFactor.Laptop
            : device.HasBattery ? ReportedFormFactor.BatteryDevice : deviceCollectorReportedSuccess ? ReportedFormFactor.Desktop : ReportedFormFactor.Unknown;
        return new(form, Positive(p.Os?.Build, 1_000_000), p.Os?.Build > 0 ? Positive(p.Os.Ubr, 1_000_000) : null,
            Cpu(p.Cpu), gpuRows, Memory(p.Memory), displays, Storage(p.Disks, disks), Capabilities(p), net, limit);
    }

    private static bool TooMany<T>(IReadOnlyList<T>? list, int limit) => list is not null && list.Count > limit;
    private static IReadOnlyList<TResult>? Project<T, TResult>(IReadOnlyList<T>? list, int limit, Func<T, int, TResult> make) where T : class
    {
        if (list is null || list.Count == 0 || list.Count > limit || list.Any(row => row is null)) return null;
        return list.Select((row, i) => make(row, i + 1)).ToArray();
    }
    private static int? Positive(int? value, int max) => value is > 0 && value <= max ? value : null;
    private static long? Positive(long? value, long max) => value is > 0 && value <= max ? value : null;
    private static int? Percent(int? value) => value is >= 0 and <= 100 ? value : null;
    private static double? Number(double? value, double min, double max) => value is double n && double.IsFinite(n) && n >= min && n <= max
        ? Math.Round(n, 1, MidpointRounding.ToEven) : null;
    private static T ValidEnum<T>(T value, T fallback) where T : struct, Enum => Enum.IsDefined(value) ? value : fallback;
    private static bool KnownLabel(string? value) => value is { Length: > 0 and <= 128 } && !value.Any(char.IsControl);
    private static bool Starts(string value, string prefix) => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private static SafeCpu? Cpu(CpuInfo? cpu)
    {
        if (cpu is null) return null;
        var vendor = ValidEnum(cpu.Vendor, CpuVendor.Unknown);
        var cores = Positive(cpu.Cores, 4096);
        var logical = Positive(cpu.Threads, 8192);
        if (cores.HasValue && logical.HasValue && logical < cores) { cores = null; logical = null; }
        return new(vendor, CpuFamily(cpu), cores, logical, Positive(cpu.MaxClockMhz, 20_000), Positive(cpu.CurrentClockMhz, 20_000),
            Number(cpu.PerformancePercent, 0, 1000));
    }
    private static ReportedCpuFamily CpuFamily(CpuInfo cpu)
    {
        if (!KnownLabel(cpu.Name)) return ReportedCpuFamily.Unknown;
        var name = cpu.Name!;
        if (cpu.Vendor == CpuVendor.Intel)
        {
            if (Starts(name, "Intel(R) Core(TM) i3-")) return ReportedCpuFamily.IntelCoreI3;
            if (Starts(name, "Intel(R) Core(TM) i5-")) return ReportedCpuFamily.IntelCoreI5;
            if (Starts(name, "Intel(R) Core(TM) i7-")) return ReportedCpuFamily.IntelCoreI7;
            if (Starts(name, "Intel(R) Core(TM) i9-")) return ReportedCpuFamily.IntelCoreI9;
            if (Starts(name, "Intel(R) Core(TM) Ultra ")) return ReportedCpuFamily.IntelCoreUltra;
            if (Starts(name, "Intel(R) Core(TM) ")) return ReportedCpuFamily.IntelCore;
            if (Starts(name, "Intel(R) Xeon(R) ")) return ReportedCpuFamily.IntelXeon;
            if (Starts(name, "Intel(R) Pentium(R) ")) return ReportedCpuFamily.IntelPentium;
            if (Starts(name, "Intel(R) Celeron(R) ")) return ReportedCpuFamily.IntelCeleron;
        }
        else if (cpu.Vendor == CpuVendor.Amd)
        {
            if (Starts(name, "AMD Ryzen 3 ")) return ReportedCpuFamily.AmdRyzen3;
            if (Starts(name, "AMD Ryzen 5 ")) return ReportedCpuFamily.AmdRyzen5;
            if (Starts(name, "AMD Ryzen 7 ")) return ReportedCpuFamily.AmdRyzen7;
            if (Starts(name, "AMD Ryzen 9 ")) return ReportedCpuFamily.AmdRyzen9;
            if (Starts(name, "AMD Ryzen Threadripper ")) return ReportedCpuFamily.AmdThreadripper;
            if (Starts(name, "AMD Ryzen ")) return ReportedCpuFamily.AmdRyzen;
            if (Starts(name, "AMD EPYC ")) return ReportedCpuFamily.AmdEpyc;
        }
        return ReportedCpuFamily.Unknown;
    }

    private static SafeGpu Gpu(GpuInfo gpu, int ordinal) => new(ordinal, ValidEnum(gpu.Vendor, GpuVendor.Unknown), GpuFamily(gpu),
        Positive(gpu.DedicatedVramMb, 4 * 1024 * 1024L), gpu.IsSoftware || gpu.UsingBasicDriver || gpu.Vendor is not (GpuVendor.Nvidia or GpuVendor.Amd or GpuVendor.Intel) ? null : gpu.IsIntegrated,
        gpu.IsSoftware, gpu.UsingBasicDriver, gpu.DrivesDisplay ? true : null, DriverVersion(gpu.DriverVersion));
    private static ReportedGpuFamily GpuFamily(GpuInfo gpu)
    {
        if (gpu.UsingBasicDriver) return ReportedGpuFamily.BasicDisplay;
        if (!KnownLabel(gpu.Name)) return ReportedGpuFamily.Unknown;
        string name = gpu.Name;
        if (gpu.Vendor == GpuVendor.Nvidia)
        {
            const string prefix = "NVIDIA GeForce RTX ";
            if (Starts(name, prefix))
            {
                var suffix = name.AsSpan(prefix.Length);
                if (suffix.Length >= 4 && suffix[..4].ToString().All(char.IsAsciiDigit)
                    && (suffix.Length == 4 || suffix[4] == ' '))
                    return suffix[..2].ToString() switch { "20" => ReportedGpuFamily.NvidiaGeForceRtx20, "30" => ReportedGpuFamily.NvidiaGeForceRtx30,
                        "40" => ReportedGpuFamily.NvidiaGeForceRtx40, "50" => ReportedGpuFamily.NvidiaGeForceRtx50, _ => ReportedGpuFamily.NvidiaGeForceRtx };
                return ReportedGpuFamily.NvidiaGeForceRtx;
            }
            if (Starts(name, "NVIDIA GeForce GTX ")) return ReportedGpuFamily.NvidiaGeForceGtx;
            if (Starts(name, "NVIDIA Quadro ") || Starts(name, "NVIDIA RTX ")) return ReportedGpuFamily.NvidiaWorkstation;
        }
        else if (gpu.Vendor == GpuVendor.Amd)
        {
            if (Starts(name, "AMD Radeon RX ") || Starts(name, "Radeon RX ")) return ReportedGpuFamily.AmdRadeonRx;
            if (Starts(name, "AMD Radeon Pro ") || Starts(name, "Radeon Pro ")) return ReportedGpuFamily.AmdRadeonPro;
            if (Starts(name, "AMD Radeon") || Starts(name, "Radeon")) return ReportedGpuFamily.AmdRadeonGraphics;
        }
        else if (gpu.Vendor == GpuVendor.Intel)
        {
            if (Starts(name, "Intel(R) Arc") || Starts(name, "Intel Arc")) return ReportedGpuFamily.IntelArc;
            if (Starts(name, "Intel(R) UHD") || Starts(name, "Intel UHD")) return ReportedGpuFamily.IntelUhd;
            if (Starts(name, "Intel(R) HD") || Starts(name, "Intel HD")) return ReportedGpuFamily.IntelHd;
            if (Starts(name, "Intel(R) Iris") || Starts(name, "Intel Iris")) return ReportedGpuFamily.IntelIris;
        }
        return ReportedGpuFamily.Unknown;
    }
    private static SafeDriverVersion? DriverVersion(string? value)
    {
        if (value is not { Length: >= 3 and <= 23 }) return null;
        var parts = value.Split('.');
        if (parts.Length is < 2 or > 4) return null;
        var numbers = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            if (parts[i].Length is < 1 or > 5 || !parts[i].All(char.IsAsciiDigit) || !int.TryParse(parts[i],
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out numbers[i]) || numbers[i] > 65_535) return null;
        return new(numbers[0], numbers[1], numbers.Length > 2 ? numbers[2] : null, numbers.Length > 3 ? numbers[3] : null);
    }
    private static SafeDisplay Display(DisplayInfo d, int ordinal)
    {
        var width = Positive(d.Width, 32_768); var height = Positive(d.Height, 32_768);
        if (width is null || height is null) { width = null; height = null; }
        var hz = d.CurrentHz >= 2 ? Positive(d.CurrentHz, 2000) : null;
        var max = d.CompatibleRefreshMaximumHz;
        if (width is null || height is null || hz is null) max = null;
        return new(ordinal, width, height, hz, max, d.IsPrimary, d.IsInternal, d.HdrEnabled, d.VrrSupported,
            max.HasValue ? d.CompatibleRefreshModeBitsPerPixel : null, max.HasValue && d.HasLocalCompatibleRefreshObservation);
    }
    private static SafeMemory? Memory(MemoryInfo? memory)
    {
        if (memory is null) return null;
        var total = Positive(memory.TotalMb, MaxMemoryMiB);
        long? available = total.HasValue && memory.AvailableMb is >= 0 && memory.AvailableMb <= total ? memory.AvailableMb : null;
        var pressure = memory.Pressure;
        double? commit = pressure is not null && pressure.CommitLimitBytes is > 0 and <= (16L * 1024 * 1024 * 1024 * 1024)
            ? Number(pressure.CommitUsedPercent, 0, 100) : null;
        var modules = memory.Modules;
        int? rows = modules is { Count: > 0 and <= MaxModules } && modules.All(m => m is not null) ? modules.Count : null;
        int? minConfigured = null, maxConfigured = null, minRated = null, maxRated = null;
        if (rows is > 0)
        {
            if (modules!.All(m => Positive(m.ConfiguredSpeed, 40_000).HasValue))
            { minConfigured = modules.Min(m => m.ConfiguredSpeed); maxConfigured = modules.Max(m => m.ConfiguredSpeed); }
            if (modules!.All(m => Positive(m.RatedSpeed, 40_000).HasValue))
            { minRated = modules.Min(m => m.RatedSpeed); maxRated = modules.Max(m => m.RatedSpeed); }
        }
        return new(total, available, commit, rows, Positive(memory.ChannelsPopulated, 64), Positive(memory.TotalSlots, 256),
            minConfigured, maxConfigured, minRated, maxRated, memory.PageFileDisabled);
    }
    private static SafeDisk Disk(DiskInfo disk, int ordinal) => new(ordinal, ValidEnum(disk.MediaType, DiskMediaType.Unknown),
        disk.HealthStatus switch { "Healthy" => ReportedDiskHealth.Healthy, "Warning" => ReportedDiskHealth.Warning,
            "Unhealthy" => ReportedDiskHealth.Unhealthy, _ => null }, disk.IsSystem, disk.TrimEnabled, Percent(disk.WearPercent),
        disk.TemperatureC is >= 0 and <= 150 ? disk.TemperatureC : null);
    private static SafeStorage Storage(IReadOnlyList<DiskInfo>? source, IReadOnlyList<SafeDisk>? projected)
    {
        double? size = null, free = null;
        if (projected is not null && source is not null)
        {
            var system = source.Where(d => d.IsSystem).Take(2).ToArray();
            if (system.Length == 1 && Number(system[0].SizeGb, 0.1, 1_000_000) is { } reportedSize)
            {
                size = reportedSize;
                var d = system[0];
                // No drive/volume name is read or emitted. Only a direct explicitly recorded, consistent byte sample can give free space.
                if (d.AvailableFreeBytes is >= 0 && d.AvailableFreeBytes.Value / 1e9 == d.FreeGb && d.FreeGb <= d.SizeGb)
                    free = Number(d.FreeGb, 0, 1_000_000);
            }
        }
        return new(projected, size, free);
    }
    private static SafeNetworkAdapter Net(NetAdapterInfo n, int ordinal) => new(ordinal, ValidEnum(n.Kind, NetAdapterKind.Unknown), n.IsUp,
        Positive(n.LinkSpeedMbps, 1_000_000), n.Kind == NetAdapterKind.WiFi ? Percent(n.WifiSignalPercent) : null);
    private static SafeCapabilities Capabilities(SystemProfile p)
    {
        var power = p.Power; var graphics = p.Graphics; var hybrid = p.Hybrid; var thermal = p.Thermals;
        var widthCurrent = Positive(graphics?.PcieWidthCurrent, 64);
        var widthMax = Positive(graphics?.PcieWidthMax, 64);
        if (widthCurrent.HasValue && widthMax.HasValue && widthCurrent > widthMax) { widthCurrent = null; widthMax = null; }
        return new(power?.OnAcPower, power?.ModernStandby, Percent(power?.BatteryHealthPercent), Percent(power?.AcMaxProcessorState),
            graphics?.HagsSupported, graphics?.HagsEnabled, graphics?.GameModeEnabled, graphics?.GameDvrEnabled,
            graphics?.WindowedOptimizationsEnabled, graphics?.VrrOptimizationsEnabled, graphics?.ResizableBarEnabled,
            Positive(graphics?.Bar1TotalMb, 4 * 1024 * 1024), widthCurrent, widthMax,
            hybrid?.IsHybrid == true ? true : null, hybrid?.HasMux, hybrid?.InternalDisplayOnIntegrated, p.Os?.PendingReboot,
            null, null, null, thermal?.ReportedAcpiZoneC(),power?.BatteryPresentReported,
            power?.BatteryPresentReported==true?Percent(power.BatteryPercent):null);
    }
}
